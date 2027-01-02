using System.Globalization;
using NUnit.Framework;
using UnityEditor;
using Unity.Mathematics;
using UnityEngine;
using Sonoma.Core.Rendering;
using Sonoma.Core.Surface;
using Sonoma.Core.Quadtree;
using Sonoma.Systems.Configuration;

namespace Sonoma.Tests
{
    // The atmosphere skybox in the scenes: every scene draws AtmosphereSkybox.mat and takes no
    // ambient from it, every world has its AtmosphereSettings, and the shader draws the shared
    // include's sky, which a render check holds to AtmosphereModel (Docs/Atmosphere_Plan.md, Step 4).
    //
    // Editor-only: it resolves GUIDs and loads assets through AssetDatabase, reads the shader through
    // Application.dataPath, compiles it, and draws the probe shader on the GPU.
    public class AtmosphereSkyTests
    {
        const string SkyboxMaterial = "Assets/Materials/AtmosphereSkybox.mat";
        const string SkyboxShader   = "SonomaSkybox.shader";

        // Every scene, its TerrainSettings and the atmosphere of its world. ContinentSandbox is a copy
        // of EarthStress and breathes Earth's air.
        static readonly (string Scene, string Settings, string Atmosphere)[] Scenes =
        {
            ("SampleScene",       "Assets/Settings/TerrainSettings.asset",            "Assets/Settings/SampleSceneAtmosphere.asset"),
            ("EarthStress",       "Assets/Settings/EarthTerrainSettings.asset",       "Assets/Settings/EarthAtmosphere.asset"),
            ("ContinentSandbox",  "Assets/Settings/SandboxTerrainSettings.asset",     "Assets/Settings/EarthAtmosphere.asset"),
            ("SmallPlanetStress", "Assets/Settings/SmallPlanetTerrainSettings.asset", "Assets/Settings/SmallPlanetAtmosphere.asset"),
            ("RingworldStress",   "Assets/Settings/RingworldTerrainSettings.asset",   "Assets/Settings/RingworldAtmosphere.asset"),
            ("NarrowRingStress",  "Assets/Settings/NarrowRingTerrainSettings.asset",  "Assets/Settings/NarrowRingAtmosphere.asset"),
            ("TerrariumStress",   "Assets/Settings/TerrariumTerrainSettings.asset",   "Assets/Settings/TerrariumAtmosphere.asset"),
        };

        // The rings' dark side is lit by their bright one, more than by the flat night ambient, so that the
        // ground has shape at night; and no other world asks for a light it could not draw.
        [Test]
        public void OnlyTheRingsHaveReflectedLight()
        {
            foreach (var s in Scenes)
            {
                var atmosphere = AssetDatabase.LoadAssetAtPath<AtmosphereSettings>(s.Atmosphere);
                var air = atmosphere.ToScattering(linear: true);
                if (s.Scene.Contains("Ring"))
                    Assert.IsTrue(math.all(air.ReflectedLight > air.NightAmbient), $"{s.Scene}: {air.ReflectedLight} against {air.NightAmbient}");
                else
                    Assert.AreEqual(0f, atmosphere.ReflectedStrength, s.Scene);
            }
        }

        // Every scene in the project is listed above, so a new one cannot ship the default skybox.
        [Test]
        public void EverySceneIsListed()
        {
            var listed = new System.Collections.Generic.HashSet<string>();
            foreach (var s in Scenes) listed.Add($"Assets/Scenes/{s.Scene}.unity");
            foreach (string guid in AssetDatabase.FindAssets("t:Scene", new[] { "Assets/Scenes" }))
                Assert.IsTrue(listed.Contains(AssetDatabase.GUIDToAssetPath(guid)),
                    $"{AssetDatabase.GUIDToAssetPath(guid)} is not in AtmosphereSkyTests.Scenes");
        }

        // The skybox is AtmosphereSkybox.mat. No scene bakes its ambient from it: the sky is drawn from
        // per-frame globals and is black from orbit, which no probe baked once could follow. The stress
        // scenes run Skybox mode only so that Unity draws the probe TerrainRoot sets every frame (A7);
        // SampleScene's material reads the SH, so it keeps its Trilight colours, fitted to the default
        // skybox's probe it had before.
        [Test]
        public void EverySceneDrawsTheAtmosphereSkybox()
        {
            string material = AssetDatabase.AssetPathToGUID(SkyboxMaterial);
            Assert.IsNotEmpty(material, $"{SkyboxMaterial} is missing");
            Assert.AreEqual("Sonoma/Atmosphere Skybox",
                AssetDatabase.LoadAssetAtPath<Material>(SkyboxMaterial).shader.name, $"{SkyboxMaterial}'s shader");

            foreach (var s in Scenes)
            {
                string rs = SceneConfig.RenderSettings(s.Scene);
                Assert.AreEqual(material, SceneConfig.Field(rs, "m_SkyboxMaterial",
                                    @"\{fileID: 2100000, guid: ([0-9a-f]{32}), type: 2\}"),
                                $"{s.Scene} does not draw {SkyboxMaterial}");
                // The stress scenes' ambient is the probe TerrainRoot sets from the atmosphere every
                // frame (A7), which Unity draws only in Skybox mode; SampleScene keeps its Trilight.
                int mode = int.Parse(SceneConfig.Field(rs, "m_AmbientMode", @"(\d+)"), CultureInfo.InvariantCulture);
                if (s.Scene == "SampleScene")
                    Assert.AreEqual((int)UnityEngine.Rendering.AmbientMode.Trilight, mode, "SampleScene's ambient is not its Trilight");
                else
                    Assert.AreEqual((int)UnityEngine.Rendering.AmbientMode.Skybox, mode,
                        $"{s.Scene}'s ambient mode is not Skybox, so Unity ignores the probe TerrainRoot sets");
            }
        }

        // The surface a scene's TerrainRoot builds, read from the scene file.
        static SurfaceDef SceneSurface(string scene)
        {
            string root = SceneConfig.TerrainRoot(scene);
            double Number(string field) => double.Parse(SceneConfig.Field(root, field, @"(\S+)"), CultureInfo.InvariantCulture);
            switch ((SurfaceType)(int)Number("Topology"))
            {
                case SurfaceType.CubeSphere: return SurfaceDef.CubeSphere(Number("Radius"));
                case SurfaceType.Cylinder:   return SurfaceDef.Cylinder(Number("Radius"), Number("Length"), (int)Number("Cols"), (int)Number("Rows"));
                default:                     return SurfaceDef.PlaneGrid(Number("TileSize"), (int)Number("Cols"), (int)Number("Rows"));
            }
        }

        // Each scene runs its world's air (A8), through its TerrainSettings. Each asset is one the
        // model accepts on that world's surface, holds none of the fields the model replaced, and gives
        // a day sky that is blue overhead and paler at the horizon at the base surface. The planets'
        // and rings' air reaches 80 km, Earth's; the terrarium runs its axial light.
        [Test]
        public void EveryWorldHasItsAtmosphere()
        {
            foreach (var s in Scenes)
            {
                SceneConfig.Settings(SceneConfig.TerrainRoot(s.Scene), out string path);
                Assert.AreEqual(s.Settings, path, $"{s.Scene}'s TerrainRoot points at another settings asset");
                var settings = AssetDatabase.LoadAssetAtPath<TerrainSettings>(path);
                var atmosphere = AssetDatabase.LoadAssetAtPath<AtmosphereSettings>(s.Atmosphere);
                Assert.IsNotNull(atmosphere, $"{s.Atmosphere} is missing or is not an AtmosphereSettings");
                Assert.AreEqual(atmosphere, settings.Atmosphere, $"{path}: Atmosphere");

                string text = System.IO.File.ReadAllText(s.Atmosphere);
                foreach (string old in new[] { "Thickness:", "FadeDistance:", "HazeColor:", "SkyGradientHeight:" })
                    StringAssert.DoesNotContain(old, text, $"{s.Atmosphere} still holds {old}");
                foreach (string old in new[] { "SkyAmbient:", "GroundAmbient:", "HazeVisibility:", "HazeScaleHeight:" })
                    StringAssert.DoesNotContain(old, System.IO.File.ReadAllText(path), $"{path} still holds {old}");

                SurfaceDef surface = SceneSurface(s.Scene);
                var model = AtmosphereModel.Create(surface, atmosphere.ToScattering(linear: true));
                AtmosphereTables.Frame(surface, model.Air.Height, 2.0, math.sin(math.radians(60.0)), out double3 p, out double3 toSun);
                // Inside a cylinder a sun across the axis is behind the far wall, so its day sun leans
                // along the axis and reaches the floor's middle through a rim: 30 degrees up.
                if (surface.Type == SurfaceType.Cylinder)
                {
                    toSun = new double3(math.cos(math.radians(30.0)) * math.cos(math.radians(75.0)), math.sin(math.radians(30.0)),
                                        math.cos(math.radians(30.0)) * math.sin(math.radians(75.0)));
                    Assert.Greater(model.SunVisibility(p, toSun), 0.99, $"{s.Scene}: the day sun is behind the far wall");
                }
                // Under an axial light the light is overhead everywhere, and straight up is Mie's
                // forward glow about the tube, white; the blue sky is away from it, along the axis.
                double3 up = model.Axial ? new double3(0, math.cos(math.radians(40.0)), math.sin(math.radians(40.0))) : new double3(0, 1, 0);
                double3 zenith  = model.Sky(p, up, toSun, 32);
                double3 horizon = model.Sky(p, math.normalize(new double3(-1, 0.05, 0.3)), toSun, 32);
                // The terrarium's air was tuned by eye to a near-grey haze (amendment 14): there the sky
                // away from the tube need only lean blue.
                double blue = s.Scene == "TerrariumStress" ? 1.1 : 1.5;
                Assert.Greater(zenith.z, blue * zenith.x, $"{s.Scene}: the noon sky overhead is not blue, {zenith}");
                Assert.Greater(horizon.x / horizon.z, zenith.x / zenith.z, $"{s.Scene}: the horizon is not paler than the zenith");

                if (s.Scene == "TerrariumStress")
                    Assert.IsTrue(model.Axial, "the terrarium is not lit by its axial light");
                else if (s.Scene != "SampleScene")
                    Assert.AreEqual(80000f, atmosphere.Height, $"{s.Atmosphere}: Height");
            }
        }

        // The stress scenes' bloom (A8): their volume runs StressSceneProfile, whose bloom starts above
        // the brightest sky, so the sun's disc and glints bloom and the sky does not. SampleScene keeps
        // SampleSceneProfile.
        [Test]
        public void TheStressScenesBloomTheSun()
        {
            const string stress = "Assets/Settings/StressSceneProfile.asset", sample = "Assets/Settings/SampleSceneProfile.asset";
            // Read as text, as the scenes are: the test assembly references no render pipeline.
            string text  = System.IO.File.ReadAllText(stress);
            int    start = text.IndexOf("m_Name: Bloom", System.StringComparison.Ordinal);
            Assert.GreaterOrEqual(start, 0, $"{stress} has no bloom");
            int    end   = text.IndexOf("--- !u!", start, System.StringComparison.Ordinal);
            string bloom = text.Substring(start, (end < 0 ? text.Length : end) - start);
            float Value(string field) => float.Parse(System.Text.RegularExpressions.Regex.Match(bloom,
                $@"\n  {field}:\s*\n\s*m_OverrideState: 1\s*\n\s*m_Value: (\S+)").Groups[1].Value, CultureInfo.InvariantCulture);
            StringAssert.Contains("active: 1", bloom, "the bloom is off");
            Assert.Greater(Value("threshold"), 1.5f, "bloom starts within the sky's brightness");
            Assert.Greater(Value("intensity"), 0f, "no bloom");

            foreach (var s in Scenes)
            {
                string want = AssetDatabase.AssetPathToGUID(s.Scene == "SampleScene" ? sample : stress);
                string scene = System.IO.File.ReadAllText($"Assets/Scenes/{s.Scene}.unity");
                StringAssert.Contains($"sharedProfile: {{fileID: 11400000, guid: {want}, type: 2}}", scene,
                    $"{s.Scene} does not run {(s.Scene == "SampleScene" ? sample : stress)}");
            }
        }

        // The skybox draws SonomaSkyView, the shared include's, from the absolute camera, per unit of the
        // main light, and defines none of the model's functions itself. The include reads the tables
        // and globals AtmosphereLuts pushes, at AtmosphereTables' sizes, and nothing fades the sky.
        [Test]
        public void TheSkyboxDrawsTheSharedSky()
        {
            string source = ShaderSource.Load(SkyboxShader);
            StringAssert.Contains("#define _SONOMA_SKY", source, "the skybox does not turn the sky path on");
            StringAssert.Contains("float3 eye = _WorldSpaceCameraPos + _SonomaWorldOrigin;", source,
                "the camera's altitude is not taken from its absolute position");
            StringAssert.IsMatch(@"SonomaSkyView\(eye,\s*dir,\s*ml\.direction\)\s*\*\s*ml\.color", source,
                "the skybox does not draw the shared sky, per unit of the main light");

            // The only Sonoma function the skybox's own file names is the one it calls.
            var named = new System.Collections.Generic.HashSet<string>();
            foreach (System.Text.RegularExpressions.Match m in
                     System.Text.RegularExpressions.Regex.Matches(ShaderSource.Raw(SkyboxShader), @"\b(Sonoma[A-Za-z]+)\s*\("))
                named.Add(m.Groups[1].Value);
            CollectionAssert.AreEquivalent(new[] { "SonomaSkyView" }, named, "the skybox defines or calls a sky function of its own");

            string sky = ShaderSource.Raw("SonomaSky.hlsl");
            foreach (string f in new[] { "float3 SonomaSkyView(", "float3 SonomaInScatter(", "SonomaSegments SonomaAirSegments(",
                                         "float SonomaGroundDistance(", "float3 SonomaSunDisc(", "float3 SonomaSunTable(" })
                StringAssert.Contains(f, sky, $"{f} is not in the shared include");
            StringAssert.Contains($"TEXTURE2D({AtmosphereLuts.TransmittanceGlobal});", sky, "the transmittance table is not the one pushed");
            StringAssert.Contains($"TEXTURE2D({AtmosphereLuts.AmbientGlobal});", sky, "the ambient table is not the one pushed");
            StringAssert.Contains($"#define SONOMA_TRANSMITTANCE_SIZE float2({AtmosphereTables.TransmittanceWidth}.0, {AtmosphereTables.TransmittanceHeight}.0)",
                sky, "the transmittance table's size is not AtmosphereTables'");
            StringAssert.Contains($"#define SONOMA_AMBIENT_SIZE       float2({AtmosphereTables.AmbientWidth}.0, {AtmosphereTables.AmbientHeight}.0)",
                sky, "the ambient table's size is not AtmosphereTables'");
            StringAssert.DoesNotContain("SonomaSkyFactor", sky, "the sky still fades above the air");
            StringAssert.DoesNotContain("SonomaSkyFactor", source, "the skybox still fades above the air");
        }

        // Why the stress scenes run Skybox mode (A7): a probe a script sets is what SampleSH draws in
        // Skybox mode, coefficient [0] plus [1] towards +Y, and in Trilight and Flat mode Unity rebuilds
        // the probe from the scene's colours and draws those instead. Unity's own behaviour, measured on
        // a quad drawn by a camera, so an Editor that changes it fails here rather than in the look.
        [Test]
        public void AScriptSetProbeIsDrawnOnlyInSkyboxMode()
        {
            const string source = @"Shader ""Hidden/Sonoma/SH Probe Test""
{
    SubShader
    {
        Tags { ""RenderPipeline"" = ""UniversalPipeline"" ""Queue"" = ""Geometry"" }
        Pass
        {
            Tags { ""LightMode"" = ""UniversalForward"" }
            HLSLPROGRAM
            #pragma vertex V
            #pragma fragment F
            #include ""Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl""
            #include ""Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl""
            struct A { float4 p : POSITION; };
            float4 V(A a) : SV_POSITION { return TransformObjectToHClip(a.p.xyz); }
            float4 F() : SV_Target { return float4(SampleSH(float3(0, 1, 0)), 1); }
            ENDHLSL
        }
    }
}";
            var shader = ShaderUtil.CreateShaderAsset(source);
            var material = new Material(shader);
            var quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
            quad.hideFlags = HideFlags.HideAndDontSave;
            Object.DestroyImmediate(quad.GetComponent<Collider>());
            var renderer = quad.GetComponent<MeshRenderer>();
            renderer.sharedMaterial  = material;
            renderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
            quad.transform.position   = new Vector3(0f, 0f, 2f);
            quad.transform.localScale = Vector3.one * 4f;
            var cameraObject = new GameObject("SH probe camera") { hideFlags = HideFlags.HideAndDontSave };
            var camera = cameraObject.AddComponent<Camera>();
            camera.enabled         = false;
            camera.clearFlags      = CameraClearFlags.SolidColor;
            camera.backgroundColor = Color.black;
            camera.nearClipPlane   = 0.1f;
            camera.farClipPlane    = 10f;
            var target = new RenderTexture(8, 8, 24, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
            camera.targetTexture = target;
            var read = new Texture2D(8, 8, TextureFormat.RGBAFloat, false, true);

            var modeBefore  = RenderSettings.ambientMode;
            var probeBefore = RenderSettings.ambientProbe;
            try
            {
                Color Draw(UnityEngine.Rendering.AmbientMode mode)
                {
                    RenderSettings.ambientMode = mode;
                    var sh = new UnityEngine.Rendering.SphericalHarmonicsL2();
                    sh[0, 0] = 0.25f; sh[1, 0] = 0.5f; sh[2, 0] = 0.75f;
                    sh[0, 1] = 0.1f;  sh[1, 1] = 0.2f; sh[2, 1] = 0.05f;
                    RenderSettings.ambientProbe = sh;
                    camera.Render();
                    RenderTexture.active = target;
                    read.ReadPixels(new Rect(0, 0, 8, 8), 0, 0);
                    read.Apply();
                    RenderTexture.active = null;
                    return read.GetPixel(4, 4);
                }

                Color skybox = Draw(UnityEngine.Rendering.AmbientMode.Skybox);
                Assert.AreEqual(0.35f, skybox.r, 1e-4f, "Skybox mode: red");
                Assert.AreEqual(0.70f, skybox.g, 1e-4f, "Skybox mode: green");
                Assert.AreEqual(0.80f, skybox.b, 1e-4f, "Skybox mode: blue");
                Color trilight = Draw(UnityEngine.Rendering.AmbientMode.Trilight);
                Assert.Greater(math.abs(trilight.g - 0.70f), 0.01f,
                    "Trilight mode now draws a script-set probe; the stress scenes need not run Skybox mode");
            }
            finally
            {
                RenderSettings.ambientMode  = modeBefore;
                RenderSettings.ambientProbe = probeBefore;
                camera.targetTexture = null;
                target.Release();
                Object.DestroyImmediate(target);
                Object.DestroyImmediate(read);
                Object.DestroyImmediate(cameraObject);
                Object.DestroyImmediate(quad);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(shader);
            }
        }

        // ---- The render checks (Docs/Atmosphere_Plan.md, Steps 4 and 5) -------------------------------

        const string ProbeShader     = "Assets/Tests/EditMode/SonomaSkyProbe.shader";
        const int    Probes          = 64;
        const int    SkyboxSteps     = 16; // SONOMA_SKYBOX_STEPS
        const int    FragmentSteps   = 6;  // SONOMA_FRAGMENT_STEPS
        const int    ReflectionSteps = 4;  // SONOMA_REFLECTION_STEPS
        const double AxialRadius     = 200.0; // the render checks' sun tube, metres
        static readonly double3 HazedColour = new double3(0.3, 0.2, 0.1); // SONOMA_PROBE_COLOUR

        // The probe's functions, its _ProbeEye.w.
        const int SkyView = 0, Aerial = 1, SunLight = 2, Ambient = 3, Reflection = 4;

        struct Probe
        {
            public string  Name;
            public int     Function;
            public double3 Eye, Dir, Sun;
            public double  Distance;
        }

        // A value as the shader receives it: a float, or a unit vector normalised in float.
        static double3 AsFloat(double3 v) => (double3)(float3)v;
        static double3 Unit(double3 v)    => (double3)math.normalize((float3)v);

        static double3 Elevated(double degrees, double azimuth = 0.0)
        {
            double e = math.radians(degrees), a = math.radians(azimuth);
            return new double3(math.cos(e) * math.cos(a), math.sin(e), math.cos(e) * math.sin(a));
        }

        static Probe P(string name, double3 eye, double3 dir, double3 sun) => F(name, SkyView, eye, dir, sun);

        static Probe F(string name, int function, double3 eye, double3 dir, double3 sun, double distance = 0.0) =>
            new Probe { Name = name, Function = function, Eye = AsFloat(eye), Dir = Unit(dir), Sun = Unit(sun),
                        Distance = (float)distance };

        // The baked tables as the shader reads them, for the expectations.
        struct Tables
        {
            public TableSun<ArrayTable> Sun;
            public ArrayTable           Ambient;
        }


        // The rays the skybox check draws in each world: from the ground by day, at sunset and at
        // night, into the ground, at the sun's disc and its halo, and, on Earth and the plane, from
        // above the air.
        static (string World, SurfaceDef Surface, Probe[] Rays)[] SkyWorlds()
        {
            double R = 6371000.0, D = R + 1000000.0;
            double3 ground = new double3(0, R + 2.0, 0), orbit = new double3(0, 0, -D);
            double  sinLimb = (R + 20000.0) / D;
            double3 limb = new double3(0, sinLimb, math.sqrt(1.0 - sinLimb * sinLimb));
            var earth = new[]
            {
                P("noon, the zenith",              ground, new double3(0, 1, 0),           Elevated(60)),
                P("noon, the horizon away",        ground, Elevated(2, 180),               Elevated(60)),
                P("noon, 20 degrees across",       ground, Elevated(20, 90),               Elevated(60)),
                P("noon, the ground below",        ground, new double3(0.3, -0.5, 0.2),    Elevated(60)),
                P("noon, the sun's halo",          ground, Elevated(63),                   Elevated(60)),
                P("noon, the sun's disc",          ground, Elevated(60),                   Elevated(60)),
                P("sunset, towards the sun",       ground, Elevated(2, 6),                 Elevated(2)),
                P("sunset, the zenith",            ground, new double3(0, 1, 0),           Elevated(2)),
                P("night, the zenith",             ground, new double3(0, 1, 0),           Elevated(-20)),
                P("orbit, the lit limb",           orbit,  limb,                           new double3(1, 0, -1)),
                P("orbit, the backlit limb",       orbit,  limb,                           new double3(0, 0, 1)),
                P("orbit, the day side",           orbit,  new double3(0, 0, 1),           new double3(0.2, 0.3, -1)),
                P("orbit, space",                  orbit,  new double3(-1, 0, 0),          new double3(0, 0, -1)),
                P("orbit, the sun",                orbit,  new double3(0, 0, -1),          new double3(0, 0, -1)),
            };

            var ringSurface = SurfaceDef.Cylinder(1592750.0, 1250000.0, 8, 1);
            double3 ringFloor = new double3(0, -(ringSurface.Radius - 2.0), 0.5 * ringSurface.Length);
            var ring = new[]
            {
                P("the zenith, to the far side",   ringFloor, new double3(0, 1, 0),        Elevated(40, 60)),
                P("along the axis, out a rim",     ringFloor, new double3(0, 0.34, 0.94),  Elevated(40, 60)),
                P("10 degrees across",             ringFloor, Elevated(10),                Elevated(40, 60)),
                P("night, the zenith",             ringFloor, new double3(0, 1, 0),        Elevated(-60)),
                P("in the far wall's shadow",      ringFloor, new double3(0, 1, 0),        Elevated(60)),
            };

            var terrariumSurface = SurfaceDef.Cylinder(10000.0, 30000.0, 8, 4);
            double3 terrariumFloor = new double3(0, -(terrariumSurface.Radius - 2.0), 0.5 * terrariumSurface.Length);
            var terrarium = new[]
            {
                P("the zenith, to the far side",   terrariumFloor, new double3(0, 1, 0),   Elevated(30, 75)),
                P("along the axis, out a rim",     terrariumFloor, new double3(0, 0.1, 1), Elevated(30, 75)),
                P("30 degrees across",             terrariumFloor, Elevated(30, 90),       Elevated(30, 75)),
            };
            // Under its axial light, the sun's direction is ignored: from the middle and near a rim the
            // zenith ends on the sun tube, and a ray along the axis passes beside it.
            double3 nearRim = new double3(0, -(terrariumSurface.Radius - 2.0), 2000.0);
            var axial = new[]
            {
                P("the zenith, to the sun tube",   terrariumFloor, new double3(0, 1, 0),   Elevated(30, 75)),
                P("near a rim, to the sun tube",   nearRim,        new double3(0, 1, 0),   Elevated(30, 75)),
                P("40 degrees along the axis",     terrariumFloor, new double3(0, 0.64, 0.77), Elevated(30, 75)),
                P("the edge of the sun tube",      terrariumFloor, math.normalize(new double3(AxialRadius * 0.9, terrariumSurface.Radius - 2.0, 0)), Elevated(30, 75)),
            };

            var plane = new[]
            {
                P("noon, the zenith",              new double3(0, 2, 0),      new double3(0, 1, 0),        Elevated(60)),
                P("noon, the horizon",             new double3(0, 2, 0),      Elevated(2, 120),            Elevated(60)),
                P("noon, the ground below",        new double3(0, 2, 0),      new double3(0.3, -0.5, 0.2), Elevated(60)),
                P("noon, the sun's disc",          new double3(0, 2, 0),      Elevated(60),                Elevated(60)),
                P("above the air, looking down",   new double3(0, 100000, 0), new double3(0.1, -1, 0),     Elevated(40)),
            };

            return new[]
            {
                ("Earth",         SurfaceDef.CubeSphere(R),           earth),
                ("the ring",      ringSurface,                        ring),
                ("the terrarium", terrariumSurface,                   terrarium),
                ("the terrarium under its axial light", terrariumSurface, axial),
                ("a plane",       SurfaceDef.PlaneGrid(1000.0, 4, 4), plane),
            };
        }

        // What the terrain and the sea take from the model in each world: the haze over a fragment
        // near and far, at sunset and at night and from orbit; the sun's light at the ground, low and
        // below the horizon and from a mountain past the terminator; the ambient up, down and tilted;
        // and the sea's reflection above the horizon, off a wave's back and towards a sunset.
        static (string World, SurfaceDef Surface, Probe[] Rays)[] GroundWorlds()
        {
            double R = 6371000.0, D = R + 1000000.0;
            double3 ground = new double3(0, R + 2.0, 0), sea = new double3(0, R, 0), peak = new double3(0, R + 10000.0, 0);
            var earth = new[]
            {
                F("haze over 5 km at noon",          Aerial,     ground, Elevated(-0.5, 180), Elevated(60), 5000),
                F("haze over 60 km at noon",         Aerial,     ground, Elevated(-0.2, 90),  Elevated(60), 60000),
                F("haze over 150 km at sunset",      Aerial,     ground, Elevated(-0.1, 10),  Elevated(3),  150000),
                F("haze over 20 km at night",        Aerial,     ground, Elevated(-0.3, 90),  Elevated(-20), 20000),
                F("haze from orbit to the ground",   Aerial,     new double3(0, 0, -D), new double3(0, 0, 1), new double3(0.2, 0.3, -1), D - R),
                F("the sun at noon",                 SunLight,   ground, 0,                   Elevated(60)),
                F("the sun 4 degrees up",            SunLight,   ground, 0,                   Elevated(4)),
                F("the sun below the horizon",       SunLight,   ground, 0,                   Elevated(-1)),
                F("the sun past the terminator, 10 km up", SunLight, peak, 0,                 Elevated(-2)),
                F("the ambient facing up at noon",   Ambient,    ground, new double3(0, 1, 0),  Elevated(60)),
                F("the ambient facing down",         Ambient,    ground, new double3(0, -1, 0), Elevated(60)),
                F("the ambient tilted 45 degrees",   Ambient,    ground, new double3(1, 1, 0),  Elevated(20)),
                F("the ambient at night",            Ambient,    ground, new double3(0, 1, 0),  Elevated(-20)),
                F("the sea reflecting 10 degrees up", Reflection, sea,   Elevated(10, 180),   Elevated(60)),
                F("the sea reflecting the horizon",  Reflection, sea,    Elevated(1, 90),     Elevated(60)),
                F("the sea off a wave's back",       Reflection, sea,    Elevated(-5, 90),    Elevated(60)),
                F("the sea reflecting the sunset",   Reflection, sea,    Elevated(4, 8),      Elevated(2)),
            };

            var ringSurface = SurfaceDef.Cylinder(1592750.0, 1250000.0, 8, 1);
            double3 ringFloor = new double3(0, -(ringSurface.Radius - 2.0), 0.5 * ringSurface.Length);
            var ring = new[]
            {
                F("haze over 30 km",                 Aerial,     ringFloor, Elevated(-0.2, 90), Elevated(40, 60), 30000),
                F("haze to the far side",            Aerial,     ringFloor, new double3(0, 1, 0), Elevated(40, 60), 2.0 * ringSurface.Radius - 4.0),
                F("the sun",                         SunLight,   ringFloor, 0,                  Elevated(40, 60)),
                F("the ambient facing up",           Ambient,    ringFloor, new double3(0, 1, 0), Elevated(40, 60)),
                F("the sea reflecting 10 degrees up", Reflection, ringFloor, Elevated(10, 90),  Elevated(40, 60)),
                F("the sun across the axis: shadow", SunLight, ringFloor, 0,                  Elevated(60)),
                F("the ambient in the shadow",     Ambient,    ringFloor, new double3(0, 1, 0), Elevated(60)),
                F("midnight, level ground",        Ambient,    ringFloor, new double3(0, 1, 0), Elevated(-50, 30)),
                F("midnight, a slope to the glow", Ambient,    ringFloor, new double3(-1, 1, 0.3), Elevated(-50, 30)),
                F("midnight, a slope away",        Ambient,    ringFloor, new double3(1, 0.2, 0.3), Elevated(-50, 30)),
                F("just past sunset",              Ambient,    ringFloor, new double3(0, 1, 0), Elevated(-5)),
                F("by day, facing down",           Ambient,    ringFloor, new double3(0, -1, 0), Elevated(40, 60)),
                F("a sun along the axis",          Ambient,    ringFloor, new double3(0, 1, 0), new double3(0, 0, 1)),
            };

            var terrariumSurface = SurfaceDef.Cylinder(10000.0, 30000.0, 8, 4);
            double3 terrariumFloor = new double3(0, -(terrariumSurface.Radius - 2.0), 0.5 * terrariumSurface.Length);
            var terrarium = new[]
            {
                F("haze to the far side",            Aerial,     terrariumFloor, new double3(0, 1, 0), Elevated(30, 75), 2.0 * terrariumSurface.Radius - 4.0),
                F("the ambient facing up",           Ambient,    terrariumFloor, new double3(0, 1, 0), Elevated(30, 75)),
            };
            double3 nearRim = new double3(0, -(terrariumSurface.Radius - 2.0), 2000.0);
            var axial = new[]
            {
                F("the light overhead",              SunLight,   terrariumFloor, 0,                    Elevated(30, 75)),
                F("the light near a rim",            SunLight,   nearRim,        0,                    Elevated(30, 75)),
                F("the ambient facing up",           Ambient,    terrariumFloor, new double3(0, 1, 0), Elevated(30, 75)),
                F("the ambient on a slope",          Ambient,    nearRim,        new double3(1, 1, 0), Elevated(30, 75)),
                F("haze over 5 km",                  Aerial,     terrariumFloor, Elevated(-0.2, 90),   Elevated(30, 75), 5000),
                // The far wall straight across, behind the tube, and past it 0.92 of the tube's radius
                // off the axis, in its soft edge.
                F("the tube before the far wall",    Aerial,     terrariumFloor, new double3(0, 1, 0), Elevated(30, 75), 2.0 * terrariumSurface.Radius - 4.0),
                F("the tube's edge before the wall", Aerial,     terrariumFloor, new double3(AxialRadius * 0.92, terrariumSurface.Radius - 2.0, 0),
                  Elevated(30, 75), 2.0 * terrariumSurface.Radius - 4.0),
                F("the sea reflecting 20 degrees up", Reflection, terrariumFloor, Elevated(20, 90),    Elevated(30, 75)),
            };

            var plane = new[]
            {
                F("haze over 10 km",                 Aerial,     new double3(0, 2, 0), Elevated(-0.01, 90), Elevated(60), 10000),
                F("the sun",                         SunLight,   new double3(0, 2, 0), 0,                  Elevated(30)),
                F("the ambient facing up",           Ambient,    new double3(0, 2, 0), new double3(0, 1, 0), Elevated(30)),
            };

            return new[]
            {
                ("Earth",         SurfaceDef.CubeSphere(R),           earth),
                ("the ring",      ringSurface,                        ring),
                ("the terrarium", terrariumSurface,                   terrarium),
                ("the terrarium under its axial light", terrariumSurface, axial),
                ("a plane",       SurfaceDef.PlaneGrid(1000.0, 4, 4), plane),
            };
        }

        static Probe F(string name, int function, double3 eye, int noDir, double3 sun) =>
            F(name, function, eye, new double3(0, 1, 0), sun);

        // The disc and glow SonomaSunDisc draws, as A5 states them: the test's statement of the formula.
        static double3 SunDisc(in AtmosphereModel model, double3 eye, double3 dir, double3 toSun, double3 T, Vector4 disc)
        {
            double omc  = math.max(1.0 - disc.x, 1e-7);
            double r    = math.length(dir - toSun) / math.sqrt(2.0 * omc);
            double edge = 1.0 - math.smoothstep(0.9, 1.0, r);
            double limb = 1.0 - 0.6 * (1.0 - math.sqrt(math.saturate(1.0 - r * r)));
            double alt  = model.Altitude(eye, out _);
            double w    = model.Surface.Type == SurfaceType.Cylinder && alt < 0.0
                        ? 1.0 : 1.0 - math.exp(-math.max(alt, 0.0) / model.Air.MieScaleHeight);
            double glow = disc.z * w * math.pow(math.saturate(math.dot(dir, toSun)), 1.0 / (36.0 * omc));
            return T * (disc.y * limb * edge + glow) / model.ZenithTransmittance;
        }

        // What each probe function should draw, from AtmosphereModel in double with the shader's
        // steps, reading the same baked tables.
        static double3 Expected(in AtmosphereModel model, in Tables t, Vector4 disc, in Probe p)
        {
            double h = model.Altitude(p.Eye, out double3 up);
            double mu = math.dot(up, model.LightDirection(p.Eye, p.Sun));
            switch (p.Function)
            {
                case SkyView:
                {
                    // Under an axial light the ray may end on the sun tube first, which glows at the
                    // disc's intensity in the light's colour at its source, with a soft edge, and
                    // there is no disc.
                    double  ground = AtmosphereShell.GroundDistance(model.Surface, p.Eye, p.Dir);
                    double  nearness = 1.0;
                    double  tube   = model.Axial ? AtmosphereShell.AxialTubeDistance(model.Surface, p.Eye, p.Dir, model.Air.AxialLightRadius, out nearness)
                                                 : double.PositiveInfinity;
                    double  end    = math.min(ground, tube);
                    double3 want   = model.InScatter(p.Eye, p.Dir, p.Sun, end, SkyboxSteps, out double3 T, t.Sun) + model.Air.NightSky;
                    if (tube < ground)
                        return want + T * disc.y * (1.0 - math.smoothstep(0.85, 1.0, nearness)) / model.ZenithTransmittance;
                    if (ground < double.PositiveInfinity)
                        return want + T * model.GroundColor(p.Eye + p.Dir * ground, p.Sun, t.Sun);
                    return model.Axial ? want : want + SunDisc(model, p.Eye, p.Dir, p.Sun, T, disc);
                }
                case Aerial:
                {
                    // Under an axial light a tube between the camera and the fragment is drawn over
                    // it, hazed up to the tube and blended by its soft edge.
                    double3 light = model.InScatter(p.Eye, p.Dir, p.Sun, p.Distance, FragmentSteps, out double3 T, t.Sun);
                    double3 hazed = HazedColour * T + light + (1.0 - T) * model.Air.NightSky;
                    double  nearness = 1.0;
                    double  tube = model.Axial ? AtmosphereShell.AxialTubeDistance(model.Surface, p.Eye, p.Dir, model.Air.AxialLightRadius, out nearness)
                                               : double.PositiveInfinity;
                    if (!(tube < p.Distance)) return hazed;
                    double3 tubeLight = model.InScatter(p.Eye, p.Dir, p.Sun, tube, FragmentSteps, out double3 tubeT, t.Sun);
                    double3 seen = tubeLight + (1.0 - tubeT) * model.Air.NightSky + tubeT * disc.y / model.ZenithTransmittance;
                    return math.lerp(hazed, seen, 1.0 - math.smoothstep(0.85, 1.0, nearness));
                }
                case SunLight:
                    return t.Sun.Light(h, mu) * model.SunVisibility(p.Eye, model.LightDirection(p.Eye, p.Sun));
                case Ambient:
                {
                    // Through the probe's own functions, so the shader's ambient and the scene's
                    // probe are held to one formula: L0 + L1 (n . up).
                    AtmosphereTables.AmbientAt(model, t.Sun, t.Ambient, p.Eye, p.Sun, out double3 sky, out double3 ground, out _);
                    double shadow = model.SunVisibility(p.Eye, p.Sun);
                    AtmosphereTables.ProbeCoefficients(sky * shadow, ground * shadow, model.Air.NightAmbient, out double3 l0, out double3 l1);
                    return l0 + l1 * math.dot(p.Dir, up) + model.Reflected(p.Dir, up, p.Sun);
                }
                default:
                {
                    // The shader's lift: from a metre up, and no lower than the horizon.
                    double  below  = math.min(math.dot(p.Dir, up), 0.0);
                    double3 ray    = math.normalize(p.Dir - up * below + up * 1e-4);
                    double3 start  = p.Eye + up;
                    double  ground = AtmosphereShell.GroundDistance(model.Surface, start, ray);
                    double3 want   = model.InScatter(start, ray, p.Sun, ground, ReflectionSteps, out double3 T, t.Sun) + model.Air.NightSky;
                    return want + (ground < double.PositiveInfinity ? T * model.GroundColor(start + ray * ground, p.Sun, t.Sun) : 0.0);
                }
            }
        }

        // Draws every world's probes through SonomaSkyProbe.shader, one pixel each, and holds them to
        // Expected: what is left is the shader's float and the textures' filtering.
        static void RenderCheck((string World, SurfaceDef Surface, Probe[] Rays)[] worlds, double tolerance, string what)
        {
            var shader = AssetDatabase.LoadAssetAtPath<Shader>(ProbeShader);
            Assert.IsNotNull(shader, $"{ProbeShader} is missing");
            Assert.IsFalse(ShaderUtil.ShaderHasError(shader), "the probe shader has an error");

            var disc     = new Vector4(Mathf.Cos(0.5f * Mathf.Deg2Rad), 20f, 0.5f, 0f);
            Vector4 surfaceBefore = Shader.GetGlobalVector("_SonomaSurface");
            var material = new Material(shader);
            var target   = new RenderTexture(Probes, 1, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
            var read     = new Texture2D(Probes, 1, TextureFormat.RGBAFloat, false, true);
            var report   = new System.Text.StringBuilder();
            var failures = new System.Text.StringBuilder();
            AtmosphereLuts luts = null;
            try
            {
                foreach (var (world, surface, rays) in worlds)
                {
                    Assert.LessOrEqual(rays.Length, Probes);
                    // A world named for its axial light runs one, its air filling the drum, and the sun
                    // tube's radius rides in the disc's w as AtmosphereSettings.SunDiscParams puts it.
                    var air = AtmosphereScattering.EarthLike;
                    var worldDisc = disc;
                    // Every world is given a reflected light, and only a ring's may draw it. As strong as
                    // the day, so a shader that dropped it or bent its direction could not pass.
                    air.ReflectedLight = new double3(0.5, 0.6, 0.7);
                    if (world.Contains("axial light"))
                    {
                        air.AxialLight       = true;
                        air.AxialLightRadius = AxialRadius;
                        air.Height           = surface.Radius;
                        worldDisc.w          = (float)AxialRadius;
                    }
                    var model = AtmosphereModel.Create(surface, air);
                    luts?.Dispose();
                    luts = new AtmosphereLuts();
                    luts.Bake(model);
                    luts.Push();
                    AtmosphereLuts.PushModel(model, worldDisc);
                    Shader.SetGlobalVector("_SonomaSurface", new Vector4((float)surface.Type, (float)surface.Radius, 0f, (float)surface.Length));

                    var eyes = new Vector4[Probes]; var dirs = new Vector4[Probes]; var suns = new Vector4[Probes];
                    for (int i = 0; i < Probes; i++)
                    {
                        Probe p = rays[math.min(i, rays.Length - 1)];
                        eyes[i] = new Vector4((float)p.Eye.x, (float)p.Eye.y, (float)p.Eye.z, p.Function);
                        dirs[i] = new Vector4((float)p.Dir.x, (float)p.Dir.y, (float)p.Dir.z, (float)p.Distance);
                        suns[i] = new Vector4((float)p.Sun.x, (float)p.Sun.y, (float)p.Sun.z, 0f);
                    }
                    material.SetVectorArray("_ProbeEye", eyes);
                    material.SetVectorArray("_ProbeDir", dirs);
                    material.SetVectorArray("_ProbeSun", suns);

                    using (var cmd = new UnityEngine.Rendering.CommandBuffer { name = "Sky probe" })
                    {
                        cmd.SetRenderTarget(target);
                        cmd.ClearRenderTarget(false, true, Color.clear);
                        cmd.DrawProcedural(Matrix4x4.identity, material, 0, MeshTopology.Triangles, 3);
                        Graphics.ExecuteCommandBuffer(cmd);
                    }
                    RenderTexture before = RenderTexture.active;
                    RenderTexture.active = target;
                    read.ReadPixels(new Rect(0, 0, Probes, 1), 0, 0, false);
                    read.Apply(false);
                    RenderTexture.active = before;

                    var tables = new Tables
                    {
                        Sun = new TableSun<ArrayTable>
                        {
                            Table = new ArrayTable { Data = AtmosphereLutTests.Read(luts.Transmittance), Width = AtmosphereTables.TransmittanceWidth },
                            Top   = model.Air.Height,
                        },
                        Ambient = new ArrayTable { Data = AtmosphereLutTests.Read(luts.Ambient), Width = AtmosphereTables.AmbientWidth },
                    };
                    for (int i = 0; i < rays.Length; i++)
                    {
                        double3 want = Expected(model, tables, worldDisc, rays[i]);
                        Color   c    = read.GetPixel(i, 0);
                        var     got  = new double3(c.r, c.g, c.b);
                        string  line = $"{world}, {rays[i].Name}: shader ({got.x:G4}, {got.y:G4}, {got.z:G4}), model ({want.x:G4}, {want.y:G4}, {want.z:G4})";
                        report.AppendLine(line);
                        if (!math.all(math.abs(got - want) <= 2e-4 + tolerance * math.abs(want)))
                            failures.AppendLine(line);
                    }
                }
            }
            finally
            {
                luts?.Dispose();
                Shader.SetGlobalVector("_SonomaSurface", surfaceBefore);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(read);
                target.Release();
                Object.DestroyImmediate(target);
            }
            TestContext.WriteLine(report.ToString());
            Assert.IsEmpty(failures.ToString(), $"{what} more than {tolerance:P0} off the model:\n" + failures);
        }

        // The skybox's function, drawn on the GPU, against AtmosphereModel. That is the test that
        // catches the shader drifting from the C#.
        [Test]
        public void TheSkyboxDrawsTheModel() => RenderCheck(SkyWorlds(), 0.03, "rays where the skybox is");

        // What the terrain and the sea take from the model (A6): the aerial perspective, the sun's light,
        // the ambient and the sea's reflection, drawn on the GPU against AtmosphereModel.
        [Test]
        public void TheGroundAndSeaFollowTheModel() => RenderCheck(GroundWorlds(), 0.03, "cases where the ground and sea are");


        // The skybox compiles on D3D for Windows, with no warning from Sonoma's own files: a skybox that
        // fails draws the pink error shader across the whole sky.
        [Test]
        public void TheSkyboxCompiles()
        {
            var shader = AssetDatabase.LoadAssetAtPath<Shader>("Assets/Shaders/" + SkyboxShader);
            Assert.IsNotNull(shader, "the skybox shader is missing");
            Assert.IsFalse(ShaderUtil.ShaderHasError(shader), "the skybox shader has an error");

            var pass = ShaderUtil.GetShaderData(shader).GetSerializedSubshader(0).GetPass(0);
            foreach (var stage in new[] { UnityEditor.Rendering.ShaderType.Vertex, UnityEditor.Rendering.ShaderType.Fragment })
            {
                var info = pass.CompileVariant(stage, new string[0],
                    UnityEditor.Rendering.ShaderCompilerPlatform.D3D, BuildTarget.StandaloneWindows64);
                foreach (var msg in info.Messages)
                {
                    Assert.IsFalse(msg.severity == UnityEditor.Rendering.ShaderCompilerMessageSeverity.Error,
                        $"{stage}: {msg.message} ({msg.file}:{msg.line})");
                    Assert.IsFalse(msg.file != null && msg.file.Contains("Sonoma"),
                        $"{stage}: a warning from our own source: {msg.message} ({msg.file}:{msg.line})");
                }
                Assert.IsTrue(info.Success, $"{stage} did not compile");
            }
        }

        // The terrain compiles too, every pass, on D3D for Windows, with the sky and the biomes on and
        // off and under every main light shadow keyword, soft shadows on and off, as the ocean's
        // passes do (OceanShaderTests.OceanPassesCompile). The other tests read its source as text, so
        // an error in the terrain's own sky glue would draw pink ground with every one of them green.
        [Test]
        public void TheTerrainCompiles()
        {
            var shader = AssetDatabase.LoadAssetAtPath<Shader>("Assets/Shaders/SonomaTerrainTriplanar.shader");
            Assert.IsNotNull(shader, "the terrain shader is missing");
            Assert.IsFalse(ShaderUtil.ShaderHasError(shader), "the terrain shader has an error");

            var sub = ShaderUtil.GetShaderData(shader).GetSerializedSubshader(0);
            string[] mainLight = { null, "_MAIN_LIGHT_SHADOWS", "_MAIN_LIGHT_SHADOWS_CASCADE", "_MAIN_LIGHT_SHADOWS_SCREEN" };
            string[] soft      = { null, "_SHADOWS_SOFT_HIGH" };
            string[] sky       = { null, "_SONOMA_SKY" };
            string[] biomes    = { null, "_SONOMA_BIOMES" };
            string[] none      = { null };
            int compiled = 0;
            var watch = System.Diagnostics.Stopwatch.StartNew();

            for (int p = 0; p < sub.PassCount; p++)
            {
                var pass = sub.GetPass(p);
                bool lit = pass.Name == "ForwardLit";
                foreach (string m in lit ? mainLight : none)
                foreach (string s in lit ? sky : none)
                foreach (string b in lit ? biomes : none)
                foreach (var stage in new[] { UnityEditor.Rendering.ShaderType.Vertex, UnityEditor.Rendering.ShaderType.Fragment })
                foreach (string f in lit && stage == UnityEditor.Rendering.ShaderType.Fragment ? soft : none)
                {
                    var keywords = new System.Collections.Generic.List<string>();
                    foreach (string k in new[] { m, s, b, f }) if (k != null) keywords.Add(k);
                    string label = $"{pass.Name} {stage} [{string.Join(" ", keywords)}]";

                    var info = pass.CompileVariant(stage, keywords.ToArray(),
                        UnityEditor.Rendering.ShaderCompilerPlatform.D3D, BuildTarget.StandaloneWindows64);
                    foreach (var msg in info.Messages)
                    {
                        Assert.IsFalse(msg.severity == UnityEditor.Rendering.ShaderCompilerMessageSeverity.Error,
                            $"{label}: {msg.message} ({msg.file}:{msg.line})");
                        Assert.IsFalse(msg.file != null && msg.file.Contains("Sonoma"),
                            $"{label}: a warning from our own source: {msg.message} ({msg.file}:{msg.line})");
                    }
                    Assert.IsTrue(info.Success, $"{label} did not compile");
                    compiled++;
                }
            }
            TestContext.WriteLine($"{compiled} terrain variants compiled in {watch.Elapsed.TotalSeconds:F1} s");
            Assert.AreEqual(4, sub.PassCount, "the terrain's passes");
        }
    }
}
