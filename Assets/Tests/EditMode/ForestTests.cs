using System;
using System.Linq;
using NUnit.Framework;
using Unity.Mathematics;
using Sonoma.Core.Content;
using Sonoma.Core.Generation;
using Sonoma.Core.Surface;

namespace Sonoma.Tests
{
    // The forest's pure half (Docs/M7_Content_Plan.md, M7e): where a tree stands is its cell's business and
    // no chunk's. ForestJobTests runs the jobs and draws.
    public class ForestTests
    {
        internal static ForestConfig Config => new ForestConfig
        {
            TileWidth = 39.0, DepthsUp = 2, SizeMin = 0.85f, SizeMax = 1.15f, Vary = 0.12f,
            StandWavelength = 120.0, StandOctaves = 2, StandStrength = 0.6f, ClearOf = 2f, Seed = 1u,
        };

        static readonly ForestBiome[] Plain = { new ForestBiome { Tint = 1f, Size = 1f } };

        internal static ForestParams Create(in SurfaceDef s, in HeightParams hp, int maxDepth, ForestConfig? config = null, ForestBiome[] biomes = null, float split = 4f)
        {
            double s0 = hp.S0;
            var lattice = ScatterLattice.Create(hp, new CoverParams { SlopeOctaves = 5 }, maxDepth, ScatterTests.Ground);
            return ForestParams.Create(config ?? Config, s, SurfaceMath.BuildRoots(s)[0], hp, lattice, maxDepth, d => split * s0 / (1L << d),
                                       biomes ?? Plain, 3.07f, 11.9f);
        }

        static readonly SurfaceDef Planet = EarthScaleTests.Earth;
        static HeightParams Params(in SurfaceDef s) => HeightParams.Create(s, 33, 0.0, 24, 9000f, 0.5f, 2f, 42u);
        static ForestParams Earth(ForestConfig? c = null) => Create(Planet, Params(Planet), 19, c);

        [Test]
        public void ATileIsTheNearestDepthToItsWidth()
        {
            var p = Earth();
            Assert.AreEqual(18, p.TileDepth, "38.2 m at a face's middle"); Assert.AreEqual(21, p.CellDepth); Assert.AreEqual(16, p.MinDepth);
            Assert.AreEqual(1270f, p.Range, 1f);
            Assert.AreEqual(22.8, p.CellArea, 0.1);
            Assert.AreEqual(0, p.Tiles(15)); Assert.AreEqual(16, p.Tiles(16)); Assert.AreEqual(4, p.Tiles(17)); Assert.AreEqual(1, p.Tiles(18)); Assert.AreEqual(1, p.Tiles(19));
            Assert.AreEqual(0, default(ForestParams).Tiles(18), "no forest has a tile");
            // A ring's S0 is its root quad's diagonal, 1.4 widths, and would pick the depth below.
            foreach (var (s, max, depth) in new[] { (StressSceneTests.SmallPlanet.Surface, 17, 16), (StressSceneTests.Ringworld.Surface, 16, 15),
                                                    (StressSceneTests.NarrowRing.Surface, 14, 12), (StressSceneTests.Terrarium.Surface, 9, 8) })
                Assert.AreEqual(depth, Create(s, Params(s), max).TileDepth, s.Type.ToString());

            void Refused(Func<ForestConfig, ForestConfig> change, string why) => Assert.Throws<ArgumentOutOfRangeException>(() => Earth(change(Config)), why);
            Refused(c => { c.TileWidth = 0.0; return c; },             "no tile");
            Refused(c => { c.TileWidth = 1e-3; return c; },            "cells past the deepest node");
            Refused(c => { c.DepthsUp = 4; return c; },                "a chunk of 256 tiles");
            Refused(c => { c.SizeMin = 1.2f; return c; },              "sizes out of order");
            Refused(c => { c.StandWavelength = double.NaN; return c; }, "stands of NaN");
            Refused(c => { c.StandStrength = 1.5f; return c; },        "stands barer than bare");
            Refused(c => { c.Vary = float.NaN; return c; },            "brightness of NaN");
            Assert.Throws<ArgumentOutOfRangeException>(() => Create(Planet, Params(Planet), 19, null, new ForestBiome[0]), "no biomes");
            Assert.Throws<ArgumentOutOfRangeException>(() => Create(Planet, Params(Planet), 19, null, new[] { new ForestBiome { Tint = 3f, Size = 1f } }), "a tint past 2");
            Assert.Throws<ArgumentOutOfRangeException>(() => Create(Planet, Params(Planet), 19, null, new[] { new ForestBiome { Tint = 1f } }), "trees of no size");
        }

        // Every tile uses each of the mesh's trees once, and two tiles seldom in the same order.
        [Test]
        public void EachOfATilesTreesIsUsedOnce()
        {
            var p = Earth();
            var orders = new System.Collections.Generic.HashSet<int>();
            for (int t = 0; t < 300; t++)
            {
                var tile = new NodeId(3, p.TileDepth, 100000 + t % 20, 70000 + t / 20);
                var used = Enumerable.Range(0, 64).Select(k => ForestPlacement.MeshTree(tile, tile.X * 8 + k % 8, tile.Y * 8 + k / 8, p)).ToArray();
                CollectionAssert.AreEquivalent(Enumerable.Range(0, 64), used);
                orders.Add(used[0]);
            }
            Assert.Greater(orders.Count, 55, "the tiles repeat");
        }

        // A chunk's sixteenths: a child covers a quarter of its parent's and a grandchild one, no two the same,
        // and a tree stands in one that is covered by the chunk it stands in.
        [Test]
        public void AChildCoversItsShareOfItsParent()
        {
            var rng = new Unity.Mathematics.Random(0x4E6u);
            for (int n = 0; n < 200; n++)
            {
                int depth = rng.NextInt(0, 20);
                var node  = new NodeId(rng.NextInt(0, 6), depth, rng.NextInt(0, 1 << depth), rng.NextInt(0, 1 << depth));
                Assert.AreEqual(ForestPlacement.AllRegions, ForestPlacement.RegionsUnder(node, node));
                uint children = 0u, grand = 0u;
                for (int c = 0; c < 4; c++)
                {
                    uint r = ForestPlacement.RegionsUnder(node.Child(c), node);
                    Assert.AreEqual(4, math.countbits(r)); Assert.AreEqual(0u, children & r);
                    children |= r;
                    for (int g = 0; g < 4; g++)
                    {
                        var  at = node.Child(c).Child(g);
                        uint q  = ForestPlacement.RegionsUnder(at, node);
                        Assert.AreEqual(1, math.countbits(q)); Assert.AreEqual(q, q & r); Assert.AreEqual(0u, grand & q);
                        grand |= q;
                        double u = math.lerp(at.UMin, at.UMax, rng.NextDouble(0.01, 0.99)), v = math.lerp(at.VMin, at.VMax, rng.NextDouble(0.01, 0.99));
                        Assert.AreEqual(q, 1u << ForestPlacement.Region(node, u, v));
                        Assert.AreEqual(0u, ForestPlacement.RegionsUnder(at.Child(0), node), "three depths down is not told apart");
                    }
                }
                Assert.AreEqual(ForestPlacement.AllRegions, children); Assert.AreEqual(ForestPlacement.AllRegions, grand);
                Assert.AreEqual(0u, ForestPlacement.RegionsUnder(node, node.Child(1)), "a parent under its child");
            }
        }

        // As many trees to a square metre at a cube face's corner and by its edge as in its middle, and as the
        // density says, with the stands on.
        [Test]
        public void TreesAreAsDenseAsTheDensity()
        {
            var p    = Earth();
            var root = SurfaceMath.BuildRoots(Planet)[2];
            int span = 1 << p.TileDepth;
            const int Side = 14, Places = 12;
            foreach (var (name, x, y) in new[] { ("middle", 0.5, 0.5), ("edge", 0.0, 0.5), ("corner", 0.0, 0.0) })
            foreach (double density in new[] { 0.2, 0.5, 0.85, 1.0 })
            {
                double ground = 0.0; int trees = 0, cells = 0;
                for (int place = 0; place < Places; place++)
                {
                    int x0 = math.clamp((int)(x * span) + 60 * place, 0, span - Side), y0 = math.clamp((int)(y * span) + 45 * place, 0, span - Side);
                    for (int t = 0; t < Side * Side; t++)
                    {
                        var tile = new NodeId(2, p.TileDepth, x0 + t % Side, y0 + t / Side);
                        // By its corners, and not by the tangents the placement goes by.
                        double3 a = SurfaceMath.SurfacePoint(Planet, root, tile.UMin, tile.VMin);
                        double3 e = SurfaceMath.SurfacePoint(Planet, root, tile.UMax, tile.VMin) - a, n = SurfaceMath.SurfacePoint(Planet, root, tile.UMin, tile.VMax) - a;
                        ground += math.length(math.cross(e, n));
                        double area = ForestPlacement.TileArea(Planet, root, tile, p);
                        for (int k = 0; k < 64; k++)
                        {
                            var c = ForestPlacement.Candidate(new NodeId(2, p.CellDepth, tile.X * 8 + k % 8, tile.Y * 8 + k / 8), p);
                            double noise = density < 1.0 ? ForestPlacement.Stands(SurfaceMath.SurfacePoint(Planet, root, c.U, c.V), p) : 0.0;
                            if (c.Threshold < ForestPlacement.Chance(density, noise, area, p)) trees++;
                            cells++;
                        }
                    }
                }
                double expected = density * ground / p.CellArea;
                TestContext.WriteLine($"{name}, {density}: {trees} trees where {expected:F0} should stand, in {cells} cells");
                Assert.AreEqual(expected, trees, 0.05 * expected);
                if (name == "edge") Assert.Less(ground / p.CellArea, 0.75 * cells, "the edge's cells are no smaller, so nothing was tried");
            }
        }

        // Stands make thickets and clearings of half-open forest, and leave the full and the bare alone.
        [Test]
        public void StandsGatherHalfOpenForest()
        {
            var p   = Earth();
            var rng = new Unity.Mathematics.Random(0x57Au);
            double low = 1.0, high = 0.0;
            for (int k = 0; k < 4000; k++)
            {
                double n = ForestPlacement.Stands(math.normalize(rng.NextDouble3(-1.0, 1.0)) * Planet.Radius, p), half = ForestPlacement.Chance(0.5, n, 1.0, p);
                low = math.min(low, half); high = math.max(high, half);
                Assert.AreEqual(1.0, ForestPlacement.Chance(1.0, n, 1.0, p)); Assert.AreEqual(0.0, ForestPlacement.Chance(0.0, n, 1.0, p));
                if (n <= 1.0) Assert.LessOrEqual(half, ForestPlacement.MostChance(0.5, 1.0, p));
            }
            Assert.Less(low, 0.2); Assert.Greater(high, 0.8);
        }

        [Test]
        public void ATreePacksWhatItHas()
        {
            Assert.AreEqual(ForestTree.Stride, System.Runtime.InteropServices.Marshal.SizeOf<ForestTree>());
            Assert.AreEqual(ForestTile.Stride, System.Runtime.InteropServices.Marshal.SizeOf<ForestTile>());
            Assert.IsFalse(default(ForestTree).Stands);
            var rng = new Unity.Mathematics.Random(0x7EEu);
            for (int k = 0; k < 2000; k++)
            {
                float3 at = rng.NextFloat3(-65f, 65f), tint = rng.NextFloat3(0f, 2f);
                float  rise = rng.NextFloat(-65f, 65f), turn = rng.NextFloat(0f, 0.9999f), size = rng.NextFloat(0.02f, 2.5f), density = rng.NextFloat(0f, 2f);
                float2 slope = rng.NextFloat2(-1.5f, 1.5f);
                int    region = rng.NextInt(0, 16);
                var t = ForestTree.Pack(at, rise, turn, size, density, region, tint, slope);
                Assert.IsTrue(t.Stands);
                Assert.Less(math.cmax(math.abs(at - t.At)), 1.1e-3f); Assert.AreEqual(rise, t.Rise, 1.1e-3f);
                Assert.AreEqual(turn, t.Turn, 1f / 255f); Assert.AreEqual(size, t.Size, 0.0051f); Assert.AreEqual(density, t.Density, 0.004f);
                Assert.AreEqual(region, t.Region);
                Assert.Less(math.cmax(math.abs(tint - t.Tint)), 0.017f); Assert.Less(math.cmax(math.abs(slope - t.Slope)), 0.0245f);
            }
            var level = ForestTree.Pack(0f, 0f, 0f, 0.001f, 1f, 0, 1f, 0f);
            Assert.IsTrue(level.Stands, "a small tree is none"); Assert.AreEqual(float2.zero, level.Slope); Assert.AreEqual(float3.zero, level.At);
            Assert.AreEqual(ForestTree.Furthest, ForestTree.Pack(500f, 0f, 0f, 1f, 1f, 0, 1f, 0f).At.x, 1e-3f, "a tree too far off its tile's middle wraps round");
        }
    }
}
