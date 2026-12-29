using Unity.Mathematics;
using UnityEngine;
using UnityEngine.InputSystem;
using Sonoma.Core.CoordinateSpace;
using Sonoma.Core.Generation;
using Sonoma.Core.Quadtree;
using Sonoma.Core.Surface;

/// Topology-aware fly camera using the new Input System.
///
/// Auto-speed scales with clearance above the terrain, so the camera flies faster when high
/// above it and slower near the ground. The mouse wheel modifies a persistent multiplier
/// (clamped) on top of the auto-speed. The camera up vector is kept
/// aligned to the local topology up — radial outward on a sphere, inward (toward axis) on a
/// cylinder ringworld, world up on a plane.
///
/// Controls: WASD = move, Q/E = down/up along topology up, Shift = sprint, RMB = look,
///           Mouse wheel = adjust speed multiplier within [WheelMultMin, WheelMultMax].
///           F3 = toggle the height readout.
public class TopologyFlyCamera : MonoBehaviour
{
    [Header("Topology Source")]
    [Tooltip("Reads the surface definition from this root. Auto-found in Start if null. Falls back to flat plane (Y up) if none in scene.")]
    public TerrainRoot Terrain;

    [Header("Auto Speed (Elevation-driven)")]
    [Tooltip("Base move speed on the ground (units/sec).")]
    public float BaseSpeed = 8f;
    [Tooltip("Extra speed added per metre of clearance above the terrain (units/sec per metre).")]
    public float SpeedPerMetre = 0.5f;
    public float MinSpeed = 4f;
    public float MaxSpeed = 800f;
    public float SprintMultiplier = 3f;

    [Header("Mouse Wheel Multiplier")]
    [Tooltip("Lowest the wheel can pull the auto-speed.")]
    public float WheelMultMin = 0.25f;
    [Tooltip("Highest the wheel can push the auto-speed.")]
    public float WheelMultMax = 4f;
    [Tooltip("Geometric step applied per scroll tick.")]
    public float WheelStep = 1.15f;

    [Header("Look")]
    public float LookSensitivity = 0.15f;
    [Tooltip("Hold right mouse to look. If false, look is always active and the cursor is locked.")]
    public bool RequireRightMouseToLook = true;

    [Header("Clip Planes")]
    [Tooltip("Set the camera's near and far planes every frame from its clearance above the " +
             "terrain. Needed on an Earth-sized sphere, where no fixed pair serves both orbit and " +
             "two metres above the ground: one that does needs a far/near ratio Unity's float " +
             "frustum cannot represent, and then nothing draws at all. Off by default, leaving " +
             "the camera's own planes alone.")]
    public bool AutoClipPlanes = false;

    [Header("Height Readout")]
    [Tooltip("Draw the camera's height above the base surface in the top-left corner, with the " +
             "ground's height above it and the clearance between them. F3 toggles it.")]
    public bool ShowHeightReadout = true;

    // The near plane sits at a hundredth of the clearance above the ground directly below.
    //
    // Terrain AHEAD can be much nearer than the ground below -- a ridge rising past a camera
    // flying level over a valley -- and nothing bounds how near, so the fraction is set by what
    // the camera can do rather than by where the ground is. At the auto-speed, clearance x
    // SpeedPerMetre (1 /s in EarthStress), a hundredth of the clearance is under one frame's
    // travel at 60 fps: terrain nearer than that is terrain the camera is about to fly into. A
    // tenth, as this first shipped, cut a ridge open at 300 m in front of a camera 3 km up. The
    // floor keeps the ground behaviour of that first cut: at two metres, 0.2 m to 200 km.
    public const float NearPerClearance = 0.01f;
    public const float MinNearClip      = 0.2f;

    // Unity builds the projection matrix in float and takes the culling frustum from it. The
    // far plane's normal comes out as 1 + m22, and m22 = -(far + near) / (far - near), so past
    // a ratio of about 3.4e7 far + near rounds to far, m22 to exactly -1, and the far plane's
    // normal to zero: the frustum is degenerate and every renderer is culled. EarthStress
    // shipped at 0.3 m to 20,000 km, a ratio of 6.7e7, and showed nothing. At 1e6 the extracted
    // plane is within about 2% of where it was asked for.
    public const float MaxClipRatio = 1e6f;

    InputAction _move, _look, _wheel, _sprint, _lookEnable;
    float  _wheelMult = 1f;
    Camera _camera;
    WorldOriginSystem _origin;

    // Last frame's heights, kept for the readout. Its text is rebuilt a few times a second rather
    // than every frame, so the digits stay legible and OnGUI allocates no string per frame.
    const float ReadoutInterval = 0.1f;
    double   _aboveBase, _groundHeight, _seaLevel;
    bool     _hasOcean;
    SurfaceSite _site;   // the ground below: its climate, biomes and cover (M7b)
    string   _readout = "";
    float    _readoutHeight = 66f;
    float    _readoutAt = float.NegativeInfinity;
    GUIStyle _readoutStyle;

    void OnEnable()
    {
        _move = new InputAction("Move", InputActionType.Value, expectedControlType: "Vector3");
        _move.AddCompositeBinding("3DVector")
            .With("Forward",  "<Keyboard>/w")
            .With("Backward", "<Keyboard>/s")
            .With("Left",     "<Keyboard>/a")
            .With("Right",    "<Keyboard>/d")
            .With("Up",       "<Keyboard>/e")
            .With("Down",     "<Keyboard>/q");

        _look       = new InputAction("Look",       InputActionType.Value,  binding: "<Mouse>/delta",       expectedControlType: "Vector2");
        _wheel      = new InputAction("Wheel",      InputActionType.Value,  binding: "<Mouse>/scroll/y",    expectedControlType: "Axis");
        _sprint     = new InputAction("Sprint",     InputActionType.Button, binding: "<Keyboard>/leftShift");
        _lookEnable = new InputAction("LookEnable", InputActionType.Button, binding: "<Mouse>/rightButton");

        _move.Enable();
        _look.Enable();
        _wheel.Enable();
        _sprint.Enable();
        _lookEnable.Enable();
    }

    void OnDisable()
    {
        _move?.Dispose();
        _look?.Dispose();
        _wheel?.Dispose();
        _sprint?.Dispose();
        _lookEnable?.Dispose();
    }

    void Start()
    {
        if (Terrain == null)
            Terrain = FindAnyObjectByType<TerrainRoot>();
        _camera = GetComponent<Camera>();
        _origin = FindAnyObjectByType<WorldOriginSystem>();
        // Added in play, so never saved with the scene.
        _readoutGui = gameObject.AddComponent<FlyCameraReadout>();
        _readoutGui.Source = this;

        // The debug overlay (M6b), F4, in every scene this camera flies, unless one is placed.
        if (FindAnyObjectByType<TerrainDebugOverlay>() == null)
            gameObject.AddComponent<TerrainDebugOverlay>().Terrain = Terrain;
    }

    FlyCameraReadout _readoutGui;

    void Update()
    {
        if (Keyboard.current != null && Keyboard.current.f3Key.wasPressedThisFrame)
            ShowHeightReadout = !ShowHeightReadout;
        if (_readoutGui != null && _readoutGui.enabled != ShowHeightReadout)
            _readoutGui.enabled = ShowHeightReadout;

        bool lookActive = !RequireRightMouseToLook || _lookEnable.IsPressed();
        Cursor.lockState = lookActive ? CursorLockMode.Locked : CursorLockMode.None;
        Cursor.visible   = !lookActive;

        Vector3 topoUp    = ComputeTopoUp(transform.position);
        float   elevation = ComputeElevation(transform.position);

        // The origin system scales its rebase threshold by this when RebasePerClearance is set;
        // only the camera it rebases around has a say.
        if (_origin != null && _camera != null && WorldOriginSystem.ActiveCamera == _camera)
            _origin.ViewClearance = Mathf.Max(0f, elevation);

        float wheel = _wheel.ReadValue<float>();
        if (wheel >  0.001f) _wheelMult = Mathf.Clamp(_wheelMult * WheelStep, WheelMultMin, WheelMultMax);
        if (wheel < -0.001f) _wheelMult = Mathf.Clamp(_wheelMult / WheelStep, WheelMultMin, WheelMultMax);

        if (lookActive)
        {
            Vector2 md = _look.ReadValue<Vector2>();
            if (md.sqrMagnitude > 1e-6f) ApplyLook(md, topoUp);
        }

        // Always realign to topoUp — keeps the camera oriented as it crosses curvature even
        // when the user isn't actively looking.
        AlignUp(topoUp);

        float autoSpeed = Mathf.Clamp(BaseSpeed + Mathf.Max(0f, elevation) * SpeedPerMetre, MinSpeed, MaxSpeed);
        float speed     = autoSpeed * _wheelMult * (_sprint.IsPressed() ? SprintMultiplier : 1f);

        // Not while a text field has the keyboard (the debug overlay's jump), or typing a
        // coordinate would fly the camera.
        Vector3 mv = GUIUtility.keyboardControl == 0 ? _move.ReadValue<Vector3>() : Vector3.zero;
        if (mv.sqrMagnitude > 0f)
        {
            Vector3 worldMove = transform.right   * mv.x
                              + topoUp            * mv.y
                              + transform.forward * mv.z;
            transform.position += worldMove * speed * Time.deltaTime;
        }
        // Every frame, not only on frames that move: a camera placed or dragged under the sea
        // with no key held would otherwise stay there.
        if (_hasOcean && Terrain != null) KeepAboveSea();

        if (AutoClipPlanes && _camera != null)
            SetClipPlanes(elevation);
    }

    // Height above the base surface (the sphere, cylinder or plane before any terrain), the
    // ground's height above it directly below, and the clearance above the ground, or above the
    // sea where it covers the ground. With an ocean, the height above the sea too. All are last
    // Update's, measured before that frame's move.
    //
    // Drawn from FlyCameraReadout's OnGUI, a second component enabled only while the readout is
    // shown (M6b, step 2). A component with an OnGUI costs an IMGUI pass a frame whether or not it
    // draws, about 1.2 KB of garbage in a development build, so this one has none.
    public void DrawReadout()
    {
        if (Event.current.type != EventType.Repaint) return;

        if (_readoutStyle == null)
            _readoutStyle = new GUIStyle(GUI.skin.box)
            {
                alignment = TextAnchor.UpperLeft,
                fontSize  = 14,
                padding   = new RectOffset(8, 8, 6, 6),
            };

        if (Time.unscaledTime - _readoutAt >= ReadoutInterval)
        {
            _readoutAt = Time.unscaledTime;
            _readout   = "Above base surface  " + FormatLength(_aboveBase) +
                         "\nGround above base   " + FormatLength(_groundHeight) +
                         "\nClearance           " + FormatLength(_aboveBase - Ground(_groundHeight, _hasOcean, _seaLevel));
            int lines = 3;
            // Land or Ocean by the ground against the scene's sea level, the erosion's base level:
            // 68 m in the terrarium, where "above 0" called its shallows land.
            if (Terrain != null && (Terrain.HasContinents || _hasOcean))
            {
                _readout += "\nSurface             " + (_groundHeight > _seaLevel ? "Land" : "Ocean");
                lines++;
            }
            if (_hasOcean)
            {
                _readout += "\nAbove sea           " + FormatLength(_aboveBase - _seaLevel);
                lines++;
            }
            if (Terrain != null && Terrain.HasBiomes)
            {
                _readout += "\nGround climate      " + _site.Temperature.ToString("F1") + " C, " + _site.Moisture.ToString("F2");
                lines++;
                // Only the biomes that show: with eight, most weigh next to nothing at any one place.
                for (int b = 0; b < Biomes.MaxBiomes; b++)
                {
                    if (_site.Weights[b] < 0.05f) continue;
                    _readout += "\n" + Terrain.BiomeName(b).PadRight(20) + _site.Weights[b].ToString("F2");
                    lines++;
                }
                if (Terrain.HasCover)
                {
                    _readout += "\nForest rock grass   " + _site.Cover.x.ToString("F2") + " " + _site.Cover.y.ToString("F2") + " " +
                                _site.Cover.z.ToString("F2");
                    _readout += "\nSlope, wetness      " + _site.Slope.ToString("F2") + " " + _site.Wetness.ToString("F2");
                    lines += 2;
                }
            }
            _readoutHeight = 6f + lines * 20f;
        }
        GUI.Box(new Rect(10f, 10f, 300f, _readoutHeight), _readout, _readoutStyle);
    }

    // Metres to a kilometre, then kilometres: one format from two metres up to beyond orbit.
    static string FormatLength(double metres) =>
        math.abs(metres) < 1000.0 ? metres.ToString("F2") + " m"
                                  : (metres / 1000.0).ToString("N3") + " km";

    // Near from the clearance; far from the horizon, capped at MaxClipRatio times the near.
    //
    // On a cube sphere the farthest terrain that can be in view is a peak of the greatest
    // possible height just past the horizon of the lowest possible ground: the tangent from the
    // camera to the sphere of radius R - hMax, continued to where it leaves the sphere of
    // R + hMax. hMax is HeightScale / (1 - Persistence), the sum of every octave's amplitude --
    // generous for a single-slope spectrum. It leaves out the macro layer's base height, the
    // biomes' band amplitudes and the two-slope spectrum, so on the stress scenes it is an
    // estimate rather than a bound, and a peak above it just past the horizon could be culled.
    // The other topologies have no horizon, so they get the ratio cap alone.
    //
    // Near the ground the cap is what binds: at two metres the near plane is 0.2 m and the far
    // 200 km, short of the 1,160 km horizon bound, so mountains beyond 200 km are not drawn.
    void SetClipPlanes(float clearance)
    {
        bool   sphere = Terrain != null && Terrain.Settings != null && Terrain.Topology == SurfaceType.CubeSphere;
        double hMax   = 0.0, radius = 0.0, d = 0.0;
        if (sphere)
        {
            var s = Terrain.Settings;
            hMax   = s.Persistence < 1f ? s.HeightScale / (1.0 - s.Persistence)
                                        : (double)s.HeightScale * s.OctaveCount;
            radius = Terrain.Radius;
            d      = math.length(RenderToAbsoluteWorld(transform.position));
        }

        ClipPlanes(clearance, sphere, d, radius, hMax, out float near, out float far);
        _camera.nearClipPlane = near;
        _camera.farClipPlane  = far;
    }

    // The arithmetic of SetClipPlanes, pure so EarthSettingsAssetTests can sweep it from the
    // ground to beyond orbit. `distanceFromCentre`, `radius` and `hMax` describe a cube sphere
    // and are ignored when `sphere` is false: the other topologies have no horizon, so the
    // ratio cap alone sets their far plane.
    public static void ClipPlanes(float clearance, bool sphere, double distanceFromCentre,
                                  double radius, double hMax, out float near, out float far)
    {
        near = Mathf.Max(MinNearClip, NearPerClearance * clearance);
        double f = near * (double)MaxClipRatio;

        if (sphere)
        {
            double lo    = math.max(0.0, radius - hMax), hi = radius + hMax;
            double d     = distanceFromCentre;
            double reach = math.sqrt(math.max(0.0, d * d - lo * lo)) + math.sqrt(hi * hi - lo * lo);
            f = math.min(f, reach);
        }

        far = (float)math.max(f, 2.0 * near);
    }

    // Yaw rotates the tangent-projected forward around topoUp; pitch tilts the result
    // toward/away from topoUp. The output is always exactly aligned with topoUp — no
    // gimbal lock, no roll drift even on curved topologies where "up" varies with position.
    void ApplyLook(Vector2 mouseDelta, Vector3 topoUp)
    {
        Vector3 fwd        = transform.forward;
        Vector3 fwdTangent = Vector3.ProjectOnPlane(fwd, topoUp);
        if (fwdTangent.sqrMagnitude < 1e-6f)
        {
            fwdTangent = Vector3.ProjectOnPlane(transform.right, topoUp);
            if (fwdTangent.sqrMagnitude < 1e-6f) fwdTangent = Vector3.Cross(topoUp, Vector3.right);
        }
        fwdTangent.Normalize();

        float pitchDeg = Mathf.Asin(Mathf.Clamp(Vector3.Dot(fwd, topoUp), -1f, 1f)) * Mathf.Rad2Deg;

        float yawDelta = mouseDelta.x * LookSensitivity;
        fwdTangent = Quaternion.AngleAxis(yawDelta, topoUp) * fwdTangent;
        pitchDeg   = Mathf.Clamp(pitchDeg + mouseDelta.y * LookSensitivity, -89f, 89f);

        float pr      = pitchDeg * Mathf.Deg2Rad;
        Vector3 newFwd = Mathf.Cos(pr) * fwdTangent + Mathf.Sin(pr) * topoUp;
        transform.rotation = Quaternion.LookRotation(newFwd, topoUp);
    }

    void AlignUp(Vector3 topoUp)
    {
        Vector3 fwd        = transform.forward;
        Vector3 fwdTangent = Vector3.ProjectOnPlane(fwd, topoUp);
        if (fwdTangent.sqrMagnitude < 1e-6f) return;
        fwdTangent.Normalize();
        float pitchDeg = Mathf.Clamp(Mathf.Asin(Mathf.Clamp(Vector3.Dot(fwd, topoUp), -1f, 1f)) * Mathf.Rad2Deg, -89f, 89f);
        float pr       = pitchDeg * Mathf.Deg2Rad;
        Vector3 newFwd = Mathf.Cos(pr) * fwdTangent + Mathf.Sin(pr) * topoUp;
        transform.rotation = Quaternion.LookRotation(newFwd, topoUp);
    }

    // Convert render-space (camera transform) to absolute world by adding back the
    // floating-origin offset. Sphere/cylinder geometry is anchored at absolute (0,0,0).
    //
    // In double: narrowing the origin to float first would carry it to only 0.5 m at Earth
    // radius, which is the camera's own clearance when it is near the ground.
    static double3 RenderToAbsoluteWorld(Vector3 renderPos) =>
        WorldOriginSystem.WorldOrigin + new double3(renderPos.x, renderPos.y, renderPos.z);

    Vector3 ComputeTopoUp(Vector3 renderPos)
    {
        if (Terrain == null) return Vector3.up;
        double3 abs = RenderToAbsoluteWorld(renderPos);
        switch (Terrain.Topology)
        {
            case SurfaceType.CubeSphere:
                return math.lengthsq(abs) < 1e-6 ? Vector3.up : (Vector3)(float3)math.normalize(abs);
            case SurfaceType.Cylinder:
            {
                double3 radial = new double3(abs.x, abs.y, 0.0);
                if (math.lengthsq(radial) < 1e-6) return Vector3.up;
                // Terrain is on the inside of the cylinder; "up" is toward the axis.
                return -(Vector3)(float3)math.normalize(radial);
            }
            default:
                return Vector3.up;
        }
    }

    // Clearance above the ground, not above the base surface. The two differ by the terrain's
    // height, which is tens of metres on SampleScene and kilometres on an Earth-sized sphere:
    // measured from the base surface, a camera two metres above a 5 km peak flew at 5 km/s.
    float ComputeElevation(Vector3 renderPos)
    {
        if (Terrain == null)
        {
            _aboveBase    = renderPos.y;
            _groundHeight = 0.0;
            _site         = default;
            return renderPos.y;
        }
        _aboveBase    = AboveBase(RenderToAbsoluteWorld(renderPos), Terrain.Topology, Terrain.Radius,
                                  out double3 basePoint);
        _site         = Terrain.SiteAt(basePoint);
        _groundHeight = _site.Height;
        _hasOcean     = Terrain.HasOcean;
        _seaLevel     = Terrain.SeaLevel;
        return (float)(_aboveBase - Ground(_groundHeight, _hasOcean, _seaLevel));
    }

    // Height above the base surface along its normal, and the base point below.
    public static double AboveBase(double3 abs, SurfaceType topology, double radius, out double3 basePoint)
    {
        double elevation;
        switch (topology)
        {
            case SurfaceType.CubeSphere:
            {
                double r  = math.length(abs);
                elevation = r - radius;
                basePoint = r > 1e-6 ? abs * (radius / r) : new double3(0.0, radius, 0.0);
                break;
            }
            case SurfaceType.Cylinder:
            {
                double r  = math.length(abs.xy);
                elevation = radius - r;
                basePoint = r > 1e-6 ? new double3(abs.xy * (radius / r), abs.z)
                                     : new double3(radius, 0.0, abs.z);
                break;
            }
            default:
                elevation = abs.y;
                basePoint = new double3(abs.x, 0.0, abs.z);
                break;
        }
        return elevation;
    }

    // The camera stays above the sea (ocean-a). From below, the water is back-face culled and an
    // Ocean chunk draws no terrain, so the world vanishes into the skybox. So a camera under
    // SeaClearance above the water is lifted back, every frame. With waves the floor is that far
    // above their highest crest (ocean-b), so the camera never sits inside one. Only the sea is a
    // floor: the terrain never was one, and the camera can still fly through a hillside as before.
    // _seaLevel is this frame's, set by ComputeElevation.
    void KeepAboveSea()
    {
        double3 abs    = RenderToAbsoluteWorld(transform.position);
        double3 lifted = LiftAboveSea(abs, Terrain.Topology, Terrain.Radius, _seaLevel, Terrain.WaveAmplitude);
        if (math.any(lifted != abs))
        {
            double3 render = lifted - WorldOriginSystem.WorldOrigin;
            transform.position = new Vector3((float)render.x, (float)render.y, (float)render.z);
        }
    }

    // An absolute position lifted along the base normal to SeaClearance above the sea and its
    // waves, or the same position where it is already that high. The base normal is the direction
    // the height is measured along: outward on a sphere, towards the axis inside a cylinder, +Y on
    // a plane. Pure, so the direction is tested on every topology.
    public static double3 LiftAboveSea(double3 abs, SurfaceType topology, double radius, double seaLevel,
                                       double waveAmplitude = 0.0)
    {
        double lift = SeaLift(AboveBase(abs, topology, radius, out double3 basePoint), seaLevel, waveAmplitude);
        if (lift <= 0.0) return abs;
        double3 up = topology switch
        {
            SurfaceType.CubeSphere => basePoint / radius,
            SurfaceType.Cylinder   => new double3(-basePoint.xy / radius, 0.0),
            _                      => new double3(0.0, 1.0, 0.0),
        };
        return abs + lift * up;
    }

    // How far a camera this far above the base surface must rise to be SeaClearance above the
    // highest crest the waves can raise, waveAmplitude over the sea (ocean-b, B6): zero at or above
    // it. Five times the near plane's floor, so the water is never clipped, crest or trough. The
    // clearance, the speed and the clip planes still measure from the sea level itself.
    public const float SeaClearance = 1f;
    public static double SeaLift(double aboveBase, double seaLevel, double waveAmplitude = 0.0) =>
        math.max(0.0, seaLevel + waveAmplitude + SeaClearance - aboveBase);

    // What the camera flies above (ocean-a, C10): the terrain, or over the sea the water, which
    // in a scene with an ocean is drawn wherever the terrain is below it. Clearance, speed, the
    // automatic clip planes and the clearance reported to WorldOriginSystem all follow it, so a
    // camera skimming the sea is not flying at the speed of one hundreds of metres above the
    // seabed, with its near plane a hundredth of that out. Without an ocean it is the terrain.
    public static double Ground(double terrainHeight, bool ocean, double seaLevel) =>
        ocean ? math.max(terrainHeight, seaLevel) : terrainHeight;
}
