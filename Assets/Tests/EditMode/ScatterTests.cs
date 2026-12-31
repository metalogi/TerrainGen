using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Unity.Mathematics;
using Sonoma.Core.Content;
using Sonoma.Core.Generation;
using Sonoma.Core.Surface;

namespace Sonoma.Tests
{
    // The scatter's pure half (Docs/M7_Content_Plan.md, M7d): where a thing stands is its cell's
    // business and no chunk's, and the buffer's ranges. ScatterJobTests runs the jobs.
    public class ScatterTests
    {
        internal static ScatterLayerConfig Config(double cell = 40.0, double draw = 3000.0) => new ScatterLayerConfig
        {
            Field = CoverField.Rock, CellSize = cell, Density = (float)(0.55 / (cell * cell)), SizeMin = 1f, SizeMax = 4f, SizeBias = 2f,
            SlopeStart = 50f, SlopeEnd = 60f, PatchStrength = 0.8f, ValleyDensity = 1f, SizeByPlace = 1f, GroupDensity = 2f, GroupReach = 3f,
            Align = 0.5f, Sink = 0.2f, DrawDistance = draw, Seed = 5u,
        };

        internal static readonly ScatterGroundConfig Ground = new ScatterGroundConfig
        {
            PatchWavelength = 200.0, PatchOctaves = 4, PatchShare = 0.35f, PatchEdge = 0.6f, ValleyWavelength = 3000.0, ValleyDepth = 60.0,
        };

        const double S0 = 10000.0;
        static double Split(int depth) => 4.0 * S0 / (1L << depth);
        static ScatterLayer Layer(ScatterLayerConfig c) => ScatterLayer.Create(c, S0, 12, Split, 42u, 4);

        [Test]
        public void ALayerFindsItsDepths()
        {
            var l = Layer(Config(40.0, 3000.0));
            Assert.AreEqual(8, l.CellDepth, "the first depth with a node of at most 40 m");
            // Depth 3 is drawn only beyond 5,000 m, so nobody sees a depth-3 chunk from 3,000. Depth 4 is
            // drawn beyond 2,500, which is most of the way: the layer stops there and depth 4 carries none.
            Assert.AreEqual(5, l.MinDepth);
            Assert.AreEqual(2500f, l.DrawDistance);
            l = Layer(Config(40.0, 4000.0));
            Assert.AreEqual(4, l.MinDepth);
            Assert.AreEqual(4000f, l.DrawDistance);
            Assert.AreEqual(0,   l.Candidates(3));
            Assert.AreEqual(256, l.Candidates(4));
            Assert.AreEqual(1,   l.Candidates(8));
            Assert.AreEqual(1,   l.Candidates(12));

            void Refused(Func<ScatterLayerConfig, ScatterLayerConfig> change, string why) =>
                Assert.Throws<ArgumentOutOfRangeException>(() => Layer(change(Config())), why);
            Refused(c => { c.CellSize = 0.0; return c; },        "no cell");
            Refused(c => { c.CellSize = double.NaN; return c; }, "a cell of NaN");
            Refused(c => { c.SizeMax = 0.5f; return c; },        "sizes out of order");
            Refused(c => { c.SlopeEnd = c.SlopeStart; return c; }, "an empty slope range");
            Refused(c => { c.Density *= 2f; return c; },         "more than one to a cell");
            Refused(c => { c.PatchStrength = 1.1f; return c; },  "patches barer than bare");
            Refused(c => { c.GroupDensity = -1f; return c; },    "fewer than none in a group");
            Refused(c => { c.GroupReach = 40f; return c; },      "a group without an end");
            Refused(c => { c.ValleyDensity = float.NaN; return c; }, "valleys of NaN");
            Refused(c => { c.Align = 1.5f; return c; },          "align past 1");
            Refused(c => { c.DrawDistance = 0.0; return c; },    "never drawn");
            Assert.Throws<ArgumentOutOfRangeException>(() => ScatterLayer.Create(Config(), S0, 12, Split, 42u, 0), "no meshes");
        }

        // A candidate stands inside its own cell, and of the chunks deeper than the cell exactly one has
        // it, down to the deepest a world has.
        [Test]
        public void OneChunkAtEachDepthHasACandidate()
        {
            var rng   = new Unity.Mathematics.Random(0xA11u);
            var layer = Layer(Config());
            for (int k = 0; k < 400; k++)
            {
                int depth = rng.NextInt(0, 23);
                var cell  = new NodeId(rng.NextInt(0, 6), depth, rng.NextInt(0, 1 << depth), rng.NextInt(0, 1 << depth));
                var c     = ScatterPlacement.Candidate(cell, layer);
                Assert.That(c.SizeDraw, Is.InRange(0f, 1f)); Assert.That(c.Company, Is.InRange(0f, 1f));
                Assert.That(c.Variant, Is.InRange(0, layer.Variants - 1));
                var holds = new List<NodeId> { cell };
                for (int down = 0; down < 4; down++)
                {
                    holds = holds.SelectMany(n => Enumerable.Range(0, 4).Select(i => n.Child(i)))
                                 .Where(n => c.U >= n.UMin && c.U < n.UMax && c.V >= n.VMin && c.V < n.VMax).ToList();
                    Assert.AreEqual(1, holds.Count, $"{cell}, {down + 1} deeper");
                }
            }
        }

        // Neighbouring cells have nothing to do with each other: draws are even over a block of cells and
        // along each of its rows and columns, where a linear hash draws lines.
        [Test]
        public void TheHashDrawsNoLines()
        {
            var layer = Layer(Config());
            const int N = 128;
            var rows = new double[N]; var columns = new double[N];
            double total = 0.0, neighbours = 0.0;
            var all = new double[N, N];
            for (int y = 0; y < N; y++)
            for (int x = 0; x < N; x++)
            {
                double t = ScatterPlacement.Candidate(new NodeId(2, 20, 500000 + x, 700000 + y), layer).Threshold;
                Assert.That(t, Is.InRange(0.0, 1.0));
                all[x, y] = t; rows[y] += t / N; columns[x] += t / N; total += t / (N * N);
                if (x > 0) neighbours += (t - 0.5) * (all[x - 1, y] - 0.5) * 12.0 / (N * N);
            }
            Assert.AreEqual(0.5, total, 0.01);
            Assert.AreEqual(0.0, neighbours, 0.04, "a cell follows its neighbour");
            // A mean of 128 even draws has a deviation of 0.0255.
            foreach (double m in rows.Concat(columns)) Assert.AreEqual(0.5, m, 0.12, "a line across the world");
        }

        static HeightParams Params => HeightParams.Create(SurfaceDef.PlaneGrid(S0, 1, 1), 33, S0, 12, 100f, 0.5f, 2f, 42u);
        static ScatterLattice Lattice(ScatterGroundConfig g) => ScatterLattice.Create(Params, new CoverParams { SlopeOctaves = 5 }, 12, g);

        [Test]
        public void ChanceFollowsTheGround()
        {
            var c = Config(); c.SlopeStart = 0.5f; c.SlopeEnd = 1f; c.PatchStrength = 0f;
            var plain   = Layer(c);
            var lattice = Lattice(Ground);
            var site    = new ScatterSite { Cover = new float3(0.9f, 0.5f, 0.7f), Slope = 0.2f };
            double3 at  = new double3(1e6, 2e6, 3e6);
            double Chance() => ScatterPlacement.Chance(plain, lattice, site, at, 0f);
            Assert.AreEqual(0.5 * plain.Chance, Chance(), 1e-12);
            Assert.AreEqual(plain.Chance, c.Density * math.pow(S0 / 256.0, 2.0), 1e-9, "the density is not to a square metre");
            site.Valley = 1f;
            Assert.AreEqual(plain.Chance, Chance(), 1e-12, "twice as many in a valley");
            site.Valley = -1f;
            Assert.AreEqual(0.25 * plain.Chance, Chance(), 1e-12, "and half as many on a top");
            site.Valley = 0f; site.Slope = 0.75f;
            Assert.AreEqual(0.25 * plain.Chance, Chance(), 1e-12, "half way up the slopes it lies on");
            site.Slope = 1f;
            Assert.AreEqual(0.0, Chance(), "on a cliff");
            Assert.AreEqual(0.0, ScatterPlacement.Chance(plain, lattice, site, at, 1f), "company on a cliff");
            site.Slope = 0f; site.Cover.y = 0f;
            Assert.AreEqual(0.0, Chance(), "where the cover is none");
            Assert.AreEqual(0.0, ScatterPlacement.Chance(plain, lattice, site, at, 1f), "company where the cover is none");
        }

        // Whether a candidate stands is the chance against its draw to the bit, though most are settled without
        // the patch noise. A third of the draws are at the chance itself, and a sixth one bit under it, where a
        // rounding would show.
        [Test]
        public void WhatStandsIsTheChancesAnswer()
        {
            var rng = new Unity.Mathematics.Random(0x57Au);
            var lattice = Lattice(Ground);
            int stood = 0;
            const int N = 60000;
            for (int k = 0; k < N; k++)
            {
                var c = Config(); c.PatchStrength = k % 7 == 0 ? 0f : rng.NextFloat();
                var layer   = ScatterLayer.Create(c, S0, 12, Split, 42u, 4, 0);
                var site    = new ScatterSite { Cover = rng.NextFloat3() * (k % 5 == 0 ? 0.05f : 1f), Slope = rng.NextFloat(0f, 0.8f), Valley = rng.NextFloat(-1f, 1f) };
                float near  = k % 11 == 0 ? ScatterPlacement.Buried : k % 2 == 0 ? 0f : rng.NextFloat();
                double3 at  = rng.NextDouble3(-1e6, 1e6);
                double chance = ScatterPlacement.Chance(layer, lattice, site, at, near);
                double draw   = rng.NextDouble() * ScatterPlacement.MostChance(layer, math.min(near, 1f));
                if (k % 3 == 1) draw = chance;
                if (k % 6 == 2 && chance > 0.0) draw = math.asdouble(math.aslong(chance) - 1);
                bool stands = ScatterPlacement.Stands(layer, lattice, site, at, near, draw);
                Assert.AreEqual(draw < chance, stands, $"draw {draw:R}, chance {chance:R}");
                if (stands) stood++;
            }
            TestContext.WriteLine($"{stood} of {N} stand");
            Assert.That(stood, Is.InRange(N / 10, N * 9 / 10));
        }

        // Patches take the share of the ground they are given, whatever it is, and are the same ones for
        // every layer. Between them the ground is as bare as the layer says.
        [Test]
        public void PatchesTakeTheirShareOfTheGround()
        {
            var rng   = new Unity.Mathematics.Random(0xC1u);
            var layer = Layer(Config());
            var level = new ScatterSite { Cover = 1f };
            double spread = 0.0;
            foreach (float share in new[] { 0.15f, 0.35f, 0.6f })
            {
                var g = Ground; g.PatchShare = share;
                var lattice = Lattice(g);
                double sum = 0.0, least = 9.0, most = 0.0;
                const int N = 20000;
                for (int k = 0; k < N; k++)
                {
                    double3 at = rng.NextDouble3(-1e6, 1e6);
                    double patch = ScatterPlacement.Patch(lattice, at), chance = ScatterPlacement.Chance(layer, lattice, level, at, 0f) / layer.Chance;
                    Assert.AreEqual(math.lerp(0.2, 1.0, patch), chance, 1e-6);
                    sum += patch / N; least = math.min(least, chance); most = math.max(most, chance);
                    spread += math.pow(ScatterPlacement.PatchNoise(lattice, at), 2.0) / (3 * N);
                }
                TestContext.WriteLine($"asked for {share:F2} of the ground, got {sum:F3}");
                Assert.AreEqual(share, sum, 0.04, "patches over another share of the ground");
                Assert.AreEqual(0.2, least, 1e-6); Assert.AreEqual(1.0, most, 1e-6);
            }
            TestContext.WriteLine($"the patch noise spreads by {math.sqrt(spread):F3}");
            Assert.AreEqual(ScatterLattice.PatchSpread, math.sqrt(spread), 0.02);

            // None at all is even ground.
            Assert.AreEqual(layer.Chance, ScatterPlacement.Chance(layer, Lattice(default), level, 1e5, 0f));
            Assert.Throws<ArgumentOutOfRangeException>(() => { var g = Ground; g.PatchShare = 2f; Lattice(g); });
            Assert.Throws<ArgumentOutOfRangeException>(() => { var g = Ground; g.ValleyWavelength = double.NaN; Lattice(g); });
        }

        // Round a rock: most against its side, fewer further out, none past its reach and none inside it.
        // The most a cell can ask for is never less than it gets.
        [Test]
        public void SmallRocksGatherRoundLargeOnes()
        {
            var layer = ScatterLayer.Create(Config(), S0, 12, Split, 42u, 4, 0);
            Assert.AreEqual(-1, Layer(Config()).Around);
            Assert.AreEqual(0f, Layer(Config()).GroupDensity);
            var rng = new Unity.Mathematics.Random(0x6E0u);
            var lattice = Lattice(Ground);
            for (int k = 0; k < 2000; k++)
            {
                var rock = new ScatterCentre { Size = rng.NextFloat(1f, 8f), Company = rng.NextFloat() };
                double reach = ScatterPlacement.Reach(layer, rock.Size, rock.Company);
                Assert.LessOrEqual(reach, layer.GroupReach * rock.Size * 1.0001);
                Assert.AreEqual(ScatterPlacement.Buried, ScatterPlacement.Near(layer, rock, 0.3 * rock.Size));
                Assert.AreEqual(0f, ScatterPlacement.Near(layer, rock, reach));
                float last = 1f;
                for (double d = 0.36 * rock.Size; d < reach; d += 0.1 * rock.Size)
                {
                    float near = ScatterPlacement.Near(layer, rock, d);
                    Assert.LessOrEqual(near, last); last = near;
                }

                var site = new ScatterSite { Cover = rng.NextFloat3(), Slope = 0f, Valley = rng.NextFloat(-1f, 1f) };
                var c    = new ScatterCandidate { SizeDraw = rng.NextFloat() };
                float n  = rng.NextFloat();
                double chance = ScatterPlacement.Chance(layer, lattice, site, rng.NextDouble3(-1e6, 1e6), n);
                Assert.LessOrEqual(chance, ScatterPlacement.MostChance(layer, n));
                Assert.GreaterOrEqual(chance, layer.Chance * layer.GroupDensity * n * 0.999);
                float size = ScatterPlacement.Size(layer, c, site, n);
                Assert.That(size, Is.InRange(layer.SizeMin, ScatterPlacement.MostSize(layer, c)));
                Assert.GreaterOrEqual(size, ScatterPlacement.Size(layer, c, site, 0f), "smaller beside a rock");
                site.Slope = 55f;
                Assert.LessOrEqual(ScatterPlacement.Size(layer, c, site, n), size, "larger on a slope");
            }
        }

        // The grid carried past a quad's edge names the nodes that walking there does, however many out, and
        // stops where the surface does. A rock across an edge is found by it.
        [Test]
        public void TheGridGoesOnPastAQuadsEdge()
        {
            const int Depth = 5, N = 1 << Depth;
            int met = 0, ended = 0;
            foreach (var s in new[] { SurfaceDef.CubeSphere(1000.0), SurfaceDef.PlaneGrid(100.0, 3, 2), SurfaceDef.Cylinder(500.0, 900.0, 8, 3) })
                for (int quad = 0; quad < s.QuadCount; quad++)
                foreach (Edge e in new[] { Edge.South, Edge.East, Edge.North, Edge.West })
                for (int t = 0; t < N; t += 5)
                {
                    int  x = e == Edge.West ? 0 : e == Edge.East ? N - 1 : t, y = e == Edge.South ? 0 : e == Edge.North ? N - 1 : t;
                    int2 step = e == Edge.West ? new int2(-1, 0) : e == Edge.East ? new int2(1, 0) : e == Edge.South ? new int2(0, -1) : new int2(0, 1);
                    Assert.IsTrue(SurfaceMath.NodeBeyond(s, quad, Depth, x, y, out var at));
                    Assert.AreEqual(new NodeId(quad, Depth, x, y), at, "inside the quad");
                    var way = e;
                    for (int k = 1; k <= 4; k++)
                    {
                        var next = SurfaceMath.Neighbour(s, at, way);
                        bool found = SurfaceMath.NodeBeyond(s, quad, Depth, x + k * step.x, y + k * step.y, out var node);
                        Assert.AreEqual(next.Exists, found);
                        if (!found) { ended++; break; }
                        Assert.AreEqual(next.Node, node, $"{s.Type}, quad {quad}, {k} past {e} at {t}");
                        at  = next.Node;
                        way = SurfaceMath.Opposite(next.ArrivalEdge);
                        met++;
                    }
                }
            Assert.Greater(met, 1000); Assert.Greater(ended, 10);
            Assert.IsFalse(SurfaceMath.NodeBeyond(SurfaceDef.CubeSphere(1000.0), 0, Depth, -1, -1, out _), "a cube has nothing diagonally past a corner");
            Assert.IsTrue(SurfaceMath.NodeBeyond(SurfaceDef.Cylinder(500.0, 900.0, 8, 3), 1, Depth, -1, -2, out var corner));
            Assert.AreEqual(new NodeId(7 * 3 + 0, Depth, N - 1, N - 2), corner, "round the cylinder and a row down");
        }

        [Test]
        public void AnInstancePacksWhatItHas()
        {
            Assert.AreEqual(ScatterInstance.Stride, System.Runtime.InteropServices.Marshal.SizeOf<ScatterInstance>());
            var rng = new Unity.Mathematics.Random(0x9ACCu);
            for (int k = 0; k < 500; k++)
            {
                int   slot = rng.NextInt(0, ScatterInstance.MaxSlots), layer = rng.NextInt(0, ScatterInstance.MaxLayers);
                float turn = rng.NextFloat(), forest = rng.NextFloat();
                var   i    = new ScatterInstance { Bits = ScatterInstance.Pack(slot, layer, turn, forest) };
                Assert.AreEqual(slot, i.Slot); Assert.AreEqual(layer, i.Layer); Assert.AreEqual(turn, i.Turn, 1f / 255f); Assert.AreEqual(forest, i.Forest, 0.5f / 126f);
                float3 n = rng.NextFloat3Direction();
                Assert.Less(math.distance(n, ScatterPlacement.UnpackNormal(ScatterPlacement.PackNormal(n))), 2e-3f);
            }
        }

        // Ranges against a map of who has what: no two overlap, each starts where it may, and with all of
        // them back the buffer is whole again, whatever the order.
        [Test]
        public void RangesNeverOverlapAndAlwaysJoinAgain()
        {
            const int Capacity = 4096, Block = 4;
            var a     = new RangeAllocator(Capacity, Block);
            var owner = new int[Capacity];
            var held  = new List<(int Start, int Count, int Id)>();
            var rng   = new Unity.Mathematics.Random(0xF422u);
            int refused = 0;
            for (int step = 1; step < 20000; step++)
            {
                if (held.Count > 0 && rng.NextFloat() < (step / 2000 % 2 == 0 ? 0.35f : 0.65f))
                {
                    int k = rng.NextInt(held.Count);
                    var h = held[k];
                    a.Free(h.Start, h.Count);
                    for (int i = h.Start; i < h.Start + h.Count; i++) { Assert.AreEqual(h.Id, owner[i]); owner[i] = 0; }
                    held[k] = held[held.Count - 1]; held.RemoveAt(held.Count - 1);
                    continue;
                }
                int count = 1 + (int)(math.pow(rng.NextFloat(), 3f) * 300f);
                int start = a.Allocate(count);
                if (start < 0) { refused++; continue; }
                Assert.LessOrEqual(start + count, Capacity);
                for (int i = start; i < start + count; i++) { Assert.AreEqual(0, owner[i], "handed out twice"); owner[i] = step; }
                held.Add((start, count, step));
                Assert.GreaterOrEqual(a.Used, held.Sum(h => h.Count));
            }
            Assert.Greater(refused, 0, "the buffer never filled, so running out was never tried");
            foreach (var h in held) a.Free(h.Start, h.Count);
            Assert.AreEqual(0, a.Used);
            Assert.AreEqual(0, a.Allocate(Capacity), "the pieces did not join up");
            Assert.AreEqual(-1, a.Allocate(1));
            a.Free(0, Capacity);
            Assert.Throws<ArgumentException>(() => a.Free(0, Capacity), "freed twice");
            Assert.Throws<ArgumentOutOfRangeException>(() => new RangeAllocator(1000, 4));
        }
    }
}
