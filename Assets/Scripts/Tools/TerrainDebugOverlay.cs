using System.Globalization;
using System.Text;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.InputSystem;
using Sonoma.Core.CoordinateSpace;
using Sonoma.Core.Quadtree;
using Sonoma.Core.Surface;

/// What the terrain is doing, on screen, and four tools for looking at it (M6b).
///
/// F4 shows and hides it; F5 freezes and thaws the LOD. Shown, it lists the tree's counts, a
/// table by depth, the terrain's frame time against the 2 ms budget, the upload rate and cost,
/// and the rebases, and has buttons to freeze the LOD, rebuild the terrain and jump to a
/// coordinate.
///
/// Hidden, it costs nothing: the keys are read in this component's Update, and the drawing is in
/// TerrainDebugOverlayGui, a second component enabled only while the overlay is shown, because
/// Unity runs an IMGUI pass a frame for every enabled component with an OnGUI. TopologyFlyCamera
/// adds one of these at Start when the scene has none.
public class TerrainDebugOverlay : MonoBehaviour
{
    [Tooltip("The terrain to report on. Found in Start if empty.")]
    public TerrainRoot Terrain;

    [Tooltip("Shown at start. F4 toggles it.")]
    public bool Show;

    // How often the text is rebuilt and the rates measured, in seconds: often enough to follow a
    // descent, seldom enough to read the digits and to keep the per-depth walk off most frames.
    const float Interval = 0.25f;

    TerrainDebugOverlayGui _gui;
    TerrainStats _stats, _windowStart;
    float  _windowAt = float.NegativeInfinity;
    double _uploadsPerSecond, _msPerUpload;
    readonly int[] _wanted = new int[NodeId.MaxAddressableDepth + 1];
    readonly int[] _resident = new int[NodeId.MaxAddressableDepth + 1];
    readonly int[] _visible = new int[NodeId.MaxAddressableDepth + 1];
    readonly StringBuilder _text = new StringBuilder(2048);

    // The text the GUI draws, and the jump's fields as typed.
    public string Text { get; private set; } = "";
    public int    Lines { get; private set; }
    public string JumpA = "0", JumpB = "0", JumpHeight = "100";
    public string JumpError = "";

    void Start()
    {
        if (Terrain == null) Terrain = FindAnyObjectByType<TerrainRoot>();
        _gui = gameObject.AddComponent<TerrainDebugOverlayGui>();
        _gui.Overlay   = this;
        _gui.enabled   = Show;
    }

    void Update()
    {
        var keys = Keyboard.current;
        if (keys != null && keys.f4Key.wasPressedThisFrame) Show = !Show;
        if (keys != null && keys.f5Key.wasPressedThisFrame) ToggleFreeze();
        if (_gui != null && _gui.enabled != Show)
        {
            _gui.enabled = Show;
            // A text field left focused would keep the fly camera from moving.
            if (!Show) GUIUtility.keyboardControl = 0;
        }
        if (!Show || Terrain == null) return;

        if (Time.unscaledTime - _windowAt < Interval) return;
        float now = Time.unscaledTime;
        Terrain.GetStats(ref _stats);

        // Rates over the window just ended; none for the first, or across a rebuild, which starts
        // the upload count again.
        double dt = now - _windowAt;
        long uploads = _stats.Uploads - _windowStart.Uploads;
        if (dt > 0.0 && dt < 10.0 && uploads >= 0)
        {
            _uploadsPerSecond = uploads / dt;
            _msPerUpload      = uploads > 0 ? (_stats.UploadMs - _windowStart.UploadMs) / uploads : 0.0;
        }
        _windowStart = _stats;
        _windowAt    = now;

        Terrain.CountByDepth(_wanted, _resident, _visible);
        BuildText();
    }

    void BuildText()
    {
        var c = CultureInfo.InvariantCulture;
        var s = _stats;
        _text.Clear();
        _text.AppendFormat(c, "Terrain {0:F2} ms of 2.00{1}\n", s.UpdateMs, s.Frozen ? "   LOD FROZEN" : "");
        _text.AppendFormat(c, "Wanted {0:N0}  resident {1:N0}  visible {2:N0}\n", s.Wanted, s.Resident, s.Visible);
        if (s.Coast + s.Ocean > 0)
            _text.AppendFormat(c, "Land {0:N0}  coast {1:N0}  ocean {2:N0}\n", s.Land, s.Coast, s.Ocean);
        _text.AppendFormat(c, "Jobs {0} in flight, {1:N0} queued\n", s.InFlight, s.Queued);
        if (s.ColliderMinDepth >= 0)
            _text.AppendFormat(c, "Colliders {0:N0} drawn from depth {1}, {2} baking\n",
                               s.Colliders, s.ColliderMinDepth, s.Baking);
        else
            _text.Append("Colliders off\n");
        _text.AppendFormat(c, "Uploads {0:F0}/s, {1:F3} ms each\n", _uploadsPerSecond, _msPerUpload);
        _text.AppendFormat(c, "Rebases {0}\n", s.Rebases);
        int lines = (s.Coast + s.Ocean > 0 ? 7 : 6);
        if (s.ScatterCapacity > 0)
        {
            _text.AppendFormat(c, "Scatter {0:N0} drawn of {1:N0}, {2:F2} ms, buffer {3:P0}\n",
                               s.ScatterDrawn, s.Scattered, s.ScatterMs, s.ScatterUsed / (double)s.ScatterCapacity);
            _text.AppendFormat(c, "Placed {0:N0} chunks, {1:F3} ms each, {2:N0} late\n",
                               s.ScatterPlaced, s.ScatterPlaced > 0 ? s.ScatterPlaceMs / s.ScatterPlaced : 0.0, s.ScatterLate);
            lines += 2;
        }
        if (s.ForestCapacity > 0)
        {
            _text.AppendFormat(c, "Forest {0:N0} tiles drawn of {1:N0}, {2:F2} ms, buffer {3:P0}\n",
                               s.ForestDrawn, s.ForestTiles, s.ForestMs, s.ForestUsed / (double)s.ForestCapacity);
            _text.AppendFormat(c, "Trees {0:N0}, {1:F3} ms a chunk\n", s.ForestTrees, s.ForestPlaced > 0 ? s.ForestPlaceMs / s.ForestPlaced : 0.0);
            lines += 2;
        }
        if (s.GrassCapacity > 0)
        {
            _text.AppendFormat(c, "Grass {0:N0} cells, {1:F2} ms, {2:N0} of {3:N0} chunks, {4:F3} ms a chunk\n",
                               64 * s.GrassGroups, s.GrassMs, s.GrassChunks, s.GrassCapacity, s.GrassPlaced > 0 ? s.GrassPlaceMs / s.GrassPlaced : 0.0);
            lines++;
        }
        if (s.ScatterCapacity > 0 && s.SolidChunks >= 0)
        {
            _text.AppendFormat(c, "Solid {0:N0} chunks of trunks and rocks, {1} making, {2:F2} ms\n", s.SolidChunks, s.SolidMaking, s.SolidMs);
            lines++;
        }
        _text.Append("depth  wanted  resident  visible\n");
        for (int d = 0; d <= s.MaxDepth && d < _wanted.Length; d++)
        {
            if (_wanted[d] == 0) continue;
            _text.AppendFormat(c, "{0,5}  {1,6:N0}  {2,8:N0}  {3,7:N0}\n", d, _wanted[d], _resident[d], _visible[d]);
            lines++;
        }
        Text  = _text.ToString();
        Lines = lines;
    }

    public void ToggleFreeze()
    {
        if (Terrain != null && Terrain.IsBuilt) Terrain.FreezeLod = !Terrain.FreezeLod;
    }

    public void Rebuild(bool macro)
    {
        if (Terrain != null) Terrain.Rebuild(macro);
        _windowAt = float.NegativeInfinity;
    }

    // Moves the camera to the typed coordinate, the given height above the ground there (above
    // the sea where it covers the ground), facing along the local horizon.
    public void Jump()
    {
        JumpError = "";
        var c = CultureInfo.InvariantCulture;
        if (!double.TryParse(JumpA, NumberStyles.Float, c, out double a) ||
            !double.TryParse(JumpB, NumberStyles.Float, c, out double b) ||
            !double.TryParse(JumpHeight, NumberStyles.Float, c, out double height))
        {
            JumpError = "Not a number.";
            return;
        }
        var cam = WorldOriginSystem.ActiveCamera;
        if (Terrain == null || !Terrain.IsBuilt || cam == null)
        {
            JumpError = "No terrain or camera.";
            return;
        }

        var s = Terrain.Surface;
        ClampToSurface(s, ref a, ref b);
        double3 basePoint = SurfaceCoordinates.BasePoint(s, a, b);
        double3 up        = SurfaceCoordinates.Up(s, basePoint);
        double  ground    = Terrain.HeightAt(basePoint);
        if (Terrain.HasOcean) ground = math.max(ground, Terrain.SeaLevel);
        double3 target = basePoint + up * (ground + height);

        var origin = WorldOriginSystem.Active;
        if (origin != null)
        {
            origin.RebaseTo(target);
            cam.transform.position = Vector3.zero;
        }
        else
            cam.transform.position = (Vector3)(float3)(target - WorldOriginSystem.WorldOrigin);

        Vector3 u = (Vector3)(float3)up;
        Vector3 f = Vector3.ProjectOnPlane(cam.transform.forward, u);
        if (f.sqrMagnitude < 1e-6f) f = Vector3.ProjectOnPlane(Vector3.forward, u);
        if (f.sqrMagnitude < 1e-6f) f = Vector3.ProjectOnPlane(Vector3.right, u);
        cam.transform.rotation = Quaternion.LookRotation(f.normalized, u);

        // Give the keyboard back to the fly camera.
        GUIUtility.keyboardControl = 0;
    }

    // A cylinder's open rims and a plane grid's edges are not terrain: a jump lands inside them.
    void ClampToSurface(in SurfaceDef s, ref double a, ref double b)
    {
        if (s.Type == SurfaceType.Cylinder)
            b = math.clamp(b, 0.0, s.Length);
        else if (s.Type == SurfaceType.PlaneGrid)
        {
            double minX = double.MaxValue, minZ = double.MaxValue, maxX = double.MinValue, maxZ = double.MinValue;
            foreach (var q in Terrain.Roots)
            {
                minX = math.min(minX, q.Origin.x); maxX = math.max(maxX, q.Origin.x + s.TileSize);
                minZ = math.min(minZ, q.Origin.z); maxZ = math.max(maxZ, q.Origin.z + s.TileSize);
            }
            a = math.clamp(a, minX, maxX);
            b = math.clamp(b, minZ, maxZ);
        }
    }

    // The camera's own coordinates, to fill the jump's fields from.
    public void TakeCameraCoordinates()
    {
        var cam = WorldOriginSystem.ActiveCamera;
        if (Terrain == null || !Terrain.IsBuilt || cam == null) return;
        Vector3 p = cam.transform.position;
        SurfaceCoordinates.Coordinates(Terrain.Surface, WorldOriginSystem.WorldOrigin + new double3(p.x, p.y, p.z),
                                       out double a, out double b);
        var c = CultureInfo.InvariantCulture;
        JumpA = a.ToString("F4", c);
        JumpB = b.ToString(Terrain.Surface.Type == SurfaceType.CubeSphere ? "F4" : "F1", c);
    }
}
