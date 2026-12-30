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
            SlopeStart = 50f, SlopeEnd = 60f, ClusterWavelength = 300.0, ClusterStrength = 0.8f,
            Align = 0.5f, Sink = 0.2f, DrawDistance = draw, Seed = 5u,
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
            Refused(c => { c.Density *= 1.02f; return c; },      "more than one to a cell");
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
                Assert.That(c.Size, Is.InRange(layer.SizeMin, layer.SizeMax));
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

        [Test]
        public void ChanceFollowsCoverAndSlope()
        {
            var c = Config(); c.SlopeStart = 0.5f; c.SlopeEnd = 1f; c.ClusterStrength = 0f;
            var plain = Layer(c);
            var site  = new ScatterSite { Cover = new float3(0.9f, 0.5f, 0.7f), Slope = 0.2f };
            double3 at = new double3(1e6, 2e6, 3e6);
            Assert.AreEqual(0.5 * plain.Chance, ScatterPlacement.Chance(plain, site, at), 1e-12);
            Assert.AreEqual(plain.Chance, c.Density * math.pow(S0 / 256.0, 2.0), 1e-9, "the density is not to a square metre");
            site.Slope = 1f;
            Assert.AreEqual(0.0, ScatterPlacement.Chance(plain, site, at), "on a cliff");
            site.Slope = 0f; site.Cover.y = 0f;
            Assert.AreEqual(0.0, ScatterPlacement.Chance(plain, site, at), "where the cover is none");

            // Clusters move the chance about and leave its mean.
            var clustered = Layer(Config());
            site.Cover.y = 1f;
            var rng = new Unity.Mathematics.Random(0xC1u);
            double sum = 0.0, low = 1.0, high = 0.0;
            for (int k = 0; k < 4000; k++)
            {
                double chance = ScatterPlacement.Chance(clustered, site, rng.NextDouble3(-1e6, 1e6)) / clustered.Chance;
                Assert.LessOrEqual(chance * clustered.Chance, ScatterPlacement.MostChance(clustered));
                sum += chance / 4000.0; low = math.min(low, chance); high = math.max(high, chance);
            }
            Assert.AreEqual(1.0, sum, 0.03);
            Assert.Less(low, 0.6); Assert.Greater(high, 1.4);
        }

        [Test]
        public void AnInstancePacksWhatItHas()
        {
            Assert.AreEqual(ScatterInstance.Stride, System.Runtime.InteropServices.Marshal.SizeOf<ScatterInstance>());
            var rng = new Unity.Mathematics.Random(0x9ACCu);
            for (int k = 0; k < 500; k++)
            {
                int   slot = rng.NextInt(0, ScatterInstance.MaxSlots), layer = rng.NextInt(0, ScatterInstance.MaxLayers);
                float turn = rng.NextFloat();
                var   i    = new ScatterInstance { Bits = ScatterInstance.Pack(slot, layer, turn) };
                Assert.AreEqual(slot, i.Slot); Assert.AreEqual(layer, i.Layer); Assert.AreEqual(turn, i.Turn, 1e-4f);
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
