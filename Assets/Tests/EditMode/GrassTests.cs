using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using Sonoma.Core.Content;
using Sonoma.Core.CoordinateSpace;
using Sonoma.Core.Generation;
using Sonoma.Core.Quadtree;
using Sonoma.Core.Surface;
using Sonoma.Systems.Configuration;

namespace Sonoma.Tests
{
    // The grass (Docs/M7_Content_Plan.md, M7g): where tufts stand, that the compute shader and the ground's shader have
    // it as the C# does, and that the ground is one colour with its grass and without. Editor-only: it runs the
    // jobs and draws on the GPU.
    public class GrassTests
    {
        const int R = ScatterJobTests.R;
        static readonly int ParamsId = Shader.PropertyToID("_SonomaGrassParams");

        static GrassSettings Shipped => AssetDatabase.LoadAssetAtPath<GrassSettings>("Assets/Settings/Grass.asset");
        static BiomeDefinition[] SceneBiomes => AssetDatabase.LoadAssetAtPath<MacroLayerSettings>("Assets/Settings/EarthMacro.asset").Biomes;

        [TearDown]
        public void TearDown() => ChunkJobRunner.DisposeIndices();

        // -- The assets ------------------------------------------------------

        // Every stress scene has the one grass and can carry it, no other scene has any, and what was made from the
        // tufts and copied from elsewhere is still so.
        [Test]
        public void TheStressScenesHaveTheirGrass()
        {
            var s = Shipped;
            GrassMesh.Check(s);
            foreach (string scene in new[] { "Earth", "SmallPlanet", "Ringworld", "NarrowRing", "Terrarium", "Sandbox" })
                Assert.AreSame(s, AssetDatabase.LoadAssetAtPath<MacroLayerSettings>($"Assets/Settings/{scene}Macro.asset").Grass, scene);
            Assert.AreEqual(GrassCover.Hash(new[] { GrassMesh.Corners(s.Grass[0]), GrassMesh.Corners(s.Undergrowth[0]) }, s.TuftsPerMetre, s.SizeVary), s.Cover.Baked,
                            "the tufts have changed: Tools > Sonoma > Make Grass");
            var ground = AssetDatabase.LoadAssetAtPath<Material>("Assets/Materials/TerrainBiomes.mat");
            Assert.AreEqual(ground.GetFloat("_SlopeThreshold"), s.SlopeThreshold); Assert.AreEqual(ground.GetFloat("_SlopeBlend"), s.SlopeBlend);

            var grown = s.ToBiomes(SceneBiomes);
            using var table = s.Cover.ToNative(Allocator.Temp);
            foreach (var m in MacroTests.StressMacros)
            {
                var hp  = MacroTests.SceneParams(m, MacroTests.RoughParams(m.Scene));
                var lod = LodMath.Create(m.Surface, AssetDatabase.LoadAssetAtPath<TerrainSettings>(m.Settings), hp);
                var p   = GrassParams.Create(s.ToConfig(), m.Surface, SurfaceMath.BuildRoots(m.Surface)[0], hp, m.MaxDepth, lod.SplitDistance, MacroParams.Create(m.Surface, hp, m.Config), grown);
                TestContext.WriteLine($"{m.Scene}: cells of 2^{p.CellDepth - m.MaxDepth} to the side of a finest chunk, " +
                                      $"{math.sqrt(GrassPlacement.CellArea(m.Surface, SurfaceMath.BuildRoots(m.Surface)[0], new NodeId(0, p.MinDepth, 1 << p.MinDepth - 1, 1 << p.MinDepth - 1), p)):F2} m");
                for (int b = 0; b < grown.Length; b++)
                    Assert.IsTrue(TerrainGrass.SoilExists(table, grown[b], SceneBiomes[b].Grass, GrassSettings.Linear(SceneBiomes[b].Color), s.Roots, p, out float3 soil),
                                  $"{m.Scene}, {SceneBiomes[b].name}: soil {soil}");
            }
        }

        // The grass pass under each of the pipeline's shadow keywords, and the compute shader, compile without an error or a
        // warning of our own; and it is drawn after the occlusion, which outlines every blade in black, and before the sea.
        [Test]
        public void TheShadersCompile()
        {
            var shader = AssetDatabase.LoadAssetAtPath<Shader>("Assets/Shaders/SonomaGrass.shader");
            Assert.IsFalse(ShaderUtil.ShaderHasError(shader), "the grass shader has an error");
            var sub = ShaderUtil.GetShaderData(shader).GetSerializedSubshader(0);
            Assert.AreEqual(1, sub.PassCount);
            foreach (string m in new[] { null, "_MAIN_LIGHT_SHADOWS", "_MAIN_LIGHT_SHADOWS_CASCADE" })
            foreach (var stage in new[] { UnityEditor.Rendering.ShaderType.Vertex, UnityEditor.Rendering.ShaderType.Fragment })
            {
                var info = sub.GetPass(0).CompileVariant(stage, m == null ? new string[0] : new[] { m }, UnityEditor.Rendering.ShaderCompilerPlatform.D3D, BuildTarget.StandaloneWindows64);
                foreach (var msg in info.Messages)
                    Assert.IsFalse(msg.severity == UnityEditor.Rendering.ShaderCompilerMessageSeverity.Error || msg.file != null && msg.file.Contains("Sonoma"), $"{stage} {m}: {msg.message} ({msg.file}:{msg.line})");
                Assert.IsTrue(info.Success, $"{stage} {m} did not compile");
            }
            var placer = AssetDatabase.LoadAssetAtPath<ComputeShader>("Assets/Shaders/SonomaGrassPlace.compute");
            foreach (var msg in ShaderUtil.GetComputeShaderMessages(placer)) Assert.Fail($"the placer: {msg.message} ({msg.file}:{msg.line})");
            int queue = AssetDatabase.LoadAssetAtPath<Material>("Assets/Materials/Grass.mat").renderQueue;
            Assert.Greater(queue, (int)UnityEngine.Rendering.RenderQueue.GeometryLast, "drawn before the occlusion");
            Assert.Less(queue, AssetDatabase.LoadAssetAtPath<Material>("Assets/Materials/Ocean.mat").renderQueue, "drawn after the sea");
        }

        // The three levels of a tuft hide the same ground, and so do the blades left with distance.
        [Test]
        public void TheLevelsHideTheSame()
        {
            var s = Shipped;
            foreach (var (name, kind, thin) in new[] { ("grass", s.Grass, s.ThinFrom.x), ("undergrowth", s.Undergrowth, s.ThinFrom.y) })
            foreach (int elevation in new[] { 5, 8, 15 })
            {
                float H(int level, float distance) => GrassCover.Hidden(GrassMesh.Corners(kind[level]), s.TuftsPerMetre, s.SizeVary, GrassPlacement.Share(distance, thin), 10, elevation);
                float near = H(0, 0f), middle = H(1, 0f), far = H(2, GrassMesh.SwapFrom * s.LodDistances.y), swap = H(1, s.LodDistances.y), end = H(2, s.FadeStart);
                TestContext.WriteLine($"{name}, sine {GrassCover.SineAt(elevation):F2}: {near:F3}, {middle:F3}, {far:F3} where the last starts; thinned to {s.LodDistances.y} m {swap:F3}, to {s.FadeStart} m {end:F3}");
                Assert.AreEqual(1f, middle / near, 0.1f, name);
                // Undergrowth's last level has eight leaves for sixteen, and hides less at first and more further off.
                Assert.AreEqual(1f, far / near, 0.12f, name);
                Assert.AreEqual(1f, swap / near, 0.15f, name);
                // Looking straight down from 60 m up, when what is left is a few wide blades.
                Assert.AreEqual(1f, end / near, elevation == 15 ? 0.25f : 0.15f, name);
            }
        }

        // The blades a level is drawn without are gone by the nearest any tuft is drawn at it; and the last level, which most
        // tufts are at, is drawn with few.
        [Test]
        public void NoBladeThatShowsIsLeftOut()
        {
            var s    = Shipped;
            var mesh = GrassMesh.Combine(s, out var args);
            try
            {
                var blade = new List<Vector2>(); mesh.GetUVs(0, blade);
                int[] all = mesh.triangles;
                for (int kind = 0; kind < 2; kind++)
                for (int level = 0; level < GrassMesh.Levels; level++)
                {
                    var a     = args[kind * GrassMesh.Levels + level];
                    var drawn = all.Skip((int)a.startIndex).Take((int)a.indexCountPerInstance).Select(i => (int)math.round(blade[i].y)).ToHashSet();
                    var has   = GrassMesh.Corners((kind == 0 ? s.Grass : s.Undergrowth)[level]).Select(c => (int)math.round(c.Blade)).ToHashSet();
                    float from = level == 0 ? 0f : GrassMesh.SwapFrom * s.LodDistances[level - 1];
                    TestContext.WriteLine($"kind {kind}, level {level}, from {from:F1} m: {drawn.Count} of {has.Count} blades, {a.indexCountPerInstance / 3} triangles");
                    foreach (int b in has.Except(drawn))
                        for (float d = from; d < s.Reach; d += 1f)
                            Assert.AreEqual(0f, GrassPlacement.Keep(GrassPlacement.Share(d, s.ThinFrom[kind]), b / (float)GrassPlacement.Blades), $"kind {kind}, level {level}, blade {b} shows at {d} m");
                    if (level == GrassMesh.Levels - 1) Assert.LessOrEqual(drawn.Count, 8, $"kind {kind}");
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(mesh); }
        }

        // -- Placing ---------------------------------------------------------

        // A stress scene's own ground with grass and undergrowth in every biome.
        sealed class Ground : IDisposable
        {
            public readonly MacroTests.SceneMacro Scene;
            public readonly HeightParams Params;
            public readonly MacroMaps    Maps;
            public readonly RootQuad[]   Roots;
            public readonly GrassParams  Grass;
            readonly ScatterLattice _lattice;

            public Ground(string scene)
            {
                Scene  = MacroTests.For(scene);
                Params = MacroTests.SceneParams(Scene, MacroTests.RoughParams(scene));
                var config = Scene.Config;
                config.Biomes = Array.ConvertAll(config.Biomes, b => { b.Cover.x = 0.3f; b.Cover.z = 0.6f; return b; });
                var mp   = MacroParams.Create(Scene.Surface, Params, config);
                Roots    = SurfaceMath.BuildRoots(Scene.Surface);
                Maps     = MacroMaps.Build(Scene.Surface, Roots, mp, ContinentParams.Create(Scene.Surface, mp, config), Params, default);
                _lattice = ScatterLattice.Create(Params, mp.Cover, Scene.MaxDepth, ScatterTests.Ground);
                double s0 = Params.S0;
                Grass    = GrassParams.Create(Shipped.ToConfig(), Scene.Surface, Roots[0], Params, Scene.MaxDepth, d => 4.0 * s0 / (1L << d), mp,
                                              Array.ConvertAll(config.Biomes, _ => new GrassBiome { UnderDensity = 0.5f, GrassSize = 1f, UnderSize = 1f }));
            }

            public ScatterJobTests.Chunk Copy(NodeId node) => ScatterJobTests.PlaceOn(Scene.Surface, Roots, Params, Maps, _lattice, new ScatterLayer[0], node, default, Grass);

            // Every tuft on a chunk, by its cell's own address.
            public Dictionary<int2, GrassTuft> Tufts(in ScatterJobTests.Chunk c, NodeId node)
            {
                var all = new Dictionary<int2, GrassTuft>();
                using var ground = new NativeArray<GrassGround>(c.Ground, Allocator.Temp);
                float  area = GrassPlacement.CellArea(Scene.Surface, Roots[node.Quad], node, Grass);
                int    side = 1 << (Grass.CellDepth - node.Depth);
                for (int y = 0; y < side; y++)
                for (int x = 0; x < side; x++)
                {
                    float3 up = (float3)SurfaceCoordinates.Up(Scene.Surface, c.Anchor + c.Ground[(y * (R - 1) / side) * R + x * (R - 1) / side].Position);
                    if (GrassPlacement.Tuft(ground, R, node, x, y, area, Maps.Params, Grass, up, out var t)) all.Add(new int2(node.X * side + x, node.Y * side + y), t);
                }
                return all;
            }

            // A node whose middle is this far over the sea and not steep; every fourth at a root quad's edge.
            public NodeId Find(ref Unity.Mathematics.Random rng, int depth, int k, float low, float high)
            {
                int span = 1 << depth;
                for (int tries = 0; tries < 400000; tries++)
                {
                    int x = k % 4 == 1 ? rng.NextInt(0, 2) * (span - 1) : rng.NextInt(0, span), y = rng.NextInt(0, span), quad = rng.NextInt(0, Roots.Length);
                    var node = new NodeId(quad, depth, x, y);
                    double u = 0.5 * (node.UMin + node.UMax), v = 0.5 * (node.VMin + node.VMax);
                    var s = SurfaceSite.At(new MacroMapReader(Maps.Texels, Maps.Drainage), Maps.Params, Params, quad, u, v, SurfaceMath.SurfacePoint(Scene.Surface, Roots[quad], u, v),
                                           Scene.MaxDepth, Params.MaxOctave(Scene.MaxDepth), false);
                    float above = s.Height - (float)Maps.Params.Cover.SeaLevel;
                    if (above > low && above < high && s.Slope < 0.3f) return node;
                }
                throw new InvalidOperationException("nowhere to look at");
            }

            public void Dispose() => Maps.Dispose();
        }

        // A chunk and its four children carry the same tufts, and a child fully morphed has each where its parent has
        // it. Not quite all: the two read the density off their own vertices, so one just inside its chance in the
        // child may be just outside it in the parent.
        [Test]
        public void TheSameTuftsStandWhicheverChunkCarriesThem([Values("EarthStress", "RingworldStress", "TerrariumStress")] string scene)
        {
            using var g = new Ground(scene);
            var rng = new Unity.Mathematics.Random(0x96A55u);
            int same = 0, other = 0; float furthest = 0f, barely = 0f, risen = 0f;
            for (int k = 0; k < 4; k++)
            {
                var node   = g.Find(ref rng, g.Grass.MinDepth, k, 20f, 1e6f);
                var parent = g.Copy(node);
                var above  = g.Tufts(parent, node);
                int found  = 0;
                for (int c = 0; c < 4; c++)
                {
                    var child = node.Child(c);
                    var chunk = g.Copy(child);
                    foreach (var (cell, t) in g.Tufts(chunk, child).Select(x => (x.Key, x.Value)))
                    {
                        if (!above.TryGetValue(cell, out var p)) { other++; barely = math.max(barely, t.Spare); continue; }
                        found++;
                        Assert.AreEqual(p.Turn, t.Turn); Assert.AreEqual(p.Own, t.Own); Assert.AreEqual(p.Size, t.Size);
                        float3 up = (float3)SurfaceCoordinates.Up(g.Scene.Surface, chunk.Anchor + t.Foot);
                        furthest  = math.max(furthest, (float)math.distance(chunk.Anchor + t.Foot + up * t.Rise, parent.Anchor + p.Foot));
                        risen     = math.max(risen, math.abs(t.Rise));
                        same++;
                    }
                }
                other += above.Count - found;
            }
            TestContext.WriteLine($"{scene}: {same} tufts the same, {other} of one alone, by at most {barely:F3}; {furthest * 1000f:F1} mm apart when morphed, {risen * 1000f:F0} before");
            Assert.Greater(same, 2000); Assert.Less(other, same / 20);
            Assert.Less(furthest, 0.01f); Assert.Greater(risen, 0.02f, "nothing morphs, so nothing was tried");
        }

        // Feet are on the chunk's triangles, and morphed on its parent's; none in the sea or by it; and a block that is
        // called bare has none, nor any that is not has one outside its sphere.
        [Test]
        public void TuftsStandOnTheDrawnMeshAndNoneInTheSea()
        {
            using var g = new Ground("EarthStress");
            var rng = new Unity.Mathematics.Random(0x5EA5u);
            int tufts = 0, near = 0, bare = 0, shore = 0; float off = 0f;
            for (int k = 0; k < 10; k++)
            {
                bool wet = k % 2 == 1;
                var node = g.Find(ref rng, g.Scene.MaxDepth - k % 3 % 2, wet ? 0 : k, wet ? -3f : 20f, wet ? 6f : 1e6f);
                var c    = g.Copy(node);
                var all  = g.Tufts(c, node);
                Assert.IsTrue(c.Copied.Grows || all.Count == 0, "a chunk that is called bare has a tuft");
                bare += c.GrassBlocks.Count(b => b.w == 0f);
                if (wet && c.Ground.Any(v => v.Elevation < g.Grass.ShoreClear)) shore++;
                var  mesh = ChunkJobRunner.Build(g.Scene.Surface, g.Roots, g.Params, node, g.Maps);
                int  side = 1 << (g.Grass.CellDepth - node.Depth), block = side / GrassParams.Blocks, n = 0;
                foreach (var (cell, t) in all.Select(x => (x.Key, x.Value)))
                {
                    Assert.Greater(t.Elevation, g.Grass.ShoreClear, "a tuft stands in the sea");
                    var at = cell - new int2(node.X, node.Y) * side;
                    float4 sphere = c.GrassBlocks[at.y / block * GrassParams.Blocks + at.x / block];
                    float3 up = (float3)SurfaceCoordinates.Up(g.Scene.Surface, c.Anchor + t.Foot);
                    Assert.Greater(sphere.w, 0f, "a block that is called bare has a tuft");
                    Assert.LessOrEqual(math.max(math.distance(sphere.xyz, t.Foot), math.distance(sphere.xyz, t.Foot + up * t.Rise)), sphere.w + 1e-3f);
                    tufts++; if (t.Elevation < g.Grass.ShoreFull) near++;
                    if (n++ % (all.Count / 15 + 1) != 0) continue;
                    off = math.max(off, math.max(ScatterJobTests.OffMesh(mesh, t.Foot, false), ScatterJobTests.OffMesh(mesh, t.Foot + up * t.Rise, true)));
                }
            }
            TestContext.WriteLine($"{tufts} tufts, {near} near the shore on {shore} chunks that reach it, {bare} bare blocks; {off * 1000f:F2} mm off the mesh at most");
            Assert.Greater(tufts, 2000); Assert.Greater(shore, 1); Assert.Greater(bare, 0); Assert.Greater(near, 0); Assert.Less(off, 0.01f);
        }

        // -- On the GPU ------------------------------------------------------

        // One biome all over, which is what the world's climate then is, with no forest drawn.
        static ScatterJobTests.World Meadow(string biome, Action<GrassSettings> change = null, bool grass = true)
        {
            var w = new ScatterJobTests.World(null, null, grass ? change ?? (_ => { }) : (Action<GrassSettings>)null);
            var m = w.Root.Settings.Macro;
            m.Biomes = new[] { AssetDatabase.LoadAssetAtPath<BiomeDefinition>($"Assets/Settings/Biomes/{biome}.asset") };
            m.EquatorTemperature = m.PoleTemperature = m.Biomes[0].Temperature;
            m.Scatter.Capacity = 4096;                  // the least it takes, and no rocks are drawn: they would count as grass
            m.Scatter.Layers   = Array.ConvertAll(m.Scatter.Layers, l => { var c = w.Own(UnityEngine.Object.Instantiate(l)); c.Density = 0f; c.Around = null; return c; });
            w.Root.Rebuild(true);
            return w;
        }

        // The compute shader stands the tufts the C# does, in the places it does, on every drawn chunk.
        [Test]
        public void TheShaderStandsTuftsWhereTheirCellsSay()
        {
            using var w = Meadow("TemperateForest");
            w.Stand(300.0, 3.0);
            w.Settle();
            var grass  = w.Root.Scatter.Grass;
            var macro  = MacroOf(w);
            var stood  = w.Root.Scatter.StandAllGrass(w.Camera).GroupBy(t => t.Slot).ToArray();
            int tufts = 0, under = 0, edge = 0; float off = 0f;
            Assert.Greater(stood.Length, 5);
            foreach (var slot in stood.Take(24))
            {
                var node = grass.NodeOf(slot.Key);
                using var ground = new NativeArray<GrassGround>(grass.GroundOf(slot.Key), Allocator.Temp);
                float area = GrassPlacement.CellArea(w.Root.Surface, w.Root.Roots[node.Quad], node, grass.Params);
                var   gpu  = slot.ToDictionary(t => new int2(t.X, t.Y));
                double3 anchor = SurfaceMath.SurfacePoint(w.Root.Surface, w.Root.Roots[node.Quad], 0.5 * (node.UMin + node.UMax), 0.5 * (node.VMin + node.VMax));
                int   side = 1 << (grass.Params.CellDepth - node.Depth);
                for (int y = 0; y < side; y++)
                for (int x = 0; x < side; x++)
                {
                    float3 up = (float3)SurfaceCoordinates.Up(w.Root.Surface, anchor + ground[(y * (R - 1) / side) * R + x * (R - 1) / side].Position);
                    bool here = GrassPlacement.Tuft(ground, R, node, x, y, area, macro, grass.Params, up, out var t);
                    if (here != gpu.TryGetValue(new int2(x, y), out var s)) { Assert.Less(math.abs(t.Spare), 1e-3f, $"{node}, cell {x}, {y}: {(here ? "missing" : "extra")}"); edge++; continue; }
                    if (!here) continue;
                    off = math.max(off, math.max(math.distance(t.Foot, s.Foot), math.max(math.abs(t.Rise - s.Rise), math.abs(t.Elevation - s.Elevation))));
                    Assert.AreEqual(t.Turn, s.Turn, 1e-4f); Assert.AreEqual(t.Own, s.Own, 1e-4f);
                    var   plants = Shipped.Biomes.First(b => b.Biome.name == "TemperateForest");
                    float size = t.Kind == 0 ? plants.GrassSize : plants.UndergrowthSize;
                    if (t.Kind != s.Kind) edge++; else Assert.AreEqual(t.Size * size, s.Size, 3e-3f);
                    tufts++; under += s.Kind;
                }
            }
            TestContext.WriteLine($"{tufts} tufts, {under} of them undergrowth, on {stood.Length} chunks; {off * 1000f:F3} mm apart at most, {edge} at the edge of their chance");
            Assert.Greater(tufts, 3000); Assert.Greater(under, 300); Assert.Less(tufts - under, tufts); Assert.Less(off, 1e-3f); Assert.Less(edge, tufts / 500);
        }

        static MacroParams MacroOf(ScatterJobTests.World w) =>
            ((MacroMaps)typeof(TerrainRoot).GetField("_macro", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(w.Root)).Params;

        // What the ground's shader makes of climates, covers and slopes against the C#, for the shipped biomes.
        [Test]
        public void TheShaderReadsTheMeadowAsTheJobsDo()
        {
            const int Probes = 128;
            using var w = new ScatterJobTests.World(null, null, _ => { });
            w.Root.RunFrame();
            var s = Shipped; var p = w.Root.Scatter.Grass.Params; var macro = MacroOf(w);
            var biomes = w.Root.Settings.Macro.Biomes; var grown = s.ToBiomes(biomes);
            using var table = s.Cover.ToNative(Allocator.Temp);
            var rng = new Unity.Mathematics.Random(0x6A5u);
            var a = new Vector4[Probes]; var b = new Vector4[Probes]; var c = new Vector4[Probes];
            for (int k = 0; k < Probes; k++)
            {
                a[k] = new Vector4(rng.NextFloat(-25f, 32f), rng.NextFloat(), rng.NextInt(3) == 0 ? 0f : rng.NextFloat(), rng.NextFloat());
                b[k] = new Vector4(p.ShoreFull + rng.NextFloat(-14f, 60f), k % 3 == 0 ? rng.NextFloat(0.8f, 1f) : rng.NextFloat(0.97f, 1f), k % 5 == 0 ? 1f : rng.NextFloat(0.03f, 1f), k / (Probes - 1f));
                c[k] = new Vector4(rng.NextFloat(), rng.NextFloat(), rng.NextFloat(), rng.NextFloat(0.05f, 1f));
            }
            var material = new Material(AssetDatabase.LoadAssetAtPath<Shader>("Assets/Tests/EditMode/SonomaGrassProbe.shader"));
            var target   = new RenderTexture(6 * Probes, 1, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
            var read     = new Texture2D(6 * Probes, 1, TextureFormat.RGBAFloat, false, true);
            try
            {
                Assert.IsFalse(ShaderUtil.ShaderHasError(material.shader), "the probe shader has an error");
                material.SetVectorArray("_ProbeA", a); material.SetVectorArray("_ProbeB", b); material.SetVectorArray("_ProbeC", c);
                using (var commands = new UnityEngine.Rendering.CommandBuffer())
                {
                    commands.SetRenderTarget(target);
                    commands.DrawProcedural(Matrix4x4.identity, material, 0, MeshTopology.Triangles, 3);
                    Graphics.ExecuteCommandBuffer(commands);
                }
                RenderTexture.active = target;
                read.ReadPixels(new Rect(0, 0, 6 * Probes, 1), 0, 0);
                RenderTexture.active = null;
                float density = 0f, look = 0f, colour = 0f, soil = 0f, fade = 0f; int none = 0, some = 0;
                for (int k = 0; k < Probes; k++)
                {
                    float4 Out(int o) => (Vector4)read.GetPixel(6 * k + o, 0);
                    var    weights = Biomes.Classify(a[k].x, a[k].y, macro);
                    float2 tufts = GrassPlacement.Density(weights, a[k].z, a[k].w, b[k].x, b[k].y, p);
                    density = math.max(density, math.cmax(math.abs(tufts - Out(0).xy)));
                    Assert.AreEqual(math.all(tufts == 0f), math.all(Out(0).xy == 0f), "bare in one and not in the other");
                    fade = math.max(fade, math.cmax(math.abs(new float4(GrassPlacement.Standing(a[k].w, b[k].w), GrassPlacement.Left(b[k].w),
                                                                        GrassPlacement.Keep(c[k].w, a[k].w), GrassPlacement.Kept(c[k].w)) - Out(5))));
                    if (math.csum(tufts) == 0f) { none++; continue; }
                    some++;
                    float2 much = 0f, area = 0f; float3 grass = 0f, under = 0f;
                    for (int i = 0; i < biomes.Length; i++)
                    {
                        float2 d = weights[i] * new float2(biomes[i].Grass, grown[i].UnderDensity), sq = d * new float2(grown[i].GrassSize, grown[i].UnderSize) * new float2(grown[i].GrassSize, grown[i].UnderSize);
                        much += d; area += sq; grass += sq.x * grown[i].Grass; under += sq.y * grown[i].Under;
                    }
                    var m = new GrassCover.Meadow { Density = tufts * area / much, Grass = grass / area.x, Under = under / area.y };
                    colour = math.max(colour, math.max(math.cmax(math.abs(m.Grass - Out(1).xyz)), math.cmax(math.abs(m.Under - Out(2).xyz))));
                    look   = math.max(look, math.cmax(math.abs(GrassCover.Seen(table, m, b[k].z, s.Roots) - Out(3))));
                    soil   = math.max(soil, math.cmax(math.abs(math.max(GrassCover.Soil(table, m, new float3(c[k].x, c[k].y, c[k].z), s.Roots), 0f) - Out(4).xyz)));
                }
                TestContext.WriteLine($"worst: density {density:F6}, colour {colour:F6}, seen {look:F5}, soil {soil:F5}, fade {fade:F6}; {some} with plants, {none} bare");
                Assert.Less(density, 1e-3f); Assert.Less(colour, 1e-3f); Assert.Less(look, 5e-3f); Assert.Less(soil, 0.01f); Assert.Less(fade, 1e-3f);
                Assert.Greater(some, 30); Assert.Greater(none, 5);
            }
            finally { foreach (var o in new UnityEngine.Object[] { material, target, read }) UnityEngine.Object.DestroyImmediate(o); }
        }

        // The mean spare height and place of tufts kept over the end of the reach.
        [Test]
        public void TheFadeKeepsItsMean()
        {
            for (int k = 0; k <= 20; k++)
            {
                float t = k / 20f, share = math.max(t, 0.03f);
                double standing = 0.0, kept = 0.0;
                for (int i = 0; i < 4000; i++) { float own = (i + 0.5f) / 4000f; standing += GrassPlacement.Standing(own, t) / 4000.0; kept += GrassPlacement.Keep(share, own) / 4000.0; }
                Assert.AreEqual(GrassPlacement.Left(t), standing, 1e-3); Assert.AreEqual(GrassPlacement.Kept(share), kept, 1e-3);
            }
            Assert.AreEqual(1f, GrassPlacement.Left(0f)); Assert.AreEqual(0f, GrassPlacement.Left(1f)); Assert.AreEqual(1f, GrassPlacement.Kept(1f), 1e-6f);
        }

        // -- In a terrain ----------------------------------------------------

        // A chunk drawn before its ground is copied has its parent stand its grass, or the ground blinks at every swap.
        [Test]
        public void ASplitNeverBaresTheGround()
        {
            using var w = Meadow("Grassland");
            var scatter = w.Root.Scatter; var grass = scatter.Grass;
            w.Stand(300.0, 220.0, 0.6);
            w.Settle();
            Assert.AreEqual(0, grass.HeldCount);
            scatter.PauseLanding = true;
            w.Stand(300.0, 20.0, 0.6);
            var stats = new TerrainStats();
            for (int i = 0, quiet = 0; i < 20000 && quiet < 10; i++)
            {
                w.Root.RunFrame();
                w.Root.GetStats(ref stats);
                quiet = stats.Resident == stats.Wanted && stats.InFlight == 0 && stats.Queued == 0 ? quiet + 1 : 0;
            }
            int Tufts() { w.Root.DrawContent(); return grass.Drawn().Sum(); }
            int split = Tufts(), held = grass.HeldCount;
            grass.HoldsParents = false;
            int bare = Tufts();
            grass.HoldsParents = true;
            scatter.PauseLanding = false;
            scatter.CompletePlacing();
            int landed = Tufts();
            TestContext.WriteLine($"{held} parents held; {split} tufts while waiting, {bare} without them, {landed} once landed");
            Assert.Greater(held, 2); Assert.AreEqual(0, grass.HeldCount); Assert.Less(bare, 0.8f * landed, "nothing was tried");
            Assert.AreEqual(1f, (float)split / landed, 0.05f);

            w.Camera.transform.position = (float3)(w.Out * 60000.0 - WorldOriginSystem.WorldOrigin);
            w.Settle();
            Assert.AreEqual(0, grass.Resident); Assert.AreEqual(0, grass.Drawn().Sum());
        }

        // No room is one warning and bare chunks; settings that cannot be used an error naming them, with the rocks as
        // they were.
        [Test]
        public void WhatCannotGrowSaysSo()
        {
            ScatterJobTests.LogAssertMatch(LogType.Warning, "No room for the ground of more chunks");
            using (var w = Meadow("Grassland", g => g.Capacity = 16))
            {
                w.Stand(300.0);
                w.Settle();
                Assert.Greater(w.Root.Scatter.Grass.RefusedChunks, 0); Assert.AreEqual(16, w.Root.Scatter.Grass.Peak);
            }
            foreach (var (change, why) in new (Action<GrassSettings>, string)[]
            {
                (g => g.Placer = null, "no compute shader"), (g => g.Cover = null, "no cover table"), (g => g.Reach = 50f, "the fade must start"), (g => g.TuftsPerMetre = 40f, "tufts to a cell"),
                (g => g.Biomes = g.Biomes.Skip(1).ToArray(), "does not say what grows"), (g => g.Grass = new Mesh[1], "levels of grass"),
                (g => g.Biomes = g.Biomes.Select(b => new GrassSettings.Plants { Biome = b.Biome, Grass = Color.white, Undergrowth = Color.white }).ToArray(), "no soil under the plants"),
            })
            {
                ScatterJobTests.LogAssertMatch(LogType.Error, "No grass.*" + why);
                using var w = new ScatterJobTests.World(null, null, change);
                Assert.IsNull(w.Root.Scatter.Grass, why); Assert.IsNotNull(w.Root.Scatter, why);
                w.Root.RunFrame();
                Assert.AreEqual(0f, Shader.GetGlobalVector(ParamsId).x);
            }
        }

        // -- Pictures --------------------------------------------------------

        static float3 Mean(Color32[] picture)
        {
            float3 sum = 0f;
            foreach (var c in picture) sum += new float3(Mathf.GammaToLinearSpace(c.r / 255f), Mathf.GammaToLinearSpace(c.g / 255f), Mathf.GammaToLinearSpace(c.b / 255f));
            sum /= picture.Length;
            return 255f * new float3(Mathf.LinearToGammaSpace(sum.x), Mathf.LinearToGammaSpace(sum.y), Mathf.LinearToGammaSpace(sum.z));
        }

        static float Levels(float3 a, float3 b) => math.csum(math.abs(a - b)) / 3f;

        // What the user asked for: grass is not the colour of the ground it grows from, and the two together are the colour
        // of the ground further off. One view with its grass, and again as the ground is drawn past the last tuft, from
        // low down to straight down, with the stress scenes' occlusion. Grass over ground left in its biome's colour
        // is what that would be without the soil.
        [Test]
        public void TheFarGroundLooksLikeItsGrass()
        {
            float worst = 0f, sum = 0f, left = 0f, tufts = 0f; int n = 0;
            foreach (string biome in new[] { "Grassland", "Savanna", "TemperateForest", "Rainforest", "Boreal", "Tundra" })
            {
                using var w = Meadow(biome);
                w.Camera.fieldOfView = 5f;
                w.Camera.GetUniversalAdditionalCameraData().SetRenderer(2);
                foreach (bool behind in new[] { false, true })
                foreach (double down in new[] { 5.0, 20.0, 45.0, 90.0 })
                {
                    ForestLightTests.Look(w, 400.0, 25.0, down, behind);
                    w.Settle();
                    var     grass = Mean(ScatterJobTests.Picture(w, null));
                    Vector4 real  = Shader.GetGlobalVector(ParamsId);
                    Assert.Greater(real.x, 0f, "the grass's globals are not pushed"); Assert.Greater(w.Root.Scatter.Grass.Drawn().Sum(), 20);
                    // The band brought in to the camera, which colours the ground, with every tuft taken away.
                    w.Root.Scatter.Grass.Mow();
                    Shader.SetGlobalVector(ParamsId, new Vector4(1f, -2f, 1f, real.w));
                    var far  = Mean(ScatterJobTests.Picture(w, null));
                    Shader.SetGlobalVector(ParamsId, new Vector4(1f, 1e6f, 1f, real.w));
                    var soil = Mean(ScatterJobTests.Picture(w, null));
                    w.Root.RunFrame(); w.Root.DrawContent();
                    Shader.SetGlobalVector(ParamsId, new Vector4(0f, real.y, real.z, real.w));
                    var over = Mean(ScatterJobTests.Picture(w, null));
                    Shader.SetGlobalVector(ParamsId, real);
                    float off = Levels(grass, far), without = Levels(over, far);
                    TestContext.WriteLine($"{biome}, {down} down, sun {(behind ? "behind" : "ahead")}: grass {grass:F1}, far ground {far:F1}, off by {off:F1}; soil {soil:F1}; over the biome's colour off by {without:F1}");
                    worst = math.max(worst, off); sum += off; left += without; tufts += Levels(grass, soil); n++;
                }
            }
            TestContext.WriteLine($"mean {sum / n:F2}, worst {worst:F1} levels; without the soil {left / n:F2}; the grass itself makes {tufts / n:F1}");
            Assert.Less(sum / n, 3f); Assert.Less(worst, 8f); Assert.Greater(tufts / n, 3f, "the grass is hardly there");
        }

        // Ground where nothing grows, and all ground from past where textures end, is what it is without grass, to the bit,
        // whatever another world left in the globals; and the grass takes its own with it when it goes.
        [Test]
        public void BareAndDistantGroundIsUntouched()
        {
            Color32[] Look(string biome, bool grass, double up)
            {
                using var w = Meadow(biome, null, grass);
                w.Camera.farClipPlane = 40000f;
                w.Stand(400.0, up, up > 100.0 ? 3.0 : 0.3);
                w.Settle();
                Assert.AreEqual(grass ? 1f : 0f, Shader.GetGlobalVector(ParamsId).x);
                return ScatterJobTests.Picture(w, null);
            }
            CollectionAssert.AreEqual(Look("Ice", false, 2.0), Look("Ice", true, 2.0), "ice has changed");
            CollectionAssert.AreEqual(Look("Grassland", false, 6000.0), Look("Grassland", true, 6000.0), "the ground from 6 km has changed");
            CollectionAssert.AreNotEqual(Look("Grassland", false, 2.0), Look("Grassland", true, 2.0), "no grass was drawn");
            Assert.AreEqual(0f, Shader.GetGlobalVector(ParamsId).x, "grass that is gone still colours the ground");
        }
    }
}
