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

        // The skybox is AtmosphereSkybox.mat, and the ambient is not taken from it: the sky is drawn
        // from per-frame globals and is black from orbit, which no ambient probe baked from it could
        // follow. The sky path lights by TerrainSettings' ambient; SampleScene's material reads the
        // SH, so its Trilight colours are fitted to the default skybox's probe it had before.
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
                int mode = int.Parse(SceneConfig.Field(rs, "m_AmbientMode", @"(\d+)"), CultureInfo.InvariantCulture);
                Assert.AreNotEqual(0, mode, $"{s.Scene} takes its ambient from the skybox");
            }
        }

        // Each scene runs its world's atmosphere, through its TerrainSettings, and each asset is one
        // AtmosphereParams accepts.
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
                Assert.IsTrue(atmosphere.ToParams().Enabled, $"{s.Atmosphere}");

                // The haze's colour moved here from TerrainSettings, unchanged, and the sea's
                // gradient from Ocean.mat's default, so the terrain and the sea draw what they drew.
                Assert.AreEqual(new Color(0.5f, 0.6f, 0.75f, 1f), atmosphere.HazeColor, $"{s.Atmosphere}: HazeColor");
                Assert.AreEqual(0.35f, atmosphere.SkyGradientHeight, $"{s.Atmosphere}: SkyGradientHeight");
            }

            // The terrarium's air fills it: its axis, 10 km in, is inside the atmosphere.
            var terrarium = AssetDatabase.LoadAssetAtPath<AtmosphereSettings>("Assets/Settings/TerrariumAtmosphere.asset");
            double radius = double.Parse(SceneConfig.Field(SceneConfig.TerrainRoot("TerrariumStress"), "Radius", @"(\S+)"),
                                         CultureInfo.InvariantCulture);
            Assert.GreaterOrEqual((double)terrarium.Thickness, radius, "the terrarium's axis is above its air");
            // The planets' and rings' air reaches past the haze's scale height many times, and the
            // sky is black long before orbit.
            foreach (string world in new[] { "Earth", "SmallPlanet", "Ringworld", "NarrowRing" })
            {
                var a = AssetDatabase.LoadAssetAtPath<AtmosphereSettings>($"Assets/Settings/{world}Atmosphere.asset");
                var t = AssetDatabase.LoadAssetAtPath<TerrainSettings>($"Assets/Settings/{world}TerrainSettings.asset");
                Assert.GreaterOrEqual(a.Thickness, 3f * t.HazeScaleHeight, $"{world}: the sky dims inside the haze");
                Assert.LessOrEqual(a.Thickness + a.FadeDistance, 100000f, $"{world}: the sky is not black by 100 km");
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

        // ---- The render check (Docs/Atmosphere_Plan.md, Step 4) --------------------------------------

        const string ProbeShader = "Assets/Tests/EditMode/SonomaSkyProbe.shader";
        const int    Probes      = 64;
        const int    SkyboxSteps = 16; // SONOMA_SKYBOX_STEPS

        struct Probe
        {
            public string  Name;
            public double3 Eye, Dir, Sun;
        }

        // A value as the shader receives it: a float, or a unit vector normalised in float.
        static double3 AsFloat(double3 v) => (double3)(float3)v;
        static double3 Unit(double3 v)    => (double3)math.normalize((float3)v);

        static double3 Elevated(double degrees, double azimuth = 0.0)
        {
            double e = math.radians(degrees), a = math.radians(azimuth);
            return new double3(math.cos(e) * math.cos(a), math.sin(e), math.cos(e) * math.sin(a));
        }

        static Probe P(string name, double3 eye, double3 dir, double3 sun) =>
            new Probe { Name = name, Eye = AsFloat(eye), Dir = Unit(dir), Sun = Unit(sun) };

        // The rays the check draws in each world: from the ground by day, at sunset and at night, into
        // the ground, at the sun's disc and its halo, and, on Earth and the plane, from above the air.
        static (string World, SurfaceDef Surface, Probe[] Rays)[] Worlds()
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
                P("the zenith, to the far side",   ringFloor, new double3(0, 1, 0),        Elevated(60)),
                P("along the axis, out a rim",     ringFloor, new double3(0, 0.34, 0.94),  Elevated(60)),
                P("10 degrees across",             ringFloor, Elevated(10),                Elevated(60)),
                P("night, the zenith",             ringFloor, new double3(0, 1, 0),        Elevated(-60)),
            };

            var terrariumSurface = SurfaceDef.Cylinder(10000.0, 30000.0, 8, 4);
            double3 terrariumFloor = new double3(0, -(terrariumSurface.Radius - 2.0), 0.5 * terrariumSurface.Length);
            var terrarium = new[]
            {
                P("the zenith, to the far side",   terrariumFloor, new double3(0, 1, 0),   Elevated(60)),
                P("along the axis, out a rim",     terrariumFloor, new double3(0, 0.1, 1), Elevated(60)),
                P("30 degrees across",             terrariumFloor, Elevated(30, 90),       Elevated(60)),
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
                ("Earth",     SurfaceDef.CubeSphere(R), earth),
                ("the ring",  ringSurface,             ring),
                ("the terrarium", terrariumSurface,    terrarium),
                ("a plane",   SurfaceDef.PlaneGrid(1000.0, 4, 4), plane),
            };
        }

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

        // The skybox's function, drawn on the GPU through the probe, against AtmosphereModel in double
        // with the same steps, reading the same baked table: what is left is the shader's float and the
        // texture's filtering. That is the test that catches the shader drifting from the C#.
        [Test]
        public void TheSkyboxDrawsTheModel()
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
                foreach (var (world, surface, rays) in Worlds())
                {
                    var model = AtmosphereModel.Create(surface, AtmosphereScattering.EarthLike);
                    luts?.Dispose();
                    luts = new AtmosphereLuts();
                    luts.Bake(model);
                    luts.Push();
                    AtmosphereLuts.PushModel(model, disc);
                    Shader.SetGlobalVector("_SonomaSurface", new Vector4((float)surface.Type, (float)surface.Radius, 0f, (float)surface.Length));

                    var eyes = new Vector4[Probes]; var dirs = new Vector4[Probes]; var suns = new Vector4[Probes];
                    for (int i = 0; i < Probes; i++)
                    {
                        Probe p = rays[math.min(i, rays.Length - 1)];
                        eyes[i] = new Vector4((float)p.Eye.x, (float)p.Eye.y, (float)p.Eye.z, 0f);
                        dirs[i] = new Vector4((float)p.Dir.x, (float)p.Dir.y, (float)p.Dir.z, 0f);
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

                    var sun = new TableSun<ArrayTable>
                    {
                        Table = new ArrayTable { Data = AtmosphereLutTests.Read(luts.Transmittance), Width = AtmosphereTables.TransmittanceWidth },
                        Top   = model.Air.Height,
                    };
                    for (int i = 0; i < rays.Length; i++)
                    {
                        Probe   p      = rays[i];
                        double  ground = AtmosphereShell.GroundDistance(surface, p.Eye, p.Dir);
                        double3 want   = model.InScatter(p.Eye, p.Dir, p.Sun, ground, SkyboxSteps, out double3 T, sun) + model.Air.NightSky;
                        want += ground < double.PositiveInfinity
                              ? T * model.GroundColor(p.Eye + p.Dir * ground, p.Sun, sun)
                              : SunDisc(model, p.Eye, p.Dir, p.Sun, T, disc);
                        Color   c   = read.GetPixel(i, 0);
                        var     got = new double3(c.r, c.g, c.b);
                        string  line = $"{world}, {p.Name}: shader ({got.x:G4}, {got.y:G4}, {got.z:G4}), model ({want.x:G4}, {want.y:G4}, {want.z:G4})";
                        report.AppendLine(line);
                        if (!math.all(math.abs(got - want) <= 2e-4 + 0.03 * math.abs(want)))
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
            Assert.IsEmpty(failures.ToString(), "rays where the skybox is more than 3% off the model:\n" + failures);
        }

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
    }
}
