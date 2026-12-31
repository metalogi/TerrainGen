using System;
using System.Linq;
using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using Sonoma.Core.Content;
using Sonoma.Core.Generation;
using Sonoma.Systems.Configuration;

namespace Sonoma.Tests
{
    // How light falls in a forest, and how it looks past its last trees (Docs/M7_Content_Plan.md, M7e, F5 and
    // F6): SonomaForest.hlsl against the C# and against drawn trees. Editor-only, on the GPU.
    public class ForestLightTests
    {
        const int Probes = 128;
        static readonly int ParamsId = Shader.PropertyToID("_SonomaForestParams");

        // Its table's read, the sunlit share, the sine over sloping ground, the far band and the biomes' trees.
        [Test]
        public void TheShaderReadsTheForestAsTheJobsDo()
        {
            var forest = AssetDatabase.LoadAssetAtPath<ForestSettings>("Assets/Settings/Forest.asset");
            var assets = AssetDatabase.LoadAssetAtPath<MacroLayerSettings>("Assets/Settings/EarthMacro.asset").Biomes;
            var biomes = Array.ConvertAll(assets, b => b.ToTrees());
            var p      = MacroTests.For("EarthStress");
            var hp     = MacroTests.SceneParams(p, MacroTests.RoughParams(p.Scene));
            var mp     = MacroParams.Create(p.Surface, hp, p.Config);
            using var table = forest.Canopy.ToNative(Allocator.Temp);
            var shader   = AssetDatabase.LoadAssetAtPath<Shader>("Assets/Tests/EditMode/SonomaForestProbe.shader");
            Assert.IsFalse(ShaderUtil.ShaderHasError(shader), "the probe shader has an error");
            var material = new Material(shader);
            var canopy   = new Texture2D(ForestCanopy.Densities, ForestCanopy.Elevations, TextureFormat.RGBAFloat, false, true)
                { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            var target   = new RenderTexture(4 * Probes, 1, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
            var read     = new Texture2D(4 * Probes, 1, TextureFormat.RGBAFloat, false, true);
            try
            {
                canopy.SetPixelData(Array.ConvertAll(forest.Canopy.Values, v => (Vector4)v), 0); canopy.Apply(false);
                const float Full = 0.7f;
                material.SetTexture("_SonomaForestCanopy", canopy);
                material.SetVector(ParamsId, new Vector4(Full, 900f, 0.01f, 0.4f));
                material.SetVectorArray("_SonomaForestBiomes", Enumerable.Range(0, 8).Select(b => b < biomes.Length ? (Vector4)new float4(biomes[b].Tint, biomes[b].Size) : Vector4.zero).ToArray());
                BiomeShaderTests.Push(material, mp);

                var rng = new Unity.Mathematics.Random(0xF0E57u);
                var a = new Vector4[Probes]; var b4 = new Vector4[Probes]; var dir = new Vector4[Probes]; var up = new Vector4[Probes]; var ground = new Vector4[Probes];
                for (int k = 0; k < Probes; k++)
                {
                    a[k]  = new Vector4(rng.NextFloat(0f, 2.1f), rng.NextFloat(0f, 1f), rng.NextFloat(), k / (Probes - 1f));
                    b4[k] = new Vector4(rng.NextFloat(), rng.NextFloat(-20f, 32f), rng.NextFloat(), rng.NextFloat());
                    float3 u = rng.NextFloat3Direction(), d = rng.NextFloat3Direction();
                    if (math.dot(u, d) < 0f) d = -d;
                    up[k] = (Vector3)u; dir[k] = (Vector3)d;
                    ground[k] = (Vector3)((u + 0.8f * rng.NextFloat() * math.normalize(math.cross(u, rng.NextFloat3Direction()))) * rng.NextFloat(0.5f, 2f));
                }
                material.SetVectorArray("_ProbeA", a); material.SetVectorArray("_ProbeB", b4);
                material.SetVectorArray("_ProbeDir", dir); material.SetVectorArray("_ProbeUp", up); material.SetVectorArray("_ProbeGround", ground);
                var before = RenderTexture.active;
                using (var commands = new UnityEngine.Rendering.CommandBuffer())
                {
                    commands.SetRenderTarget(target);
                    commands.DrawProcedural(Matrix4x4.identity, material, 1, MeshTopology.Triangles, 3);
                    Graphics.ExecuteCommandBuffer(commands);
                }
                RenderTexture.active = target;
                read.ReadPixels(new Rect(0, 0, 4 * Probes, 1), 0, 0);
                RenderTexture.active = before;

                float look = 0f, sine = 0f, left = 0f, one = 0f, wood = 0f; int under = 0;
                for (int k = 0; k < Probes; k++)
                {
                    float4 Out(int o) => (Vector4)read.GetPixel(4 * k + o, 0);
                    // The sampler blends in steps of 1/256 of an entry.
                    look = math.max(look, math.cmax(math.abs(Out(0).xy - ForestCanopy.Look(table, a[k].x, a[k].y).xy)));
                    float h = 1f - a[k].z;
                    look = math.max(look, math.abs(Out(0).z - (1f - ForestCanopy.Look(table, a[k].x * h * h, a[k].y).z)));

                    float3 u = (Vector3)up[k], d = (Vector3)dir[k], g = (Vector3)ground[k];
                    float  along = math.length(d - u * math.dot(u, d)), rise = math.max(math.dot(g, d) / math.dot(g, u), 0f);
                    if (rise == 0f) under++;
                    sine = math.max(sine, math.abs(Out(1).x - rise / math.sqrt(rise * rise + along * along)));

                    double mean = 0.0; const int Many = 4096;
                    for (int i = 0; i < Many; i++) { double s = ForestJobTests.Standing((i + 0.5f) / Many, a[k].w); mean += s * s / Many; }
                    left = math.max(left, math.abs(Out(1).y - (float)mean));
                    one  = math.max(one, math.abs(Out(1).z - ForestJobTests.Standing(b4[k].w, a[k].w)));

                    var    weights = Biomes.Classify(b4[k].y, b4[k].z, mp);
                    float4 of = 0f;
                    for (int b = 0; b < biomes.Length; b++) of += weights[b] * new float4(biomes[b].Tint, biomes[b].Size);
                    wood = math.max(wood, math.cmax(math.abs(Out(2) - new float4(of.xyz, b4[k].x * Full * of.w * of.w))));
                }
                TestContext.WriteLine($"worst: table {look:F5}, sine {sine:F6}, left in the band {left:F5}, one tree {one:F6}, biomes' trees {wood:F6}; {under} seen from under the ground");
                Assert.Less(look, 3e-3f); Assert.Less(sine, 1e-4f); Assert.Less(left, 1e-3f); Assert.Less(one, 1e-4f); Assert.Less(wood, 1e-3f);
                Assert.Greater(under, 0);
                float At(float band) => ((Vector4)read.GetPixel(4 * (int)math.round(band * (Probes - 1)) + 1, 0)).y;
                Assert.AreEqual(1f, At(0f), 1e-6f, "trees are smaller before the band"); Assert.AreEqual(0f, At(1f), 1e-6f, "trees are left past it");
            }
            finally { foreach (var o in new UnityEngine.Object[] { material, canopy, target, read }) UnityEngine.Object.DestroyImmediate(o); }
        }

        // The crowns drawn on the far ground change no mean, so it stays the colour of the trees it stands for;
        // they cover the share the canopy table says at every mip, and lie the same after a rebase.
        [Test]
        public void TheFarCrownsKeepTheMean()
        {
            const int Wide = 8192;
            var rows = new System.Collections.Generic.List<Vector4>();
            foreach (float pixel in new[] { 0.5f, 1.4f, 2.8f, 4f }) rows.Add(new Vector4(0f, 1f, pixel, 1f));
            int first = rows.Count;
            foreach (float pixel in new[] { 0.7f, 1.4f })
            foreach (float density in new[] { 0.15f, 0.4f, 0.7f })
            foreach (float sine in new[] { 0.1f, 0.25f, 0.5f, 0.95f }) rows.Add(new Vector4(density, sine, pixel, 0f));

            var forest   = AssetDatabase.LoadAssetAtPath<ForestSettings>("Assets/Settings/Forest.asset");
            var shader   = AssetDatabase.LoadAssetAtPath<Shader>("Assets/Tests/EditMode/SonomaForestProbe.shader");
            var material = new Material(shader);
            var crowns   = ForestCrownJob.Bake();
            var canopy   = new Texture2D(ForestCanopy.Densities, ForestCanopy.Elevations, TextureFormat.RGBAFloat, false, true)
                { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            var target   = new RenderTexture(Wide, rows.Count, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
            var read     = new Texture2D(Wide, rows.Count, TextureFormat.RGBAFloat, false, true);
            try
            {
                canopy.SetPixelData(Array.ConvertAll(forest.Canopy.Values, v => (Vector4)v), 0); canopy.Apply(false);
                material.SetTexture("_SonomaForestCanopy", canopy); material.SetTexture("_SonomaForestCrowns", crowns);
                material.SetVector("_SonomaTextureOrigin", Vector4.zero);
                var a = new Vector4[Probes]; rows.CopyTo(a);
                material.SetVectorArray("_ProbeA", a);
                var before = RenderTexture.active;
                using (var commands = new UnityEngine.Rendering.CommandBuffer())
                {
                    commands.SetRenderTarget(target);
                    commands.DrawProcedural(Matrix4x4.identity, material, 2, MeshTopology.Triangles, 3);
                    Graphics.ExecuteCommandBuffer(commands);
                }
                RenderTexture.active = target;
                read.ReadPixels(new Rect(0, 0, Wide, rows.Count), 0, 0);
                RenderTexture.active = before;
                var texels = read.GetPixelData<float4>(0);
                float4 At(int row, int x) => texels[row * Wide + x];
                for (int r = 0; r < rows.Count; r++) Assert.AreEqual(r, At(r, 0).w, "a row out of place");

                var wrong = new System.Text.StringBuilder();
                for (int r = 0; r < rows.Count; r++)
                {
                    float4 v = rows[r];
                    if (r < first)
                    {
                        float moved = 0f, else_ = 0f; float2 over = 0f;
                        for (int x = 0; x < Wide; x++)
                        {
                            float4 t = At(r, x);
                            moved = math.max(moved, math.abs(t.x - t.y)); else_ = math.max(else_, math.abs(t.x - t.z));
                            over += math.select((float2)0f, (float2)(1f / Wide), t.x > new float2(0.9f, 0.7f));
                        }
                        TestContext.WriteLine($"{v.z} m a pixel: over 0.9 {over.x:F3}, over 0.7 {over.y:F3}; {moved:F4} between a place and the same after a rebase, {else_:F2} from another");
                        if (math.abs(over.x - 0.1f) > 0.05f || math.abs(over.y - 0.3f) > 0.07f || moved > 0.02f || else_ < 0.5f) wrong.Append($"the texture at {v.z} m; ");
                        continue;
                    }
                    // The light and the colour count by how much of a place is hidden.
                    float3 mean = 0f, square = 0f; float met = 0f;
                    for (int x = 0; x < Wide; x++)
                    {
                        float3 t = At(r, x).xyz;
                        mean += t * new float3(1f + t.z, 1f + t.z, 1f) / Wide; square += t * t / Wide; met += (t.x != 0f ? 1f : 0f) / Wide;
                    }
                    float3 spread = math.sqrt(square);
                    TestContext.WriteLine($"{v.z} m a pixel, density {v.x}, sine {v.y}: means {mean:F3}, spreads {spread:F2}; {met:F3} met a crown");
                    if (math.cmax(math.abs(mean.xy)) > 0.1f || math.abs(mean.z) > 0.25f) wrong.Append($"density {v.x} at sine {v.y}, {v.z} m; ");
                    if (v.x > 0.3f && spread.x < 0.05f) wrong.Append($"no grain at density {v.x}, sine {v.y}, {v.z} m; ");
                }
                Assert.AreEqual("", wrong.ToString());
            }
            finally { foreach (var o in new UnityEngine.Object[] { material, canopy, crowns, target, read }) UnityEngine.Object.DestroyImmediate(o); }
        }

        // -- Pictures --------------------------------------------------------

        // The mean of a picture's light, in levels: averaged as light and encoded after, as an eye far enough
        // off sees it. A mean of the bytes calls a rough picture darker than a smooth one of the same light.
        static float3 Mean(Color32[] picture)
        {
            float3 sum = 0f;
            foreach (var c in picture) sum += new float3(Mathf.GammaToLinearSpace(c.r / 255f), Mathf.GammaToLinearSpace(c.g / 255f), Mathf.GammaToLinearSpace(c.b / 255f));
            sum /= picture.Length;
            return 255f * new float3(Mathf.LinearToGammaSpace(sum.x), Mathf.LinearToGammaSpace(sum.y), Mathf.LinearToGammaSpace(sum.z));
        }

        static float Levels(float3 a, float3 b) => math.csum(math.abs(a - b)) / 3f;

        // Looking at the wood from so far off and so many degrees down.
        internal static void Look(ScatterJobTests.World w, double wood, double distance, double down, bool sunBehind)
        {
            double a = math.radians(down);
            w.Stand(wood, distance * math.sin(a), 0.0);
            double3 east = math.normalize(math.cross(w.Out, new double3(0, 0, 1)));
            double3 dir  = math.normalize(w.Out * w.Root.Radius + east * wood);
            double3 level = math.normalize(east - dir * math.dot(east, dir)) * (sunBehind ? -1.0 : 1.0);
            double3 eye   = (float3)w.Camera.transform.position;
            eye -= level * distance * math.cos(a);
            w.Camera.transform.SetPositionAndRotation((float3)eye, Quaternion.LookRotation((float3)(level * math.cos(a) - dir * math.sin(a)), (float3)(math.abs(math.cos(a)) < 0.1 ? level : dir)));
        }

        // How far along the forest is nearest this thick, by the cover for so far either side.
        static double Along(ScatterJobTests.World w, float cover)
        {
            double3 east = math.normalize(math.cross(w.Out, new double3(0, 0, 1)));
            double best = 0.0, off = double.PositiveInfinity;
            for (double along = 0.0; along < 3000.0; along += 25.0)
            {
                double mean = 0.0, spread = 0.0;
                for (int k = -4; k <= 4; k++)
                {
                    double c = w.Root.SiteAt(math.normalize(w.Out * w.Root.Radius + east * (along + 25.0 * k)) * w.Root.Radius).Cover.x;
                    mean += c / 9.0; spread += math.abs(c - cover) / 9.0;
                }
                if (math.abs(mean - cover) + 0.2 * spread < off) { off = math.abs(mean - cover) + 0.2 * spread; best = along; }
            }
            TestContext.WriteLine($"standing {best} m along, where the forest is near {cover} (by {off:F2}): {w.Root.SiteAt(math.normalize(w.Out * w.Root.Radius + east * best) * w.Root.Radius).Cover.x:F2}");
            Assert.Less(off, 0.2);
            return best;
        }

        // The far ground against the trees it stands for: one view drawn with its trees, and drawn again with
        // the far band brought in to the camera, which takes every tree away and colours the ground.
        [Test]
        public void TheFarGroundLooksLikeItsTrees()
        {
            using var w = new ScatterJobTests.World(null, _ => { });
            var p = w.Root.Scatter.Forest.Params;
            w.Camera.fieldOfView = 12f;
            float worst = 0f, sum = 0f; int n = 0;
            foreach (float cover in new[] { 1f, 0.4f })
            {
                if (cover < 1f)
                {
                    // Up to its treeline, where the forest thins.
                    var macro = w.Root.Settings.Macro;
                    macro.EquatorTemperature = macro.PoleTemperature = -2f;
                    w.Root.Rebuild(true);
                }
                double wood = cover == 1f ? w.Woodland() : Along(w, cover);
                foreach (bool behind in new[] { false, true })
                foreach (double down in new[] { 20.0, 35.0, 60.0, 89.0 })
                {
                    Look(w, wood, 0.6 * p.Range, down, behind);
                    w.Settle();
                    var     trees = Mean(ScatterJobTests.Picture(w, null));
                    Vector4 real  = Shader.GetGlobalVector(ParamsId);
                    Assert.Greater(real.x, 0f, "the forest's globals are not pushed");
                    Shader.SetGlobalVector(ParamsId, new Vector4(real.x, -2f, 1f, real.w));
                    var     far   = Mean(ScatterJobTests.Picture(w, null));
                    Shader.SetGlobalVector(ParamsId, real);
                    float   off   = Levels(trees, far);
                    TestContext.WriteLine($"{down} down, sun {(behind ? "behind" : "ahead")}: trees {trees:F1}, far ground {far:F1}, off by {off:F1}");
                    worst = math.max(worst, off); sum += off; n++;
                }
            }
            TestContext.WriteLine($"mean {sum / n:F1}, worst {worst:F1} levels");
            Assert.Less(sum / n, 5f); Assert.Less(worst, 10f);
        }

        // A change of level changes the forest's tone by little, or the ground would be ringed in it: one view of
        // full forest from where two levels meet, drawn with one of them and drawn again with the other.
        [Test]
        public void TheLevelsLookAlike()
        {
            using var w = new ScatterJobTests.World(null, _ => { });
            w.Camera.fieldOfView = 12f;
            var      forest = w.Root.Settings.Macro.Forest;
            var      ends   = (float[])forest.LodDistances.Clone();
            double   wood   = w.Woodland();
            double[] downs  = { 20.0, 40.0, 60.0, 89.0 };
            var      means  = new float3[ends.Length + 1, ends.Length, downs.Length];
            float worst = 0f, sum = 0f; int n = 0;
            for (int l = 0; l <= ends.Length; l++)
            {
                for (int k = 0; k < ends.Length; k++) forest.LodDistances[k] = k < l ? 0.001f * (k + 1) : 1e6f * (k + 1);
                w.Root.Rebuild(true);
                for (int s = math.max(l - 1, 0); s <= math.min(l, ends.Length - 1); s++)
                for (int d = 0; d < downs.Length; d++)
                {
                    Look(w, wood, 0.9 * ends[s], downs[d], false);
                    w.Settle();
                    means[l, s, d] = Mean(ScatterJobTests.Picture(w, null));
                    if (s == l) continue;
                    float3 finer = means[l - 1, s, d], coarser = means[l, s, d];
                    float  off   = Levels(finer, coarser);
                    TestContext.WriteLine($"{0.9 * ends[s]:F0} m, {downs[d]} down: level {l - 1} {finer:F1}, level {l} {coarser:F1}, off by {off:F1}");
                    worst = math.max(worst, off); sum += off; n++;
                }
            }
            TestContext.WriteLine($"mean {sum / n:F1}, worst {worst:F1} levels");
            Assert.AreEqual(ends.Length * downs.Length, n);
            Assert.Less(sum / n, 1f); Assert.Less(worst, 2f);

            // Without the widening the last change can be seen, in open forest from overhead, and not with it.
            var macro = w.Root.Settings.Macro;
            macro.EquatorTemperature = macro.PoleTemperature = -2f;
            var kept = forest.Canopy;
            var bare = UnityEngine.Object.Instantiate(kept);
            for (int l = 0; l < bare.Widen.Length; l++) bare.Widen[l] = 0f;
            try
            {
                var look = new float3[2, 2]; double open = -1.0;
                for (int plain = 0; plain < 2; plain++)
                for (int l = 0; l < 2; l++)
                {
                    forest.Canopy = plain == 1 ? bare : kept;
                    for (int k = 0; k < ends.Length; k++) forest.LodDistances[k] = k < ends.Length - 1 + l ? 0.001f * (k + 1) : 1e6f * (k + 1);
                    w.Root.Rebuild(true);
                    if (open < 0.0) open = Along(w, 0.6f);
                    Look(w, open, 0.6 * ends[ends.Length - 1], 89.0, false);
                    w.Settle();
                    look[plain, l] = Mean(ScatterJobTests.Picture(w, null));
                }
                float with = Levels(look[0, 0], look[0, 1]), without = Levels(look[1, 0], look[1, 1]);
                TestContext.WriteLine($"open forest from overhead, the last change: off by {with:F1}, without the widening {without:F1}");
                Assert.Less(with, 2f); Assert.Greater(without, 2.5f * with);
            }
            finally { forest.Canopy = kept; UnityEngine.Object.DestroyImmediate(bare); }
        }

        // One view lit by the shadow map all over, and by the rule all over, so that the light does not change
        // where one gives way to the other. The floor alone, under trees that only cast, is the rule itself: seen
        // from well off the sunbeams, since no tree is drawn there to hide the shade it casts, and the rule
        // counts on one. A sun whose shadows are not at full strength lets as much through the one as the other.
        [Test]
        public void TheShadeIsTheShadowMapsMean([Values] bool floorAlone, [Values(1f, 0.6f)] float strength)
        {
            Material casts = null;
            using var w = new ScatterJobTests.World(null, f =>
            {
                if (!floorAlone) return;
                f.Material = casts = new Material(f.Material);
                foreach (string pass in new[] { "UniversalForward", "DepthOnly", "DepthNormals" }) casts.SetShaderPassEnabled(pass, false);
            });
            double wood = w.Woodland();
            w.Camera.fieldOfView = 40f;
            RenderSettings.sun.shadows = LightShadows.Soft;
            RenderSettings.sun.shadowStrength = strength;
            // By name: the tests do not reference the pipeline. Set in memory alone, and put back.
            var   pipeline = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline;
            var   property = pipeline.GetType().GetProperty("shadowDistance");
            float kept     = (float)property.GetValue(pipeline);
            int   shadeId  = Shader.PropertyToID("_SonomaForestShade");
            float sum = 0f, signed = 0f, without = 0f; int n = 0;
            try
            {
                // The floor is the same from everywhere but not in every place: a view holds a hundred trees.
                foreach (double on in floorAlone ? new[] { 0.0, 100.0, 200.0, 300.0, 400.0, 500.0, 600.0, 700.0 } : new[] { 0.0 })
                foreach (bool behind in floorAlone ? new[] { false } : new[] { false, true })
                foreach (double down in floorAlone ? new[] { 35.0 } : new[] { 30.0, 60.0, 89.0 })
                {
                    Look(w, wood + on, 60.0, down, behind);
                    w.Settle(draw: false);
                    property.SetValue(pipeline, 110f);
                    float3 map  = Mean(ScatterJobTests.Picture(w, 200f));
                    property.SetValue(pipeline, 1f);
                    float3 rule = Mean(ScatterJobTests.Picture(w, 200f));
                    float  more = Light(rule) / Light(map) - 1f;
                    TestContext.WriteLine($"{down} down, sun {(behind ? "behind" : "ahead")}: shadow map {map:F1}, rule {rule:F1}, off by {Levels(map, rule):F1}, {100f * more:F1}% of the light");
                    sum += Levels(map, rule); signed += more; n++;
                    // The rule as it is without the sun's shadow strength.
                    Vector4 shade = Shader.GetGlobalVector(shadeId);
                    Assert.AreEqual(1f - strength, shade.w, 1e-6f);
                    Shader.SetGlobalVector(shadeId, new Vector4(shade.x, shade.y, shade.z, 0f));
                    without += Light(Mean(ScatterJobTests.Picture(w, null))) / Light(map) - 1f;
                    Shader.SetGlobalVector(shadeId, shade);
                }
            }
            finally { property.SetValue(pipeline, kept); if (casts != null) UnityEngine.Object.DestroyImmediate(casts); }
            TestContext.WriteLine($"mean {sum / n:F1} levels, {100f * signed / n:F1}% of the light; {100f * without / n:F1}% without the sun's shadow strength");
            if (strength < 1f) Assert.Less(without / n, floorAlone ? -0.1f : -0.03f, "the picture does not tell whether the rule takes it");
            if (floorAlone) Assert.Less(math.abs(signed / n), 0.05f); else { Assert.Less(sum / n, 4f); Assert.Less(math.abs(signed / n), 0.08f); }
        }

        // A world with no forest draws the same bits whatever a forest left behind, and a forest takes its globals
        // with it when it goes.
        [Test]
        public void WithoutAForestNothingChanges()
        {
            using (var w = new ScatterJobTests.World(null, _ => { }))
            {
                w.Root.RunFrame();
                Assert.Greater(Shader.GetGlobalVector(ParamsId).x, 0f);
            }
            Assert.AreEqual(0f, Shader.GetGlobalVector(ParamsId).x, "a forest that is gone still colours the ground");
            Vector4[] crown = Enumerable.Repeat(new Vector4(5f, 0f, 5f, 1f), 8).ToArray();
            using (var w = new ScatterJobTests.World())
            {
                w.Stand(500.0, 300.0, 1.0);
                w.Settle();
                Assert.AreEqual(Vector4.zero, Shader.GetGlobalVector(ParamsId));
                var bare = ScatterJobTests.Picture(w, null);
                Shader.SetGlobalVectorArray("_SonomaForestCrown", crown);
                Shader.SetGlobalVectorArray("_SonomaForestBiomes", crown);
                Shader.SetGlobalTexture("_SonomaForestCanopy", Texture2D.whiteTexture);
                CollectionAssert.AreEqual(bare, ScatterJobTests.Picture(w, null));
                // And they would have shown.
                Shader.SetGlobalVector(ParamsId, new Vector4(1f, -2f, 1f, 0.4f));
                CollectionAssert.AreNotEqual(bare, ScatterJobTests.Picture(w, null), "nothing here has forest cover, so nothing was tried");
                Shader.SetGlobalVector(ParamsId, Vector4.zero);
            }
        }

        static float Light(float3 levels) => Mathf.GammaToLinearSpace(levels.x / 255f) + Mathf.GammaToLinearSpace(levels.y / 255f) + Mathf.GammaToLinearSpace(levels.z / 255f);
    }
}
