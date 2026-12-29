using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using Sonoma.Core.CoordinateSpace;
using Sonoma.Core.Quadtree;
using Sonoma.Core.Surface;

namespace Sonoma.Core.Rendering
{
    // Keeps the far side of a ring in the sky when the camera is near the ground.
    //
    // A cylinder has no horizon, so terrain is in view a whole diameter away, 2,400 to 3,200 km on
    // the rings. The fly camera's far plane is at most TopologyFlyCamera.MaxClipRatio times its near
    // plane, because past about 3.4e7 Unity's float culling frustum degenerates: two metres up that
    // is 200 km, and the arch overhead is cut off there. This draws the rest, by one of two methods.
    //
    // Stacked: a second camera draws from just inside the main camera's far plane to the end of the
    // world. It is the BASE of a URP stack and the main camera its Overlay, because the base is drawn
    // first, and only a base draws the skybox. The overlay clears depth and draws over it. Nothing
    // blends the two: both draw the same chunks, morph and haze from the same point, so they agree
    // where they meet, and the ranges overlap so rounding cannot open a line of sky between them.
    //
    // WideFrustum: one camera, drawing everything. Reversed-Z float depth holds
    // the range, given a far plane at infinity; the culling frustum does not, so it gets a matrix of
    // its own that does. It draws the same picture for less, but it relies on the skybox drawing at
    // the far plane exactly (SonomaSkybox).
    //
    // While the main camera reaches the end of the world by itself, a few hundred metres up on a
    // ring, neither does anything, and the main camera is an ordinary Base camera.
    [RequireComponent(typeof(Camera))]
    [DisallowMultipleComponent]
    public class FarCameraStack : MonoBehaviour
    {
        public enum FarMethod { Stacked, WideFrustum }

        [Tooltip("Stacked: a second camera draws the distance and this one draws over it. " +
                 "WideFrustum: this camera draws it all, with a culling frustum of its own.")]
        public FarMethod Method = FarMethod.Stacked;

        [Tooltip("Reads the surface from this root. Found on first use if empty.")]
        public TerrainRoot Terrain;

        // The far camera's near plane, as a share of the main camera's far plane. A tenth of overlap,
        // because the main camera's far plane is not where it was asked to be: at a ratio of 1e6 the
        // projection matrix's float rounding moves it by several percent, and a nearer one than this
        // would leave a band of sky between the two.
        public const float Overlap = 0.9f;

        // WideFrustum's far plane over its near plane. Past about 3.4e7 the projection rounds to one
        // with no far plane at all, which is what it wants: just below, the rounding is as large as
        // the term it rounds, and on the narrow ring it clipped the far third of the arch.
        public const float InfiniteRatio = 1e9f;

        // Added to the base surface's extent for the terrain below it and its skirts.
        public const double ReachMargin = 1.05;

        Camera _main, _far;
        UniversalAdditionalCameraData _mainData;
        float _ownFar, _setFar;   // WideFrustum: the main camera's far plane before, and as set here
        bool  _wide;

        // The camera drawing the distance, or null while there is none.
        public Camera FarCamera => _far != null && _far.enabled ? _far : null;
        public bool   IsActive  => _wide || FarCamera != null;

        // The farthest the base surface gets from a point, with the margin: the other side of a
        // cylinder at its farther rim. 0 on the other topologies, which this leaves alone.
        public static double Reach(in SurfaceDef surface, double3 abs)
        {
            if (surface.Type != SurfaceType.Cylinder) return 0.0;
            double across = math.length(abs.xy) + surface.Radius;
            double along  = math.max(math.abs(abs.z), math.abs(surface.Length - abs.z));
            return ReachMargin * math.sqrt(across * across + along * along);
        }

        // The far camera's planes, or false when the main camera's far plane covers the reach.
        public static bool FarPlanes(float mainFar, double reach, out float near, out float far)
        {
            near = Overlap * mainFar;
            far  = (float)reach;
            return reach > mainFar;
        }

        // A culling matrix for the whole view out to `far`, holding everything a camera with any
        // near plane sees. Its near plane is far / maxRatio, so the frustum stays representable, and
        // its apex is pulled back by as much, which puts that near plane at the eye.
        public static Matrix4x4 WideCullingMatrix(Matrix4x4 worldToCamera, float fieldOfView, float aspect,
                                                  float far, float maxRatio)
        {
            float near = far / maxRatio;
            // View space looks down -z, so from an apex further back everything is further along it.
            return Matrix4x4.Perspective(fieldOfView, aspect, near, far + near)
                 * Matrix4x4.Translate(new Vector3(0f, 0f, -near)) * worldToCamera;
        }

        // After the fly camera's Update has set the clip planes. Before or after a rebase is the
        // same for the stack: the absolute position does not change, and the far camera is a child.
        void LateUpdate() => Apply();

        void OnDisable() => Release();

        void OnDestroy()
        {
            if (_far == null) return;
            if (Application.isPlaying) Destroy(_far.gameObject);
            else                       DestroyImmediate(_far.gameObject);
        }

        // One frame of it; public so a test can drive it in edit mode.
        public void Apply()
        {
            if (_main == null)   _main = GetComponent<Camera>();
            if (Terrain == null) Terrain = FindAnyObjectByType<TerrainRoot>();
            if (Terrain == null || !Terrain.IsBuilt) { Release(); return; }

            // The main camera's own far plane, whether or not something resets it every frame.
            float mainFar = _wide && _main.farClipPlane == _setFar ? _ownFar : _main.farClipPlane;

            Vector3 p   = _main.transform.position;
            double3 abs = WorldOriginSystem.WorldOrigin + new double3(p.x, p.y, p.z);
            if (!FarPlanes(mainFar, Reach(Terrain.Surface, abs), out float near, out float far))
            {
                Release();
                return;
            }

            if (Method == FarMethod.WideFrustum)
            {
                ReleaseStack();
                _wide   = true;
                _ownFar = mainFar;
                _setFar = InfiniteRatio * _main.nearClipPlane;
                _main.farClipPlane  = _setFar;
                _main.cullingMatrix = WideCullingMatrix(_main.worldToCameraMatrix, _main.fieldOfView, _main.aspect,
                                                        far, TopologyFlyCamera.MaxClipRatio);
                return;
            }

            ReleaseWide();
            if (_far == null) CreateFarCamera();
            _far.nearClipPlane = near;
            _far.farClipPlane  = far;
            _far.fieldOfView   = _main.fieldOfView;
            _far.cullingMask   = _main.cullingMask;
            _far.rect          = _main.rect;
            if (_far.targetTexture != _main.targetTexture) _far.targetTexture = _main.targetTexture;
            if (!_far.enabled)
            {
                _mainData.renderType = CameraRenderType.Overlay;
                _far.enabled = true;
            }
        }

        // A child at the identity, so it moves with the main camera, rebases included. Never saved.
        void CreateFarCamera()
        {
            _mainData = _main.GetUniversalAdditionalCameraData();
            var go = new GameObject("Far Camera") { hideFlags = HideFlags.DontSave };
            go.transform.SetParent(transform, false);
            _far = go.AddComponent<Camera>();
            _far.enabled         = false;
            _far.clearFlags      = _main.clearFlags;
            _far.backgroundColor = _main.backgroundColor;
            _far.allowHDR        = _main.allowHDR;
            _far.allowMSAA       = _main.allowMSAA;
            _far.depth           = _main.depth;

            var data = _far.GetUniversalAdditionalCameraData();
            data.renderType           = CameraRenderType.Base;
            data.renderShadows        = false;   // it starts far past the shadow distance
            data.renderPostProcessing = false;   // URP grades at every camera of a stack that asks, not once
            data.cameraStack.Add(_main);
        }

        // The main camera as it was: Base, with its own planes. OnDisable does it; public for a test,
        // since OnDisable does not run in edit mode.
        public void Release()
        {
            ReleaseStack();
            ReleaseWide();
        }

        void ReleaseStack()
        {
            if (_far == null || !_far.enabled) return;
            _far.enabled = false;
            if (_mainData != null) _mainData.renderType = CameraRenderType.Base;
        }

        void ReleaseWide()
        {
            if (!_wide) return;
            _wide = false;
            if (_main == null) return;
            _main.ResetCullingMatrix();
            if (_main.farClipPlane == _setFar) _main.farClipPlane = _ownFar;
        }
    }
}
