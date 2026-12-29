using System;
using System.Diagnostics;
using NUnit.Framework;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Sonoma.Core.Generation;
using Sonoma.Core.Surface;

namespace Sonoma.Tests
{
    // The cover and the climate through the real Burst jobs, over Earth's eroded maps
    // (Docs/M7_Content_Plan.md, M7b). Editor-only; CoverTests holds the managed route.
    public class CoverJobTests
    {
        const int R = 33;

        [TearDown]
        public void TearDown() => ChunkJobRunner.DisposeIndices();

        static MacroTests.SceneMacro Earth => Array.Find(MacroTests.StressMacros, m => m.Scene == "EarthStress");

        static MacroMaps Maps(MacroTests.SceneMacro m, MacroConfig c, out HeightParams hp)
        {
            hp = MacroTests.SceneParams(m, MacroTests.RoughParams(m.Scene));
            var p = MacroParams.Create(m.Surface, hp, c);
            return MacroMaps.Build(m.Surface, SurfaceMath.BuildRoots(m.Surface), p, ContinentParams.Create(m.Surface, p, c),
                                   hp, ErosionParams.Create(m.Surface, hp, p, c));
        }

        // Every vertex carries the managed SurfaceSite's climate and cover at its own point, and its
        // morph target's the parent's, to one step of the packing: Burst's trigonometry puts a point,
        // and so its height, a last bit from the managed one (Docs/Continents_Plan.md).
        [Test]
        public void TheJobsCarryTheManagedSite()
        {
            var m = Earth;
            using var maps = Maps(m, m.ErodedConfig, out HeightParams hp);
            var roots  = SurfaceMath.BuildRoots(m.Surface);
            var texels = new MacroTests.ArrayTexels(maps.Texels.ToArray(), maps.Drainage.ToArray());
            var mp     = maps.Params;
            var rng    = new Unity.Mathematics.Random(0xC0B5u);
            int wooded = 0, worst = 0;

            for (int k = 0; k < 40; k++)
            {
                int depth = 1 + k % m.MaxDepth, span = 1 << depth;
                var node  = new NodeId(rng.NextInt(0, 6), depth, rng.NextInt(0, span), rng.NextInt(0, span));
                var built = ChunkJobRunner.Build(m.Surface, roots, hp, node, maps);
                for (int s = 0; s < 60; s++)
                {
                    int  i = rng.NextInt(0, R), j = rng.NextInt(0, R);
                    var  v = built.Verts[j * R + i];
                    var  own    = Site(texels, m.Surface, mp, hp, roots, node, i, j, depth);
                    var  parent = Site(texels, m.Surface, mp, hp, roots, node, i & ~1, j & ~1, depth - 1);
                    worst = math.max(worst, math.max(Off(SurfaceSite.PackClimate(own, mp), v.Climate), Off(SurfaceSite.PackClimate(parent, mp), v.MorphClimate)));
                    uint cover = own.PackedCover | (uint)parent.PackedCover << 16;
                    for (int b = 0; b < 32; b += 8)
                        worst = math.max(worst, math.abs((int)(cover >> b & 0xFF) - (int)(v.Cover >> b & 0xFF)));
                    if ((v.Cover & 0xFF) > 25) wooded++;
                }
            }
            Assert.LessOrEqual(worst, 1, "a chunk carries another climate or cover than the managed site");
            Assert.Greater(wooded, 50, "hardly any forest among the chunks");
        }

        // How many of its 1/65535 steps apart the two packed climates are. Each value's high byte is the
        // lower of its two (Biomes.PackClimate).
        static int Off(uint a, uint b)
        {
            int Value(uint c, int at) => (int)((c >> at & 0xFF) << 8 | (c >> at + 8 & 0xFF));
            return math.max(math.abs(Value(a, 0) - Value(b, 0)), math.abs(Value(a, 16) - Value(b, 16)));
        }

        static SurfaceSite Site(MacroTests.ArrayTexels t, in SurfaceDef s, in MacroParams mp, in HeightParams hp, RootQuad[] roots, NodeId n, int i, int j, int depth)
        {
            ChunkGrid.VertexUV(n, i, j, R, out double u, out double v);
            return SurfaceSite.At(t, mp, hp, n.Quad, u, v, SurfaceMath.SurfacePoint(s, roots[n.Quad], u, v),
                                  depth, hp.MaxOctave(depth), true);
        }

        // What M7b adds to a chunk's sampling, by the same nodes with four biomes and no cover, as
        // M5b had them, with the eight, and with the cover: the milestone allows a tenth. The jobs run
        // whole on one worker, turn about, and each node's best of the rounds counts.
        [Test, Explicit("A measurement, about a minute: run by name with SONOMA_MEASURE=1.")]
        public void WhatTheCoverCosts()
        {
            ContinentTests.MeasuringToolsOnly();
            var m    = Earth;
            var with = m.ErodedConfig;
            var none = with; none.Cover = null;
            var four = none;
            four.Biomes = new[] { with.Biomes[4], with.Biomes[6], with.Biomes[1], with.Biomes[7] };
            var names = new[] { "four biomes, no cover", "eight biomes, no cover", "eight biomes with cover" };
            var maps  = new MacroMaps[3];
            HeightParams hp = default;
            try
            {
                for (int c = 0; c < 3; c++) maps[c] = Maps(m, c == 0 ? four : c == 1 ? none : with, out hp);
                hp = hp.WithShore(0.0, 2, 20000.0);
                var roots = SurfaceMath.BuildRoots(m.Surface);
                const int Nodes = 60, Rounds = 12;
                var best = new double[3, Nodes];
                for (int c = 0; c < 3; c++) for (int n = 0; n < Nodes; n++) best[c, n] = double.PositiveInfinity;
                for (int round = 0; round < Rounds; round++)
                {
                    var rng = new Unity.Mathematics.Random(0x7157u);
                    for (int n = 0; n < Nodes; n++)
                    {
                        int depth = m.MaxDepth - n % 6, span = 1 << depth;   // the depths a camera at the ground builds
                        var node  = new NodeId(rng.NextInt(0, 6), depth, rng.NextInt(0, span), rng.NextInt(0, span));
                        for (int t = 0; t < 3; t++)
                        {
                            int c = (t + round) % 3;
                            best[c, n] = math.min(best[c, n], Sample(m.Surface, roots, hp, node, maps[c]));
                        }
                    }
                }
                var mean = new double[3];
                for (int c = 0; c < 3; c++) for (int n = 0; n < Nodes; n++) mean[c] += best[c, n] / Nodes;
                for (int c = 0; c < 3; c++)
                    TestContext.WriteLine($"{names[c]}: {mean[c]:F3} ms a chunk's sampling, {100.0 * (mean[c] / mean[0] - 1.0):+0.0;-0.0} %");
            }
            finally { foreach (var x in maps) x?.Dispose(); }
        }

        static double Sample(in SurfaceDef s, RootQuad[] roots, in HeightParams hp, NodeId node, MacroMaps maps)
        {
            int fine = ChunkMeshLayout.SampleCount(R), coarse = ChunkMeshLayout.CoarseCount(R);
            using var p  = new NativeArray<double3>(fine, Allocator.TempJob); using var cp = new NativeArray<double3>(coarse, Allocator.TempJob);
            using var n  = new NativeArray<float3>(fine, Allocator.TempJob);  using var cn = new NativeArray<float3>(coarse, Allocator.TempJob);
            using var h  = new NativeArray<float>(fine, Allocator.TempJob);   using var ch = new NativeArray<float>(coarse, Allocator.TempJob);
            using var k  = new NativeArray<uint>(fine, Allocator.TempJob);    using var ck = new NativeArray<uint>(coarse, Allocator.TempJob);
            using var o  = new NativeArray<ushort>(fine, Allocator.TempJob);  using var co = new NativeArray<ushort>(coarse, Allocator.TempJob);
            var a = new HeightSampleJob
            {
                Surface = s, Root = roots[node.Quad], Node = node, Params = hp, MaxOctave = hp.MaxOctave(node.Depth), Resolution = R,
                Macro = maps.Params, MacroTexels = maps.Texels, MacroDrainage = maps.Drainage,
                BasePoints = p, BaseNormals = n, Heights = h, Climates = k, Covers = o,
            };
            var b = new CoarseHeightSampleJob
            {
                Surface = s, Root = roots[node.Quad], Node = node, Params = hp, MaxOctave = hp.MaxOctave(node.Depth - 1), Resolution = R,
                Macro = maps.Params, MacroTexels = maps.Texels, MacroDrainage = maps.Drainage,
                BasePoints = cp, BaseNormals = cn, Heights = ch, Climates = ck, Covers = co,
            };
            var clock = Stopwatch.StartNew();
            a.Run(fine);
            b.Run(coarse);
            return clock.Elapsed.TotalMilliseconds;
        }
    }
}
