using System.Linq;
using NUnit.Framework;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using Sonoma.Core.Rendering;
using Sonoma.Core.Surface;
using Sonoma.Systems.Configuration;

namespace Sonoma.Tests
{
    // Night vision (NightVisionFeature): when it comes on, what it does to a pixel, and that it reaches the
    // stress scenes' pictures, a stack of cameras' included, and no others.
    //
    // Editor-only: it draws on the GPU and reads the assets.
    public class NightVisionTests
    {
        static AtmosphereModel Model(SurfaceDef surface, string asset, out AtmosphereSettings settings)
        {
            settings = AssetDatabase.LoadAssetAtPath<AtmosphereSettings>($"Assets/Settings/{asset}.asset");
            return AtmosphereModel.Create(surface, settings.ToScattering(true));
        }

        static NightVision Shipped => Profile("StressSceneProfile");

        static NightVision Profile(string name) =>
            AssetDatabase.LoadAssetAtPath<VolumeProfile>($"Assets/Settings/{name}.asset").TryGet(out NightVision v) ? v : null;

        // Nothing by day, all of it at night, and in between at dusk; above the air always; and a world lit
        // along its axis has no night.
        [Test]
        public void ItComesOnWithTheDark()
        {
            const double R = 6_371_000.0;
            var model = Model(SurfaceDef.CubeSphere(R), "EarthAtmosphere", out _);
            using var luts = new AtmosphereLuts();
            luts.Bake(model);
            EyeLight Eye(double altitude, double mu) =>
                EyeLight.At(model, luts.SunTable(model.Air.Height), luts.AmbientTable, new double3(0, R + altitude, 0),
                            new double3(math.sqrt(1 - mu * mu), mu, 0));
            double Night(EyeLight eye) => eye.Night(Shipped.Daylight.value, Shipped.Space.value);

            Assert.AreEqual(0.0, Night(Eye(2, 1.0)));
            Assert.AreEqual(0.0, Night(Eye(2, 0.3)), "a low sun is still day");
            Assert.Greater(Night(Eye(2, -0.5)), 0.99);
            double last = 0.0;
            for (double mu = 0.3; mu > -0.3; mu -= 0.02)
            {
                double now = Night(Eye(2, mu));
                Assert.GreaterOrEqual(now, last - 1e-3, $"it falls back as the sun sets, at {mu}");
                Assert.Less(now - last, 0.5, $"it jumps, at {mu}");
                last = now;
            }
            Assert.AreEqual(Shipped.Space.value, Night(Eye(2.0 * model.Air.Height, 1.0)), 1e-6, "above the day side");
            Assert.AreEqual(0.0, EyeLight.Day.Night(Shipped.Daylight.value, Shipped.Space.value));

            var drum = Model(SurfaceDef.Cylinder(10_000.0, 30_000.0, 8, 4), "TerrariumAtmosphere", out _);
            Assert.IsTrue(drum.Axial);
            Assert.AreEqual(EyeLight.Day.Level, EyeLight.At(drum, luts.SunTable(1.0), luts.AmbientTable, new double3(9000, 0, 15_000), new double3(0, 1, 0)).Level);
        }

        static Color Through(Color c, NightVision settings, EyeLight eye)
        {
            var material = CoreUtils.CreateEngineMaterial(AssetDatabase.LoadAssetAtPath<Shader>("Assets/Shaders/SonomaNightVision.shader"));
            var from = new Texture2D(4, 4, TextureFormat.RGBAFloat, false, true);
            var to   = new RenderTexture(4, 4, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
            var read = new Texture2D(4, 4, TextureFormat.RGBAFloat, false, true);
            var active = RenderTexture.active;
            try
            {
                from.SetPixels(Enumerable.Repeat(c, 16).ToArray());
                from.Apply();
                if (!NightVisionFeature.Apply(material, settings, eye)) return c;
                var cmd = new CommandBuffer();
                cmd.SetRenderTarget(to);
                cmd.SetGlobalTexture("_BlitTexture", from);
                cmd.SetGlobalVector("_BlitScaleBias", new Vector4(1, 1, 0, 0));
                cmd.DrawProcedural(Matrix4x4.identity, material, 0, MeshTopology.Triangles, 3);
                Graphics.ExecuteCommandBuffer(cmd);
                cmd.Release();
                RenderTexture.active = to;
                read.ReadPixels(new Rect(0, 0, 4, 4), 0, 0);
                return read.GetPixel(1, 1);
            }
            finally
            {
                RenderTexture.active = active;
                Object.DestroyImmediate(material); Object.DestroyImmediate(from); Object.DestroyImmediate(to); Object.DestroyImmediate(read);
            }
        }

        static float Luminance(Color c) => 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;
        static float Colour(Color c) => (c.maxColorComponent - Mathf.Min(c.r, c.g, c.b)) / c.maxColorComponent;

        [Test]
        public void TheDarkLosesItsColourAndTheBrightKeepsIt()
        {
            var v = ScriptableObject.CreateInstance<NightVision>();
            try
            {
                v.Strength.value = 1f;
                var night = new EyeLight();
                Color leaf = new Color(0.25f, 0.5f, 0.1f);

                // Bright: to the bit.
                Color bright = leaf * (2f * v.Bright.value / Luminance(leaf));
                Assert.AreEqual(bright, Through(bright, v, night));

                // Dark: the tint alone, whatever the colour was.
                Color Chroma(Color c) => c / Luminance(c);
                Color dark = Through(leaf * 0.01f, v, night), red = Through(new Color(0.01f, 0.001f, 0.001f), v, night);
                for (int i = 0; i < 3; i++) Assert.AreEqual(Chroma(dark)[i], Chroma(red)[i], 1e-3f);
                Assert.Greater(dark.b, dark.r, "moonlight is blue");

                // A grey keeps its brightness; a red loses it and a blue gains it (the Purkinje shift).
                Color grey = new Color(0.005f, 0.005f, 0.005f);
                Assert.AreEqual(0.005f, Luminance(Through(grey, v, night)), 5e-6f);
                Assert.Less(Luminance(Through(Color.red * 0.01f, v, night)), 0.3f * Luminance(Color.red * 0.01f));
                Assert.Greater(Luminance(Through(Color.blue * 0.01f, v, night)), 2f * Luminance(Color.blue * 0.01f));

                // Nothing gets darker for being brighter.
                float light = 0f;
                for (float l = 0.5f * v.Dark.value; l < 2f * v.Bright.value; l *= 1.2f)
                {
                    Color c = Through(leaf * (l / Luminance(leaf)), v, night);
                    Assert.Greater(Luminance(c), light, $"at {l}");
                    light = Luminance(c);
                }

                // No strength, or day: nothing.
                Assert.AreEqual(leaf * 0.01f, Through(leaf * 0.01f, v, EyeLight.Day));
                v.Strength.value = 0f;
                Assert.IsFalse(v.IsActive());
                Assert.AreEqual(leaf * 0.01f, Through(leaf * 0.01f, v, night));
            }
            finally { Object.DestroyImmediate(v); }
        }

        // Through the real pipeline: a dark red wall behind a dark red card, the card drawn by the main camera
        // and the wall by a far one stacked on it, as on a ring. Both lose their colour at night, once, and
        // neither by day; nor does a camera with SampleScene's renderer.
        [Test]
        public void ItReachesAStackOfCamerasOnce()
        {
            var eye    = NightVisionFeature.Eye;
            var made   = new System.Collections.Generic.List<Object>();
            T Make<T>(T o) where T : Object { made.Add(o); return o; }
            try
            {
                const int Layer = 31;
                var profile = Make(ScriptableObject.CreateInstance<VolumeProfile>());
                var v = Make(profile.Add<NightVision>(true));
                v.Strength.value = 1f;
                var volume = Make(new GameObject("Night Volume") { layer = Layer }).AddComponent<Volume>();
                volume.isGlobal = true; volume.priority = 1000f; volume.sharedProfile = profile;

                var red = Make(new Material(Shader.Find("Universal Render Pipeline/Unlit")));
                red.SetColor("_BaseColor", new Color(0.05f, 0.005f, 0.005f).gamma);
                void Card(float z, float size, float x)
                {
                    var q = Make(GameObject.CreatePrimitive(PrimitiveType.Quad));
                    q.layer = Layer; q.GetComponent<MeshRenderer>().sharedMaterial = red;
                    q.transform.position = new Vector3(x, 0f, z); q.transform.localScale = Vector3.one * size;
                }
                Card(5f, 4f, -3f);      // the left, near
                Card(50f, 400f, 0f);    // the rest, far

                Camera Cam(string name, float near, float far, int renderer, out UniversalAdditionalCameraData data)
                {
                    var cam = Make(new GameObject(name)).AddComponent<Camera>();
                    cam.cullingMask = 1 << Layer; cam.nearClipPlane = near; cam.farClipPlane = far; cam.enabled = false;
                    cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
                    data = cam.GetUniversalAdditionalCameraData();
                    data.volumeLayerMask = 1 << Layer; data.SetRenderer(renderer);
                    return cam;
                }
                var main    = Cam("Main", 0.1f, 20f, 2, out var mainData);
                var distant = Cam("Far", 18f, 1000f, 1, out var farData);
                farData.renderType = CameraRenderType.Overlay;
                farData.renderPostProcessing = true;
                distant.enabled = true;
                mainData.cameraStack.Add(distant);

                var target = Make(new RenderTexture(64, 64, 24, RenderTextureFormat.ARGBHalf));
                var read   = Make(new Texture2D(64, 64, TextureFormat.RGBAHalf, false, true));
                main.targetTexture = distant.targetTexture = target;
                (Color near, Color far) Draw()
                {
                    main.Render();
                    var active = RenderTexture.active;
                    RenderTexture.active = target;
                    read.ReadPixels(new Rect(0, 0, 64, 64), 0, 0);
                    RenderTexture.active = active;
                    return (read.GetPixel(8, 32), read.GetPixel(56, 32));
                }

                NightVisionFeature.Eye = EyeLight.Day;
                var day = Draw();
                Assert.Greater(Colour(day.near), 0.7f); Assert.Greater(Colour(day.far), 0.7f);

                NightVisionFeature.Eye = new EyeLight();
                var night = Draw();
                TestContext.WriteLine($"day {day.near} {day.far}, night {night.near} {night.far}");
                foreach (Color c in new[] { night.near, night.far })
                {
                    Assert.Greater(c.b, c.r, $"still red: {c}");
                    Assert.Greater(Luminance(c), 0f);
                }
                Assert.AreEqual(Luminance(night.near), Luminance(night.far), 0.03f * Luminance(night.far), "one of them went through twice");

                // One camera by itself, and SampleScene's renderer.
                mainData.cameraStack.Clear();
                mainData.renderPostProcessing = true;
                main.farClipPlane = 1000f;
                var alone = Draw();
                Assert.Greater(alone.near.b, alone.near.r); Assert.Greater(alone.far.b, alone.far.r);
                mainData.SetRenderer(0);
                Assert.Greater(Colour(Draw().near), 0.7f);
            }
            finally
            {
                NightVisionFeature.Eye = eye;
                foreach (var o in made) if (o is GameObject g && g.TryGetComponent(out Camera c)) c.targetTexture = null;
                for (int i = made.Count - 1; i >= 0; i--) if (made[i] != null) Object.DestroyImmediate(made[i]);
            }
        }

        // The stress scenes' renderer and the far camera's both have it, with the shader a build needs, and
        // their profile turns it on. SampleScene has neither.
        [Test]
        public void TheStressScenesHaveIt()
        {
            var pc = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>("Assets/Settings/PC_RPAsset.asset");
            for (int i = 0; i < pc.rendererDataList.Length; i++)
            {
                var found = pc.rendererDataList[i].rendererFeatures.OfType<NightVisionFeature>().ToArray();
                Assert.AreEqual(i == 0 ? 0 : 1, found.Length, pc.rendererDataList[i].name);
                if (i == 0) continue;
                Assert.IsNotNull(found[0].Shader);
                Assert.IsTrue(found[0].isActive);
                Assert.IsFalse(ShaderUtil.ShaderHasError(found[0].Shader));
            }
            Assert.IsNotNull(Shipped);
            Assert.IsTrue(Shipped.IsActive() && Shipped.Strength.overrideState);
            Assert.Less(Shipped.Dark.value, Shipped.Bright.value);
            Assert.IsNull(Profile("SampleSceneProfile"));
        }
    }
}
