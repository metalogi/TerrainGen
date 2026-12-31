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
    // is 200 km, and the arch overhead is cut off there.
    //
    // A second camera draws the rest, from just inside the main camera's far plane to the end of the
    // world. It is an Overlay on the main camera and drawn LAST, against the depth the main camera
    // left, so that what the near world hides costs next to nothing: drawn first it cost a forest 3 ms
    // for nothing in the picture. Its own depths are all pushed behind the main camera's (FarProjection).
    // Nothing blends the two: both draw the same chunks, morph and haze from the same point, so they
    // agree where they meet, and the ranges overlap so rounding cannot open a line of sky between them.
    //
    // One camera with no far plane cannot do it: Unity draws no directional shadows for a camera whose
    // far plane is more than about 1e7 times its near (Docs/Far_Camera_Plan.md).
    //
    // While the main camera reaches the end of the world by itself, a few hundred metres up on a
    // ring, there is no second camera.
    [RequireComponent(typeof(Camera))]
    [DisallowMultipleComponent]
    public class FarCameraStack : MonoBehaviour
    {
        [Tooltip("Reads the surface from this root. Found on first use if empty.")]
        public TerrainRoot Terrain;

        [Tooltip("The far camera's renderer, by its place in the pipeline asset's list. One without ambient occlusion: " +
                 "it is drawn over the main camera's depth, which would be occluded a second time.")]
        public int RendererIndex = 1;

        // The far camera's near plane, as a share of the main camera's far plane. A tenth of overlap,
        // because the main camera's far plane is not where it was asked to be: at a ratio of 1e6 the
        // projection matrix's float rounding moves it by several percent, and a nearer one than this
        // would leave a band of sky between the two.
        public const float Overlap = 0.9f;

        // The far camera's depths against the main camera's at the same distance. A depth is near / distance,
        // and the main camera's at Overlap of its far plane is a tenth of that, less as much again as its
        // rounding: a hundredth puts everything of the far camera's behind it.
        public const float DepthShare = 0.01f;

        // Added to the base surface's extent for the terrain below it and its skirts.
        public const double ReachMargin = 1.05;

        Camera _main, _far;
        UniversalAdditionalCameraData _mainData, _farData;
        bool _graded;   // whether the main camera asked for post-processing

        // The camera drawing the distance, or null while there is none.
        public Camera FarCamera => _far != null && _far.enabled ? _far : null;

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

        // The main camera's perspective with no far plane, and a near plane of its own that puts every depth it
        // writes behind the main camera's. It needs a float depth buffer. Nothing is culled by it.
        public static Matrix4x4 FarProjection(float fieldOfView, float aspect, float mainNear)
        {
            Matrix4x4 m = Matrix4x4.Perspective(fieldOfView, aspect, 1f, 2f);
            m.m22 = -1f;
            m.m23 = -2f * DepthShare * mainNear;
            return m;
        }

        // After the fly camera's Update has set the clip planes. Before or after a rebase is the
        // same: the absolute position does not change, and the far camera is a child.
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

            Vector3 p   = _main.transform.position;
            double3 abs = WorldOriginSystem.WorldOrigin + new double3(p.x, p.y, p.z);
            if (!FarPlanes(_main.farClipPlane, Reach(Terrain.Surface, abs), out float near, out float far))
            {
                Release();
                return;
            }

            if (_far == null) CreateFarCamera();
            _far.nearClipPlane = near;
            _far.farClipPlane  = far;
            _far.fieldOfView   = _main.fieldOfView;
            _far.aspect        = _main.aspect;   // URP corrects the projection by it when the two draw to other sizes
            _far.cullingMask   = _main.cullingMask;
            if (_far.targetTexture != _main.targetTexture) _far.targetTexture = _main.targetTexture;
            _far.projectionMatrix = FarProjection(_main.fieldOfView, _main.aspect, _main.nearClipPlane);
            _far.cullingMatrix    = Matrix4x4.Perspective(_main.fieldOfView, _main.aspect, near, far) * _main.worldToCameraMatrix;
            if (_far.enabled) return;

            // URP grades at every camera of a stack that asks, so only the last may.
            _graded = _mainData.renderPostProcessing;
            _mainData.renderPostProcessing = false;
            _farData.renderPostProcessing  = _graded;
            _farData.volumeLayerMask       = _mainData.volumeLayerMask;
            _mainData.cameraStack.Add(_far);
            _far.enabled = true;
        }

        // A child at the identity, so it moves with the main camera, rebases included. Never saved.
        void CreateFarCamera()
        {
            _mainData = _main.GetUniversalAdditionalCameraData();
            var go = new GameObject("Far Camera") { hideFlags = HideFlags.DontSave };
            go.transform.SetParent(transform, false);
            _far = go.AddComponent<Camera>();
            _far.enabled         = false;
            _far.allowHDR        = _main.allowHDR;
            _far.allowMSAA       = _main.allowMSAA;
            _far.depth           = _main.depth;

            _farData = _far.GetUniversalAdditionalCameraData();
            _farData.renderType    = CameraRenderType.Overlay;
            _farData.renderShadows = false;   // it starts far past the shadow distance
            if (UniversalRenderPipeline.asset != null && RendererIndex < UniversalRenderPipeline.asset.rendererDataList.Length)
                _farData.SetRenderer(RendererIndex);
            // Keep the main camera's depth. The property has no setter.
            JsonUtility.FromJsonOverwrite("{\"m_ClearDepth\":false}", _farData);
        }

        // The main camera as it was, alone and with its post-processing. OnDisable does it; public for a test,
        // since OnDisable does not run in edit mode.
        public void Release()
        {
            if (_far == null || !_far.enabled) return;
            _far.enabled = false;
            if (_mainData == null) return;
            _mainData.cameraStack.Remove(_far);
            _mainData.renderPostProcessing = _graded;
        }
    }
}
