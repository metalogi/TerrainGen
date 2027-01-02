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
                        // Behind all the main camera draws short of the overlap, and in front of nothing drawn at all.
                        Matrix4x4 drawn = FarCameraStack.FarProjection(60f, 1.78f, mainNear);
                        Assert.Less(Depth(drawn, near), 0.5f * Depth(Matrix4x4.Perspective(60f, 1.78f, mainNear, mainFar), near),
                            $"{clearance} m up: the far camera draws over the near world");
                        Assert.Greater(Depth(drawn, 1.01f * far), 1e-30f, $"{clearance} m up: the far camera stops short");
                        Assert.Greater(Depth(drawn, near), 1.5f * Depth(drawn, 2f * near));
                        Assert.GreaterOrEqual(far, (float)reach);
                        Assert.Less(far / near, TopologyFlyCamera.MaxClipRatio);
                    }
                }
            }
            Assert.AreEqual(0.0, FarCameraStack.Reach(SurfaceDef.CubeSphere(300.0), new double3(0, 301, 0)), "a sphere is left alone");
        }

        static float Depth(Matrix4x4 projection, float distance)
        {
            Matrix4x4 m = GL.GetGPUProjectionMatrix(projection, true);
            return (m.m23 - m.m22 * distance) / distance;
        }

        // Where the GPU really clips: the depth at which the float projection reaches the far plane.
        // Not the far plane asked for, once the ratio nears 1e6.
        static float DrawnFar(float near, float far)
        {
            Matrix4x4 m = GL.GetGPUProjectionMatrix(Matrix4x4.Perspective(60f, 1.78f, near, far), true);
            Assert.IsTrue(SystemInfo.usesReversedZBuffer, "the ranges are worked out for reversed Z");
            return m.m22 == 0f ? float.PositiveInfinity : m.m23 / m.m22;
        }

        // Near the ground the far camera is an overlay on the main camera, and does the grading; high up, or
        // disabled, the main camera is alone again and does its own. The far camera follows a rebase.
        [Test]
        public void TheMainCameraIsPutBack()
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
                data.renderPostProcessing = true;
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
                cameraObject.transform.position = new Vector3(2900f, 0f, 1000f);

                void Planes(float far) { cam.nearClipPlane = 0.2f; cam.farClipPlane = far; stack.Apply(); }

                for (int round = 0; round < 2; round++)
                {
                    Planes(1000f);
                    var farData = stack.FarCamera.GetUniversalAdditionalCameraData();
                    Assert.AreEqual(CameraRenderType.Base, data.renderType);
                    Assert.AreEqual(CameraRenderType.Overlay, farData.renderType);
                    Assert.IsFalse(farData.clearDepth, "the far camera draws over the near world");
                    Assert.IsTrue(farData.renderPostProcessing);
                    Assert.IsFalse(data.renderPostProcessing);
                    CollectionAssert.AreEqual(new[] { stack.FarCamera }, data.cameraStack);
                    Assert.AreEqual(1000f, cam.farClipPlane);

                    // A rebase: the world and the camera move together, and the far camera with them.
                    origin.ShiftOrigin(cameraObject.transform.position);
                    cameraObject.transform.position = Vector3.zero;
                    Assert.AreEqual(Vector3.zero, stack.FarCamera.transform.position);

                    if (round == 0) Planes(100_000f);
                    else            stack.Release();
                    Assert.IsNull(stack.FarCamera);
                    Assert.IsEmpty(data.cameraStack);
                    Assert.IsTrue(data.renderPostProcessing);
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

        // Near the camera nothing changes: rocks, trees and their shadows are what one camera draws that
        // reaches the whole of a small cylinder by itself. A single camera with no far plane lost every shadow.
        [Test]
        public void TheNearWorldIsDrawnTheSame()
        {
            using var w = new ScatterJobTests.World(null, _ => { });
            w.Root.Topology = SurfaceType.Cylinder;
            w.Root.Length   = 2000.0;
            w.Root.Rows     = 1;
            w.Root.Settings.MaxResidentChunks = 10000;   // from inside, all of it is near
            w.Root.Rebuild(true);

            // The thickest forest half way along, lit through a rim.
            double3 at = default; float best = -1f;
            for (int i = 0; i < 360; i++)
            {
                double  a = math.radians((double)i);
                double3 p = new double3(w.Root.Radius * math.cos(a), w.Root.Radius * math.sin(a), 0.5 * w.Root.Length);
                float   c = w.Root.SiteAt(p).Cover.x;
                if (c > best) { best = c; at = p; }
            }
            Assert.Greater(best, 0.5f, "there is no forest");
            double3 up = w.Root.SurfaceUp(at), axis = new double3(0, 0, 1);
            Light sun = RenderSettings.sun;
            sun.transform.rotation = Quaternion.LookRotation(-(float3)math.normalize(up + axis));
            Camera cam = w.Camera;
            cam.transform.SetPositionAndRotation((float3)(at + up * (w.Root.HeightAt(at) + 20.0) - WorldOriginSystem.WorldOrigin),
                                                 Quaternion.LookRotation((float3)math.normalize(math.cross(up, axis) + 0.1 * up), (float3)up));
            cam.aspect = 480f / 270f;   // the picture's, which the trees are culled by before it is drawn
            w.Settle(draw: false);

            sun.shadows = LightShadows.Soft;
            var bare  = ScatterJobTests.Picture(w, null);
            var plain = ScatterJobTests.Picture(w, 60f);
            sun.shadows = LightShadows.None;
            var unlit = ScatterJobTests.Picture(w, 60f);
            sun.shadows = LightShadows.Soft;

            var stack = cam.gameObject.AddComponent<FarCameraStack>();
            stack.Terrain = w.Root;
            cam.farClipPlane = 1000f;   // short of the far side
            var cut = ScatterJobTests.Picture(w, 60f);
            stack.Apply();
            Assert.IsNotNull(stack.FarCamera);
            var stacked = ScatterJobTests.Picture(w, 60f);
            stack.Release();

            int content = 0, shaded = 0, lost = 0, differ = 0;
            for (int i = 0; i < plain.Length; i++)
            {
                if (ScatterJobTests.Distance(plain[i], bare[i])    > 8) content++;
                if (ScatterJobTests.Distance(plain[i], unlit[i])   > 8) shaded++;
                if (ScatterJobTests.Distance(plain[i], cut[i])     > 8) lost++;
                if (ScatterJobTests.Distance(plain[i], stacked[i]) > 8) differ++;
            }
            TestContext.WriteLine($"of {plain.Length} pixels {content} show rocks or trees, {shaded} are in shadow, {lost} are lost past the far plane, {differ} differ with two cameras");
            Assert.Greater(content, plain.Length / 20, "nothing in the picture");
            Assert.Greater(shaded, plain.Length / 50, "no shadows in the picture");
            Assert.Greater(lost, plain.Length / 50, "nothing in the picture is past the far plane");
            Assert.Less(differ, plain.Length / 200, "the far camera changes the near world");
        }

        // At a ratio of 1e6 the last third of the range has depths within a rounding of the far plane's, and a sky
        // drawn by its mesh's own depth covers the land there. The far camera cannot mend it: the land's depth stays.
        [Test]
        public void TheSkyIsBehindTheLastLandInRange()
        {
            Material sky = RenderSettings.skybox;
            var land = GameObject.CreatePrimitive(PrimitiveType.Quad);
            var host = new GameObject("Sky Test Camera", typeof(Camera));
            var red  = new Material(Shader.Find("Universal Render Pipeline/Unlit"));
            var target = new RenderTexture(64, 64, 24);
            var read   = new Texture2D(64, 64, TextureFormat.RGB24, false);
            try
            {
                RenderSettings.skybox = AssetDatabase.LoadAssetAtPath<Material>("Assets/Materials/AtmosphereSkybox.mat");
                red.SetColor("_BaseColor", Color.red);
                land.GetComponent<MeshRenderer>().sharedMaterial = red;
                land.transform.localScale = Vector3.one * 1e6f;
                var cam = host.GetComponent<Camera>();
                cam.nearClipPlane = 0.3f;
                cam.farClipPlane  = 0.3f * TopologyFlyCamera.MaxClipRatio;
                cam.targetTexture = target;
                foreach (float share in new[] { 0.5f, 0.75f, 0.9f })
                {
                    land.transform.position = new Vector3(0f, 0f, share * cam.farClipPlane);
                    cam.Render();
                    RenderTexture.active = target;
                    read.ReadPixels(new Rect(0, 0, 64, 64), 0, 0);
                    RenderTexture.active = null;
                    foreach (var (x, y) in new[] { (32, 32), (4, 4), (60, 32), (32, 60) })
                    {
                        Color32 c = read.GetPixel(x, y);
                        Assert.IsTrue(c.r > 200 && c.g < 60 && c.b < 60, $"the sky covers land at {share} of the far plane: {c}");
                    }
                }
            }
            finally
            {
                RenderSettings.skybox = sky;
                Object.DestroyImmediate(host); Object.DestroyImmediate(land); Object.DestroyImmediate(red);
                Object.DestroyImmediate(target); Object.DestroyImmediate(read);
            }
        }

        // The far camera must not occlude the near camera's picture a second time.
        [Test]
        public void TheFarRendererHasNoOcclusion()
        {
            var asset = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>("Assets/Settings/PC_RPAsset.asset");
            Assert.Greater(asset.rendererDataList.Length, 1);
            Assert.AreEqual("PC_FarRenderer", asset.rendererDataList[1].name);
            Assert.IsFalse(asset.rendererDataList[1].rendererFeatures.Exists(f => f.name == "ScreenSpaceAmbientOcclusion"));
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
