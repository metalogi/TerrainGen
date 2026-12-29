using System;
using NUnit.Framework;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using Sonoma.Core.CoordinateSpace;
using Sonoma.Core.Quadtree;
using Sonoma.Core.Rendering;
using Sonoma.Core.Surface;
using Sonoma.Systems.Configuration;
using Object = UnityEngine.Object;

namespace Sonoma.Tests
{
    // The far camera that keeps a ring's far side in the sky near the ground (FarCameraStack).
    //
    // Editor-only: it reads the scenes, makes cameras and builds a small real TerrainRoot.
    public class FarCameraStackTests
    {
        static readonly string[] Rings = { "RingworldStress", "NarrowRingStress" };

        // The reach is a bound on every point of the wall, from cameras at the floor, at the axis
        // and at the rims, and the two cameras cover every distance out to it with no gap.
        [Test]
        public void TheRangesCoverTheWholeCylinder()
        {
            foreach (var (radius, length) in new[] { (1_592_750.0, 1_250_000.0), (1_194_560.0, 187_500.0), (10_000.0, 30_000.0) })
            {
                var surface = SurfaceDef.Cylinder(radius, length, 8, 1);
                foreach (double r in new[] { 0.0, 0.5 * radius, radius - 2.0 })
                foreach (double z in new[] { 0.0, 0.3 * length, length })
                {
                    var eye = new double3(0.6 * r, -0.8 * r, z);
                    double reach = FarCameraStack.Reach(surface, eye), farthest = 0.0;
                    for (int a = 0; a < 360; a++)
                    for (int k = 0; k <= 8; k++)
                    {
                        double t = math.radians((double)a);
                        farthest = Math.Max(farthest, math.distance(eye,
                            new double3(radius * math.cos(t), radius * math.sin(t), length * k / 8.0)));
                    }
                    Assert.GreaterOrEqual(reach, farthest, $"R {radius}, r {r}, z {z}");
                    Assert.LessOrEqual(reach, 1.06 * farthest, $"R {radius}, r {r}, z {z}: far too long");

                    for (float clearance = 0.5f; clearance < 1e5f; clearance *= 1.07f)
                    {
                        TopologyFlyCamera.ClipPlanes(clearance, false, 0, 0, 0, out float mainNear, out float mainFar);
                        bool stacked = FarCameraStack.FarPlanes(mainFar, reach, out float near, out float far);
                        Assert.AreEqual(mainFar < reach, stacked, $"{clearance} m up");
                        if (!stacked) continue;
                        Assert.Less(near, 0.98f * DrawnFar(mainNear, mainFar), $"{clearance} m up: a gap between the two cameras");
                        Assert.Greater(DrawnFar(near, far), 0.99f * (float)reach, $"{clearance} m up: the far camera stops short");
                        Assert.IsTrue(float.IsInfinity(DrawnFar(mainNear, FarCameraStack.InfiniteRatio * mainNear)),
                            $"{clearance} m up: the single camera has a far plane");
                        Assert.GreaterOrEqual(far, (float)reach);
                        Assert.Less(far / near, TopologyFlyCamera.MaxClipRatio);
                    }
                }
            }
            Assert.AreEqual(0.0, FarCameraStack.Reach(SurfaceDef.CubeSphere(300.0), new double3(0, 301, 0)), "a sphere is left alone");
        }

        // Where the GPU really clips: the depth at which the float projection reaches the far plane.
        // Not the far plane asked for, once the ratio nears 1e6.
        static float DrawnFar(float near, float far)
        {
            Matrix4x4 m = GL.GetGPUProjectionMatrix(Matrix4x4.Perspective(60f, 1.78f, near, far), true);
            Assert.IsTrue(SystemInfo.usesReversedZBuffer, "the ranges are worked out for reversed Z");
            return m.m22 == 0f ? float.PositiveInfinity : m.m23 / m.m22;
        }

        // The wide culling frustum keeps everything the camera sees, from a fraction of a metre out to
        // the reach, where the camera's own matrix at those planes is no longer to be trusted.
        [Test]
        public void TheWideFrustumCullsNothingInView()
        {
            const float fov = 60f, aspect = 16f / 9f, far = 3.4e6f;
            var pose = Matrix4x4.TRS(new Vector3(120f, -40f, 7f), Quaternion.Euler(-35f, 70f, 0f), Vector3.one);
            Matrix4x4 worldToCamera = Matrix4x4.Scale(new Vector3(1f, 1f, -1f)) * pose.inverse;
            Plane[] planes = GeometryUtility.CalculateFrustumPlanes(
                FarCameraStack.WideCullingMatrix(worldToCamera, fov, aspect, far, TopologyFlyCamera.MaxClipRatio));

            float tan = Mathf.Tan(0.5f * fov * Mathf.Deg2Rad);
            for (float d = 0.2f; d < 0.95f * far; d *= 3f)
            for (int x = -1; x <= 1; x++)
            for (int y = -1; y <= 1; y++)
            {
                Vector3 at = pose.MultiplyPoint3x4(new Vector3(0.99f * x * tan * aspect * d, 0.99f * y * tan * d, d));
                foreach (Plane p in planes)
                    Assert.GreaterOrEqual(p.GetDistanceToPoint(at), 0f, $"culled {d} m out at ({x}, {y})");
            }
            Vector3 behind = pose.MultiplyPoint3x4(new Vector3(0f, 0f, -100f));
            Assert.IsTrue(Array.Exists(planes, p => p.GetDistanceToPoint(behind) < 0f), "a point behind the camera is kept");
        }

        // Near the ground the far camera is the stack's base and the main camera its overlay; high up,
        // or disabled, the main camera is an ordinary one again. The far camera follows a rebase.
        [TestCase(FarCameraStack.FarMethod.Stacked)]
        [TestCase(FarCameraStack.FarMethod.WideFrustum)]
        public void TheMainCameraIsPutBack(FarCameraStack.FarMethod method)
        {
            double3 savedOrigin = WorldOriginSystem.WorldOrigin;
            int     originId    = Shader.PropertyToID("_SonomaWorldOrigin");
            int     viewId      = Shader.PropertyToID(WorldOriginSystem.ViewPositionGlobal);
            Vector4 savedOriginGlobal = Shader.GetGlobalVector(originId), savedView = Shader.GetGlobalVector(viewId);
            var cameraObject = new GameObject("FarCameraTestCamera", typeof(Camera));
            var host         = new GameObject("FarCameraTestHost");
            TerrainRoot root = null;
            try
            {
                WorldOriginSystem.WorldOrigin = double3.zero;
                var cam    = cameraObject.GetComponent<Camera>();
                var data   = cam.GetUniversalAdditionalCameraData();
                var origin = host.AddComponent<WorldOriginSystem>();
                origin.ViewCamera = cam;
                origin.MakeActive();
                root = host.AddComponent<TerrainRoot>();
                root.Settings = AssetDatabase.LoadAssetAtPath<TerrainSettings>("Assets/Settings/TerrainSettings.asset");
                root.Topology = SurfaceType.Cylinder;
                root.Radius   = 3000.0;
                root.Length   = 2000.0;
                root.FrameLog = FrameLogMode.Off;
                root.Rebuild(true);

                var stack = cameraObject.AddComponent<FarCameraStack>();
                stack.Terrain = root;
                stack.Method  = method;
                cameraObject.transform.position = new Vector3(2900f, 0f, 1000f);

                void Planes(float far) { cam.nearClipPlane = 0.2f; cam.farClipPlane = far; stack.Apply(); }

                for (int round = 0; round < 2; round++)
                {
                    Planes(1000f);
                    Assert.IsTrue(stack.IsActive);
                    if (method == FarCameraStack.FarMethod.Stacked)
                    {
                        Assert.AreEqual(CameraRenderType.Overlay, data.renderType);
                        var farData = stack.FarCamera.GetUniversalAdditionalCameraData();
                        Assert.AreEqual(CameraRenderType.Base, farData.renderType);
                        CollectionAssert.AreEqual(new[] { cam }, farData.cameraStack);
                        Assert.AreEqual(1000f, cam.farClipPlane);

                        // A rebase: the world and the camera move together, and the far camera with them.
                        origin.ShiftOrigin(cameraObject.transform.position);
                        cameraObject.transform.position = Vector3.zero;
                        Assert.AreEqual(Vector3.zero, stack.FarCamera.transform.position);
                    }
                    else
                    {
                        Assert.Greater(cam.farClipPlane, 5900f);
                        // Applied again with nothing resetting the planes, it stays as it is.
                        float far = cam.farClipPlane;
                        stack.Apply();
                        Assert.AreEqual(far, cam.farClipPlane);
                    }

                    if (round == 0) Planes(100_000f);
                    else            stack.Release();
                    Assert.IsFalse(stack.IsActive);
                    Assert.IsNull(stack.FarCamera);
                    Assert.AreEqual(CameraRenderType.Base, data.renderType);
                    Assert.AreEqual(round == 0 ? 100_000f : 1000f, cam.farClipPlane);
                }

                // Active every frame, it allocates nothing.
                Planes(1000f);
                Assert.AreEqual(0, GcAllocations.Count(() => { for (int i = 0; i < 20; i++) Planes(1000f); }));
            }
            finally
            {
                root?.Shutdown();
                Object.DestroyImmediate(host);
                Object.DestroyImmediate(cameraObject);
                WorldOriginSystem.WorldOrigin = savedOrigin;
                Shader.SetGlobalVector(originId, savedOriginGlobal);
                Shader.SetGlobalVector(viewId, savedView);
            }
        }

        // Both ring scenes carry it, on the camera the fly camera drives.
        [Test]
        public void TheRingScenesHaveIt()
        {
            foreach (string scene in Rings)
            {
                string far = SceneConfig.Script(scene, "Assets/Scripts/Core/Rendering/FarCameraStack.cs");
                string fly = SceneConfig.Script(scene, "Assets/Scripts/Tools/TopologyFlyCamera.cs");
                const string id = @"\{fileID: (\d+)\}";
                Assert.AreEqual(SceneConfig.Field(fly, "m_GameObject", id), SceneConfig.Field(far, "m_GameObject", id), scene);
                Assert.AreEqual("1", SceneConfig.Field(far, "m_Enabled", @"(\d)"), scene);
            }
        }
    }
}
