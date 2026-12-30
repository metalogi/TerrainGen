using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Sonoma.Core.CoordinateSpace;
using Sonoma.Core.Generation;
using Sonoma.Core.Quadtree;
using Sonoma.Core.Rendering;
using Sonoma.Core.Surface;
using Sonoma.Systems.Configuration;

namespace Sonoma.Tests
{
    // The ground's textures (Docs/M7_Content_Plan.md, M7c): the reduced origin they are sampled from, the
    // packed files, the assets, and SonomaGround.hlsl drawn on the GPU through a probe. Editor-only.
    public class GroundTextureTests
    {
        const string GroundAsset = "Assets/Settings/Ground.asset";
        const string ProbeShader = "Assets/Tests/EditMode/SonomaGroundProbe.shader";
        const int    Size        = 512;

        static GroundSettings Ground()
        {
            var g = AssetDatabase.LoadAssetAtPath<GroundSettings>(GroundAsset);
            Assert.IsNotNull(g, $"{GroundAsset} is missing or is not a GroundSettings");
            return g;
        }

        static BiomeDefinition[] SceneBiomes() =>
            AssetDatabase.LoadAssetAtPath<MacroLayerSettings>("Assets/Settings/EarthMacro.asset").Biomes;

        static IEnumerable<GroundMaterial> Materials() =>
            SceneBiomes().Select(b => b.Ground).Append(Ground().Rock).Append(Ground().Beach).Distinct();

        // The origin the textures add is the world's less a whole number of moduli, and small, so a
        // point's texture coordinate is the same before and after a rebase to well under a texel at every
        // period, near and wide. The mutation is the sum the textures would otherwise use: the origin as
        // a float, which at Earth's radius moves the pattern by up to a quarter of a metre.
        [Test]
        public void ATextureStaysPutThroughARebase()
        {
            var    rng = new Unity.Mathematics.Random(0x6207u);
            double worst = 0.0, worstFloat = 0.0;
            for (int k = 0; k < 2000; k++)
            {
                double3 origin = rng.NextDouble3Direction() * 6371000.0;
                double3 t      = WorldOriginSystem.TextureOrigin(origin);
                Assert.IsTrue(math.all(t >= 0.0) && math.all(t < WorldOriginSystem.TextureModulus), $"{origin} reduced to {t}");
                double3 moduli = (origin - t) / WorldOriginSystem.TextureModulus;
                Assert.IsTrue(math.all(moduli == math.round(moduli)), $"{origin} moved by {moduli} moduli");

                // A point near the camera, from this origin and from the one a rebase puts at the camera.
                float3  camera = rng.NextFloat3Direction() * rng.NextFloat(1000f, 4000f);
                double3 after  = origin + (double3)camera;
                double3 point  = after + (double3)(rng.NextFloat3Direction() * 50f);
                foreach (double period in new[] { 0.125, 2.0, 4.0, 4.0 * GroundTextures.WideScale, 1024.0 })
                {
                    double Off(float3 a, float3 b)
                    {
                        double3 d = ((double3)a - (double3)b) / period;
                        return math.cmax(math.abs(d - math.round(d))) * period;
                    }
                    worst = math.max(worst, Off((float3)(point - origin) + (float3)t,
                                                (float3)(point - after) + (float3)WorldOriginSystem.TextureOrigin(after)));
                    if (period >= 2.0)
                        worstFloat = math.max(worstFloat, Off((float3)(point - origin) + (float3)origin,
                                                              (float3)(point - after) + (float3)after));
                }
            }
            TestContext.WriteLine($"a rebase moves the pattern by at most {worst * 1000:F2} mm; with the float origin {worstFloat * 1000:F0} mm");
            Assert.Less(worst, 0.001, "the texture coordinate moves with the origin");
            Assert.Greater(worstFloat, 0.1, "the float origin should jump, or this tests nothing");
        }

        [Test]
        public void PeriodsSnapToPowersOfTwo()
        {
            foreach (var (metres, want) in new[] { (2f, 2f), (3f, 4f), (2.5f, 2f), (0.01f, 0.125f), (1000f, 64f), (0f, 0.125f) })
                Assert.AreEqual(want, GroundMaterial.SnapPeriod(metres), $"{metres} m");
            Assert.AreEqual(0.0, WorldOriginSystem.TextureModulus % (GroundMaterial.SnapPeriod(1e6f) * GroundTextures.WideScale),
                "the longest period's wide sample does not divide the modulus");
        }

        // The packed files keep C1 of this part: the albedo averages a quarter in each channel, so the
        // ground averages its biome's colour, and the height and the occlusion a half. Read from the PNGs
        // rather than from what the packer said.
        [Test]
        public void PackedTexturesAverageToTheirMeans()
        {
            foreach (GroundMaterial m in Materials())
            {
                double4 albedo = Mean(m.Albedo, srgb: true), detail = Mean(m.Detail, srgb: false);
                TestContext.WriteLine($"{m.name}: albedo {albedo.xyz}, height {albedo.w:F3}, roughness {detail.z:F3}, occlusion {detail.w:F3}, normal {detail.xy}");
                Assert.Less(math.cmax(math.abs(albedo.xyz - GroundMaterial.PackedMean)), 0.0025, $"{m.name}: the albedo tints the ground");
                Assert.AreEqual(0.5, albedo.w, 0.02, $"{m.name}: height");
                Assert.AreEqual(0.5, detail.w, 0.01, $"{m.name}: occlusion");
                Assert.Less(math.cmax(math.abs(detail.xy - 0.5)), 0.02, $"{m.name}: the normals lean one way");
            }
        }

        static double4 Mean(Texture2D asset, bool srgb)
        {
            var t = new Texture2D(2, 2, TextureFormat.RGBA32, false, true);
            try
            {
                Assert.IsTrue(t.LoadImage(File.ReadAllBytes(AssetDatabase.GetAssetPath(asset))), asset.name);
                double4 sum = 0.0;
                Color32[] px = t.GetPixels32();
                foreach (Color32 c in px)
                    sum += srgb ? new double4(Mathf.GammaToLinearSpace(c.r / 255f), Mathf.GammaToLinearSpace(c.g / 255f), Mathf.GammaToLinearSpace(c.b / 255f), c.a / 255f)
                                : new double4(c.r, c.g, c.b, c.a) / 255.0;
                return sum / px.Length;
            }
            finally { Object.DestroyImmediate(t); }
        }

        // Every scene with biomes draws the one GroundSettings, every biome has a ground, and every
        // ground says where it came from. SampleScene, with no macro layer, has none.
        [Test]
        public void EveryBiomeHasAGround()
        {
            foreach (string scene in new[] { "Earth", "SmallPlanet", "Ringworld", "NarrowRing", "Terrarium", "Sandbox" })
            {
                var macro = AssetDatabase.LoadAssetAtPath<MacroLayerSettings>($"Assets/Settings/{scene}Macro.asset");
                Assert.IsNotNull(macro, scene);
                Assert.AreSame(Ground(), macro.Ground, $"{scene}Macro's Ground");
                foreach (BiomeDefinition b in macro.Biomes) Assert.IsNotNull(b.Ground, $"{b.name} has no Ground");
            }
            foreach (GroundMaterial m in Materials())
            {
                Assert.AreEqual(GroundMaterial.SnapPeriod(m.Period), m.Period, $"{m.name}: Period is not a power of two");
                StringAssert.Contains("CC0", m.Source, $"{m.name}: its licence is not recorded");
                StringAssert.Contains("https://", m.Source, $"{m.name}: its source is not recorded");
                foreach (var (t, srgb) in new[] { (m.Albedo, true), (m.Detail, false) })
                {
                    var importer = (TextureImporter)AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(t));
                    Assert.AreEqual(srgb, importer.sRGBTexture, $"{t.name}: sRGB");
                    Assert.AreEqual(TextureImporterMipFilter.BoxFilter, importer.mipmapFilter, $"{t.name}: only a box keeps the mean down the mips");
                }
            }
        }

        [Test]
        public void TheShaderAgreesOnTheConstants()
        {
            string source = ShaderSource.Raw("SonomaGround.hlsl");
            StringAssert.IsMatch($@"#define SONOMA_MAX_GROUND\s+{GroundTextures.MaxSlices}\s", source);
            StringAssert.IsMatch($@"#define SONOMA_GROUND_WIDE\s+{GroundTextures.WideScale:F1}\s", source);
            StringAssert.IsMatch($@"#define SONOMA_GROUND_MEAN\s+{GroundMaterial.PackedMean:F2}\s", source);
            StringAssert.IsMatch($@"#define SONOMA_BUMP_TEXELS\s+{GroundBumpJob.Size:F1}\s", source);
            StringAssert.IsMatch($@"#define SONOMA_BUMP_RANGE\s+{GroundBumpJob.Range:F1}\s", source);
        }

        // The baked cube meets itself at its faces, its slope is one a texel can hold and leans no way, and
        // it is the slope of something: all round any small loop it climbs as much as it falls.
        [Test]
        public void TheBumpsRepeatAndLeanNoWay()
        {
            var     rng  = new Unity.Mathematics.Random(3u);
            float3  most = 0f;
            double3 mean = 0.0, square = 0.0;
            const int N = 40000;
            for (int k = 0; k < N; k++)
            {
                float3 at = rng.NextFloat3(), s = GroundBumpJob.Slope(at);
                most = math.max(most, math.abs(s)); mean += s; square += (double3)s * s;
                float3 over = at + new float3(k % 3 == 0 ? 1f : 0f, k % 3 == 1 ? 1f : 0f, k % 3 == 2 ? 1f : 0f);
                if (k < 2000) Assert.Less(math.cmax(math.abs(GroundBumpJob.Slope(over) - s)), 2e-3f, $"at {at}: the cube does not repeat");
            }
            double3 rms = math.sqrt(square / N);
            TestContext.WriteLine($"slope: rms {rms}, mean {mean / N}, most {most}");
            Assert.Less(math.cmax(most), GroundBumpJob.Range, "a texel cannot hold the slope");
            Assert.Less(math.cmax(math.abs(mean / N)), 0.03, "the bumps lean one way");
            Assert.Greater(math.cmin(rms), 0.8 * math.cmax(rms), "the bumps are steeper one way than another");

            for (int k = 0; k < 50; k++)
            {
                const int   Steps = 400;
                const float R     = 0.02f;
                float3 centre = rng.NextFloat3(), a = rng.NextFloat3Direction(), b = math.normalize(math.cross(a, rng.NextFloat3Direction()));
                double round = 0.0, along = 0.0;
                for (int i = 0; i < Steps; i++)
                {
                    math.sincos(2f * math.PI * i / Steps, out float sin, out float cos);
                    double step = math.dot(GroundBumpJob.Slope(centre + R * (cos * a + sin * b)), cos * b - sin * a);
                    round += step; along += math.abs(step);
                }
                Assert.Less(math.abs(round), 0.01 * along + 1e-3, $"at {centre}: not a slope");
            }
        }

        // On the ground: the bumps turn it, by about their strength, and lean it no way over the kilometre
        // they repeat in; they stay where they are through a rebase, a beach has none, and past the fade
        // there are none, to the bit.
        [Test]
        public void TheBumpsTurnTheGroundsLight()
        {
            using var probe = new Probe();
            var     grass = new Vector4(13f, 0.3f, 0f, 0f);
            Vector4 saved = Shader.GetGlobalVector(WorldOriginSystem.TextureOriginGlobal);
            try
            {
                probe.Bumps(0.1f);
                probe.Look(float3.zero, 1024f, 400f, grass);
                float3  mean = 0f;
                float   tilt = 0f;
                Color[] px   = probe.Draw(2);
                foreach (Color c in px) { mean += new float3(c.r, c.g, c.b) / px.Length; tilt += (c.r * c.r + c.b * c.b) / px.Length; }
                float lean = math.degrees(math.acos(math.saturate(math.normalize(mean).y)));
                TestContext.WriteLine($"tilt {math.sqrt(tilt):F3} rms, leans {lean:F2} degrees");
                Assert.Greater(math.sqrt(tilt), 0.03f, "the bumps do nothing");
                Assert.Less(math.sqrt(tilt), 0.3f, "the bumps are steeper than they say");
                Assert.Less(lean, 0.5f, "the bumps lean the ground");

                double3 centre = math.normalize(new double3(0.61, 0.52, -0.6)) * 6371000.0;
                float3  shift  = new float3(313.7f, -191.2f, 611.3f);
                SetTextureOrigin(centre);
                probe.Look(float3.zero, 200f, 400f, grass);
                Color[] before = probe.Draw(2);
                SetTextureOrigin(centre - (double3)shift);
                probe.Look(shift, 200f, 400f, grass);
                Color[] after = probe.Draw(2);
                SetTextureOrigin(centre);
                Color[] mutant = probe.Draw(2);
                float moved = Difference(before, after), jumped = Difference(before, mutant);
                TestContext.WriteLine($"mean difference {moved:E2} after a rebase, {jumped:E2} with the origin left behind");
                Assert.Less(moved, 0.05f * jumped, "the bumps moved with the origin");

                float Turned()
                {
                    float worst = 0f;
                    foreach (Color c in probe.Draw(2)) worst = math.max(worst, math.max(math.abs(c.r), math.abs(c.b)));
                    return worst;
                }
                probe.Look(float3.zero, 200f, 400f, new Vector4(15f, 0.5f, 1f, 0f));
                Assert.AreEqual(0f, Turned(), "a beach has bumps");
                probe.Look(float3.zero, 200f, Ground().WideFadeEnd + 100f, grass);
                Assert.AreEqual(0f, Turned(), "past the fade the ground is still turned");
            }
            finally { Shader.SetGlobalVector(WorldOriginSystem.TextureOriginGlobal, saved); }
        }

        // What cannot be drawn is refused by name, and a push a frame allocates nothing.
        [Test]
        public void GroundTexturesRefuseAndDoNotAllocate()
        {
            GroundSettings ground = Ground();
            var bare   = ScriptableObject.CreateInstance<BiomeDefinition>();
            var small  = ScriptableObject.CreateInstance<GroundMaterial>();
            var pixel  = new Texture2D(4, 4, TextureFormat.RGBA32, true);
            var extras = Enumerable.Range(0, 9).Select(_ => ScriptableObject.CreateInstance<GroundMaterial>()).ToArray();
            var many   = extras.Take(8).Select(_ => ScriptableObject.CreateInstance<BiomeDefinition>()).ToArray();
            try
            {
                bare.name = "Bare";
                StringAssert.Contains("Bare", Assert.Throws<System.ArgumentException>(() => new GroundTextures(ground, new[] { bare })).Message);
                small.name  = "Small";
                small.Albedo = small.Detail = pixel;
                bare.Ground = small;
                StringAssert.Contains("must match", Assert.Throws<System.ArgumentException>(() => new GroundTextures(ground, new[] { bare })).Message);
                for (int k = 0; k < many.Length; k++) many[k].Ground = extras[k];
                StringAssert.Contains("more than 8", Assert.Throws<System.ArgumentException>(() => new GroundTextures(ground, many)).Message);

                using var textures = new GroundTextures(ground, SceneBiomes());
                Assert.AreEqual(Materials().Count(), textures.SliceCount, "a slice for each ground, shared ones once");
                System.Action push = () => textures.Push(true, 0f, true);
                push();
                Assert.AreEqual(0, GcAllocations.Count(push), "a push allocates");
            }
            finally
            {
                foreach (Object o in extras.Cast<Object>().Concat(many).Append(bare).Append(small).Append(pixel)) Object.DestroyImmediate(o);
            }
            Assert.AreEqual(Vector4.zero, Shader.GetGlobalVector(GroundTextures.ParamsGlobal), "disposing left the shader a ground");
        }

        // The rule the look rests on, drawn: whatever the ground, its textures average to the flat colour
        // close up, and leave it alone, to the bit, past their fade. Each biome at its own centre, a beach
        // and a cliff alone, and halves of two, where the higher texture shows through. A patch of whole
        // wide periods, seen square on.
        [Test]
        public void TheTexturesAverageToTheFlatColour()
        {
            using var probe = new Probe();
            var cases = new List<(string Name, Vector4 Climate)>();
            foreach (var (asset, _, c) in MacroTests.BiomeTable)
                cases.Add((Path.GetFileNameWithoutExtension(asset), new Vector4(c.Temperature, c.Moisture, 0f, 0f)));
            cases.Add(("beach", new Vector4(15f, 0.5f, 1f, 0f)));
            cases.Add(("cliff", new Vector4(15f, 0.5f, 0f, 1f)));
            cases.Add(("half beach", new Vector4(13f, 0.3f, 0.5f, 0f)));
            cases.Add(("half cliff", new Vector4(13f, 0.3f, 0f, 0.5f)));
            cases.Add(("tundra and ice", new Vector4(-14.5f, 0.5f, 0f, 0f)));

            float extent = 64f;   // the longest wide period
            foreach (var (name, climate) in cases)
            {
                probe.Look(new float3(0f, 0f, 0f), extent, distance: 5f, climate);
                float3 flat = probe.Mean(1), near = probe.Mean(0);
                float3 off  = math.abs(near / flat - 1f);
                float  variation = probe.Deviation(0);
                TestContext.WriteLine($"{name}: flat {flat}, textured {near}, off by {math.cmax(off) * 100:F1}%, deviation {variation * 100:F0}%");
                Assert.Less(math.cmax(off), 0.05f, $"{name}: the textures shift the ground's colour");
                Assert.Greater(variation, 0.02f, $"{name}: the textures draw nothing");

                probe.Look(new float3(0f, 0f, 0f), extent, distance: Ground().WideFadeEnd + 100f, climate, wet: 1f);
                Assert.AreEqual(0f, probe.Worst(0, 1), $"{name}: past the fade the ground is not its flat colour");
            }
        }

        // The pattern itself through a rebase, on the GPU: one patch of ground at Earth's radius drawn from
        // two origins is one image. The mutation draws the second with the first's reduced origin.
        [Test]
        public void TheDrawnPatternStaysPutThroughARebase()
        {
            using var probe = new Probe();
            double3 centre = math.normalize(new double3(0.61, 0.52, -0.6)) * 6371000.0;
            float3  shift  = new float3(313.7f, -191.2f, 611.3f);
            var     grass  = new Vector4(13f, 0.3f, 0f, 0f);
            Vector4 saved  = Shader.GetGlobalVector(WorldOriginSystem.TextureOriginGlobal);
            try
            {
                SetTextureOrigin(centre);
                probe.Look(float3.zero, 4f, 5f, grass);
                Color[] before = probe.Draw(0);
                SetTextureOrigin(centre - (double3)shift);
                probe.Look(shift, 4f, 5f, grass);
                Color[] after = probe.Draw(0);
                SetTextureOrigin(centre);
                Color[] mutant = probe.Draw(0);

                float moved = Difference(before, after), jumped = Difference(before, mutant);
                TestContext.WriteLine($"mean difference {moved:E2} after a rebase, {jumped:E2} with the origin left behind");
                Assert.Less(moved, 0.05f * jumped, "the pattern moved with the origin");
            }
            finally { Shader.SetGlobalVector(WorldOriginSystem.TextureOriginGlobal, saved); }
        }

        static void SetTextureOrigin(double3 origin)
        {
            double3 t = WorldOriginSystem.TextureOrigin(origin);
            Shader.SetGlobalVector(WorldOriginSystem.TextureOriginGlobal, new Vector4((float)t.x, (float)t.y, (float)t.z, 0f));
        }

        static float Difference(Color[] a, Color[] b)
        {
            double sum = 0.0;
            for (int i = 0; i < a.Length; i++) sum += math.abs(a[i].r - b[i].r) + math.abs(a[i].g - b[i].g) + math.abs(a[i].b - b[i].b);
            return (float)(sum / (3 * a.Length));
        }

        // The textures' normals stay unit, lean no way on the whole whichever way the ground faces, and
        // do vary it. The probe has no bumps unless asked: they are wider than these patches.
        [Test]
        public void TheNormalsAverageToTheGrounds()
        {
            using var probe = new Probe();
            foreach (float3 n in new[] { new float3(0, 1, 0), new float3(0, -1, 0), new float3(1, 0, 0), math.normalize(new float3(-1, 2, 0.5f)), math.normalize(new float3(1, 1, 1)) })
            {
                probe.Look(float3.zero, 16f, 5f, new Vector4(-7f, 0.5f, 0f, 0f), normal: n);
                float3 mean = 0f;
                float  worstLength = 0f;
                Color[] px = probe.Draw(2);
                foreach (Color c in px)
                {
                    var v = new float3(c.r, c.g, c.b);
                    mean += v / px.Length;
                    worstLength = math.max(worstLength, math.abs(math.length(v) - 1f));
                }
                float lean = math.degrees(math.acos(math.saturate(math.dot(math.normalize(mean), n))));
                TestContext.WriteLine($"{n}: leans {lean:F2} degrees, mean length {math.length(mean):F3}");
                Assert.Less(worstLength, 1e-3f, $"{n}: not a unit normal");
                Assert.Less(lean, 2f, $"{n}: the ground leans");
                Assert.Less(math.length(mean), 0.995f, $"{n}: the textures' normals do nothing");
            }
        }

        // The rule holds for the lit ground too: dry ground seen across the light is hardly brighter for its
        // shine, whatever its biome, and a fully rough surface has none. URP's whole specular term, which
        // M7c was first built with, adds about a quarter to the rainforest's. Wet ground does glint towards
        // the light, or this would pass with no shine at all.
        [Test]
        public void DryGroundKeepsItsColourInTheLight()
        {
            using var probe = new Probe();
            foreach (var (asset, _, c) in MacroTests.BiomeTable)
            {
                string name    = Path.GetFileNameWithoutExtension(asset);
                var    climate = new Vector4(c.Temperature, c.Moisture, 0f, 0f);
                probe.Look(float3.zero, 4f, 5f, climate);
                float flat = math.dot(probe.Mean(1), new float3(0.2126f, 0.7152f, 0.0722f));

                probe.Light(sun: 40f, eye: 10f, between: 90f);
                float3 dry = probe.Mean(4);
                probe.Look(float3.zero, 4f, 5f, climate, wet: 1f);
                probe.Light(sun: 40f, eye: 10f, between: 180f);
                float3 wet = probe.Mean(4);
                TestContext.WriteLine($"{name}: the shine adds {100f * dry.x / dry.y / flat:F1}% dry across the light, {100f * wet.x / wet.y / flat:F0}% wet towards it");
                Assert.Less(dry.x / dry.y, 0.05f * flat, $"{name}: the shine brightens dry ground");
                Assert.AreEqual(0f, dry.z + wet.z, $"{name}: a fully rough surface shines");
                Assert.Greater(wet.x / wet.y, 0.02f, $"{name}: wet ground has no glint");
            }
        }

        // Two axes a point, and no jump as the surface turns: neighbouring pixels of a patch of directions
        // never differ by much, except around the one direction where all three axes tie.
        [Test]
        public void TheProjectionTurnsWithoutAJump()
        {
            using var probe = new Probe();
            // Directions from where x leads, across to where y does, z changing places with each on the way
            // and staying clear of the tie.
            probe.Patch(new float3(1f, 0.05f, 0.3f), new float3(0f, 2f, 0f), new float3(0f, 0f, 0.3f));
            Color[] px = probe.Draw(3);
            float worst = 0f;
            for (int y = 0; y < Size; y++)
            for (int x = 1; x < Size; x++)
            {
                Color a = px[y * Size + x - 1], b = px[y * Size + x];
                Assert.AreEqual(1f, b.r + b.g + b.b, 1e-3f, "the weights do not sum to one");
                worst = math.max(worst, math.max(math.abs(a.r - b.r), math.max(math.abs(a.g - b.g), math.abs(a.b - b.b))));
            }
            TestContext.WriteLine($"largest step between pixels {worst:F3}");
            Assert.Less(worst, 0.03f, "the projection jumps");
        }

        // The probe shader with the shipped ground, biomes and tables bound, drawing one patch.
        sealed class Probe : System.IDisposable
        {
            readonly Material       _material;
            readonly RenderTexture  _target;
            readonly Texture2D      _read;
            readonly GroundTextures _textures;
            Vector4                 _camera;

            public Probe()
            {
                var shader = AssetDatabase.LoadAssetAtPath<Shader>(ProbeShader);
                Assert.IsNotNull(shader, $"{ProbeShader} is missing");
                Assert.IsFalse(ShaderUtil.ShaderHasError(shader), "the probe shader has an error");
                _material = new Material(shader);
                _target   = new RenderTexture(Size, Size, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
                _read     = new Texture2D(Size, Size, TextureFormat.RGBAFloat, false, true);
                BiomeDefinition[] biomes = SceneBiomes();
                _textures = new GroundTextures(Ground(), biomes);
                _textures.Push(true, 0f, true);

                var s  = SurfaceDef.CubeSphere(6371000.0);
                var p  = MacroParams.Create(s, HeightParams.Create(s, 33, 0.0, 20, 1000f, 0.5f, 2f, 42u), new MacroConfig
                {
                    LevelCount = 1, Persistence = 0.5f, Biomes = MacroTests.BiomeConfigs, BiomeSharpness = MacroTests.BiomeSharpness,
                    TemperatureScale = MacroTests.TemperatureScale, MoistureScale = MacroTests.MoistureScale,
                });
                Vector4[] temperature = new Vector4[Biomes.MaxBiomes / 4], moisture = new Vector4[Biomes.MaxBiomes / 4];
                TerrainRoot.PushedBiomeTable(p, temperature, moisture, out Vector4 table);
                _material.SetVectorArray("_SonomaBiomeTemperature", temperature);
                _material.SetVectorArray("_SonomaBiomeMoisture", moisture);
                _material.SetVectorArray("_SonomaBiomeColors", biomes.Select(b => (Vector4)b.Color.linear).ToArray());
                _material.SetVector("_SonomaBiomeParams", table);
                _material.SetVector("_ProbeCliffColor", new Color(0.4f, 0.35f, 0.3f).linear);
                Bumps(0f);
            }

            public void Bumps(float strength) =>
                _material.SetVector("_SonomaGroundBump", new Vector4(1f / GroundTextures.BumpRepeat(17f), strength, 0f, 0f));

            // A square of ground facing `normal`, centred on `at`, every point of it about `distance` away.
            public void Look(float3 at, float extent, float distance, Vector4 climate, float wet = 0f, float3 normal = default)
            {
                if (math.all(normal == 0f)) normal = new float3(0, 1, 0);
                float3 across = math.normalize(math.cross(normal, math.abs(normal.z) < 0.9f ? new float3(0, 0, 1) : new float3(1, 0, 0)));
                float3 up     = math.cross(across, normal);
                Patch(at - 0.5f * extent * (across + up), across * extent, up * extent);
                _material.SetVector("_ProbeNormal", new Vector4(normal.x, normal.y, normal.z, 0f));
                _material.SetVector("_ProbeClimate", climate);
                _material.SetVector("_ProbeWet", new Vector4(wet, 0f, 0f, 0f));
                float3 c = at + normal * distance;
                _camera  = new Vector4(c.x, c.y, c.z, 0f);
            }

            // The sun and the eye at these heights over flat ground, in degrees, and this far apart round it.
            public void Light(float sun, float eye, float between)
            {
                float3 At(float up, float round)
                {
                    math.sincos(math.radians(new float2(up, round)), out float2 s, out float2 c);
                    return new float3(c.x * c.y, s.x, c.x * s.y);
                }
                float3 l = At(sun, 0f), e = At(eye, between);
                _material.SetVector("_ProbeLight", new Vector4(l.x, l.y, l.z, 0f));
                _material.SetVector("_ProbeEye",   new Vector4(e.x, e.y, e.z, 0f));
            }

            public void Patch(float3 corner, float3 across, float3 up)
            {
                _material.SetVector("_ProbeAt",     new Vector4(corner.x, corner.y, corner.z, 0f));
                _material.SetVector("_ProbeAcross", new Vector4(across.x, across.y, across.z, 0f));
                _material.SetVector("_ProbeUp",     new Vector4(up.x, up.y, up.z, 0f));
            }

            public Color[] Draw(int pass)
            {
                Vector4 camera = Shader.GetGlobalVector("_WorldSpaceCameraPos");
                using (var cmd = new CommandBuffer { name = "Ground probe" })
                {
                    cmd.SetRenderTarget(_target);
                    cmd.SetGlobalVector("_WorldSpaceCameraPos", _camera);
                    cmd.DrawProcedural(Matrix4x4.identity, _material, pass, MeshTopology.Triangles, 3);
                    cmd.SetGlobalVector("_WorldSpaceCameraPos", camera);
                    Graphics.ExecuteCommandBuffer(cmd);
                }
                var before = RenderTexture.active;
                RenderTexture.active = _target;
                _read.ReadPixels(new Rect(0, 0, Size, Size), 0, 0);
                RenderTexture.active = before;
                return _read.GetPixels();
            }

            public float3 Mean(int pass)
            {
                double3 sum = 0.0;
                Color[] px  = Draw(pass);
                foreach (Color c in px) sum += new double3(c.r, c.g, c.b);
                return (float3)(sum / px.Length);
            }

            // The green channel's standard deviation over its mean.
            public float Deviation(int pass)
            {
                Color[] px = Draw(pass);
                double mean = px.Average(c => (double)c.g);
                return (float)(math.sqrt(px.Average(c => (c.g - mean) * (c.g - mean))) / mean);
            }

            public float Worst(int pass, int other)
            {
                Color[] a = Draw(pass), b = Draw(other);
                float worst = 0f;
                for (int i = 0; i < a.Length; i++)
                    worst = math.max(worst, math.max(math.abs(a[i].r - b[i].r), math.max(math.abs(a[i].g - b[i].g), math.abs(a[i].b - b[i].b))));
                return worst;
            }

            public void Dispose()
            {
                _textures.Dispose();
                Object.DestroyImmediate(_material);
                _target.Release();
                Object.DestroyImmediate(_target);
                Object.DestroyImmediate(_read);
            }
        }
    }
}
