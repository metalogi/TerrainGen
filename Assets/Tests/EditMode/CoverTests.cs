using System;
using NUnit.Framework;
using Unity.Mathematics;
using Sonoma.Core.Generation;
using Sonoma.Core.Surface;

namespace Sonoma.Tests
{
    // The cover fields (Docs/M7_Content_Plan.md, M7b): forest, rock and grass from the climate at the
    // ground, the slope, the wetness and the shore, and the one route that computes them. UnityEngine-
    // free, so it runs in the harness; CoverJobTests holds the Burst jobs to this.
    public class CoverTests
    {
        static readonly SurfaceDef Planet = SurfaceDef.CubeSphere(200000.0);

        static CoverConfig Shaping => MacroTests.CoverConfig;

        // A small planet's detail, gullied both ways, as the stress scenes run it.
        static HeightParams Detail(in SurfaceDef s) =>
            HeightParams.Create(s, 9, 0.0, 14, 4000f, 0.6f, 2f, 42u)
                        .WithBands(50000.0, 2000.0).WithRoughness(0.5f, 5000.0)
                        .WithGullies(8f, 3000.0, 2f).WithSteeredGullies(0.6f, 3000.0, 4, 0.2f, 2f);

        // One forested biome everywhere, so nothing but the field under test varies.
        static MacroConfig Config(CoverConfig? cover, params BiomeConfig[] biomes) => new MacroConfig
        {
            LevelCount = 3, Persistence = 0.5f, BaseHeightScale = 900f, EquatorTemperature = 25f, PoleTemperature = -20f,
            LapseRate = 6.5f, TemperatureNoise = 5f, MoistureNoise = 1.5f, RuggednessNoise = 1.5f, Seed = 7u,
            Biomes = biomes, BiomeSharpness = 2, TemperatureScale = 15f, MoistureScale = 0.5f,
            RuggednessGainMin = -0.5f, RuggednessGainMax = 1f, Cover = cover,
        };

        static readonly BiomeConfig Forested = new BiomeConfig { Temperature = 10f, Moisture = 0.5f, Cover = new float3(0.6f, 0.1f, 0.5f) };

        static float3 Cover(in HeightParams hp, in MacroParams mp, float height = 500f, float slope = 0f, float wetness = 0f,
                            float temperature = 15f, double3 at = default, int octave = 0)
            => CoverFields.Evaluate(at, octave, height, slope, wetness, temperature,
                                    Biomes.Classify(temperature, 0.5f, mp), mp.Cover, hp);

        // The slope overload returns the height's own bits on every path -- plain, banded, damped,
        // steered -- at every band limit, whatever slope is asked for: reading the slope moved no
        // terrain. Its slope is the same at every band limit that carries the octaves named, and it is
        // their real tangent slope by central differences: exactly without the gully term, and near it
        // with the term, whose slope leaves out how its damping and stripes vary (0.16 on average on the
        // cylinder, the steepest world here).
        [Test]
        public void TheSlopeLeavesTheHeightAlone()
        {
            foreach (var s in new[] { Planet, SurfaceDef.PlaneGrid(100000.0, 2, 2), SurfaceDef.Cylinder(50000.0, 60000.0, 8) })
            {
                var plain  = HeightParams.Create(s, 9, 0.0, 14, 4000f, 0.6f, 2f, 42u);
                var roots  = SurfaceMath.BuildRoots(s);
                var rng    = new Unity.Mathematics.Random(0x510Eu);
                double worst = 0.0, gullied = 0.0;
                int    gulliedPoints = 0;
                foreach (var p in new[] { plain, plain.WithBands(50000.0, 2000.0),
                                          plain.WithBands(50000.0, 2000.0).WithContinentalCutoff(60000.0, 0f), Detail(s) })
                for (int k = 0; k < 60; k++)
                {
                    double3 x = SurfaceMath.SurfacePoint(s, roots[rng.NextInt(0, roots.Length)], rng.NextDouble(0.1, 0.9), rng.NextDouble(0.1, 0.9));
                    var macro = new MacroSample
                    {
                        BaseHeight = rng.NextDouble(-2000.0, 2000.0), Wetness = rng.NextFloat(),
                        BandGain = k % 2 == 0 ? 0f : rng.NextFloat3(-0.5f, 1.5f),
                    };
                    float at6 = float.NaN;
                    for (int oct = 0; oct < p.OctaveCount; oct++)
                    foreach (int slopeOctaves in new[] { 0, 7, p.OctaveCount })
                    {
                        float h = TerrainHeightFunction.Height(x, oct, macro, p, slopeOctaves, out double3 gradient);
                        float slope = (float)math.length(gradient);
                        Assert.AreEqual(math.asuint(TerrainHeightFunction.Height(x, oct, macro, p)), math.asuint(h),
                            $"{s.Type}, octave {oct}, {slopeOctaves} slope octaves at {x}: the height moved");
                        if (slopeOctaves == 0) Assert.AreEqual(0f, slope, "a slope of no octaves");
                        if (slopeOctaves != 7) continue;
                        if (oct == 6) at6 = slope;
                        if (oct > 6) Assert.AreEqual(math.asuint(at6), math.asuint(slope), $"octave {oct} changes the slope of the first seven");
                    }

                    // By differences on two tangent directions.
                    double3 up = math.normalize(p.SurfaceUp(x)), e = math.normalize(math.cross(up, math.abs(up.y) < 0.9 ? new double3(0, 1, 0) : new double3(1, 0, 0)));
                    double3 f  = math.cross(up, e);
                    const double Step = 0.5;
                    double Rate(double3 d, HeightParams q) => (Sum(x + d * Step, q, macro) - Sum(x - d * Step, q, macro)) / (2.0 * Step);
                    double by = math.length(new double2(Rate(e, p), Rate(f, p)));
                    double off = math.abs(by - at6) / math.max(0.05, by);
                    if (p.HasGullies) { gullied += off; gulliedPoints++; }
                    else worst = math.max(worst, off);
                }
                gullied /= gulliedPoints;
                TestContext.WriteLine($"{s.Type}: relative slope error {worst:E2} at worst, {gullied:F3} on average with gullies");
                Assert.Less(worst, 1e-3, $"{s.Type}: the slope is not the terrain's");
                Assert.Less(gullied, 0.25, $"{s.Type}: the slope with gullies is not the terrain's");
            }
        }

        // The first seven octaves in double, which a float height would difference to noise.
        // M7d: the slope the cover reads is the whole ground's, the macro base height's with the detail's,
        // added as vectors. Against differences of the height itself along u and v, on every topology.
        [Test]
        public void TheSlopeSeesTheBaseHeight()
        {
            foreach (var s in new[] { Planet, SurfaceDef.PlaneGrid(100000.0, 2, 2), SurfaceDef.Cylinder(50000.0, 60000.0, 8) })
            {
                var hp    = HeightParams.Create(s, 9, 0.0, 14, 1000f, 0.6f, 2f, 42u);
                // One biome and even ruggedness: how the bands' gains vary from place to place is left out of
                // the slope, as how the gullies' damping does.
                var even  = Config(Shaping, Forested);
                even.RuggednessGainMin = even.RuggednessGainMax = 0f;
                var mp    = MacroParams.Create(s, hp, even);
                var roots = SurfaceMath.BuildRoots(s);
                var maps  = new StressSceneTests.TexelReader(new StressSceneTests.LazyTexels(s, roots, mp));
                var rng   = new Unity.Mathematics.Random(0xBA5Eu);
                int   depth = 9, oct = mp.Cover.SlopeOctaves - 1;
                double worst = 0.0, left = 0.0;
                for (int k = 0; k < 60; k++)
                {
                    int    q = rng.NextInt(0, roots.Length);
                    double u = rng.NextDouble(0.02, 0.98), v = rng.NextDouble(0.02, 0.98);
                    const double H = 1e-6;
                    double3 P(double a, double b) => SurfaceMath.SurfacePoint(s, roots[q], a, b);
                    // In double before the height is narrowed: a float metre is too coarse over a step this short.
                    double Z(double a, double b)
                    {
                        var m = TerrainHeightFunction.Macro(maps, mp, hp, q, mp.Layout.MacroLevel(depth), a, b, oct);
                        return m.BaseHeight + Sum(P(a, b), hp, m, oct + 1);
                    }
                    double3 du = (P(u + H, v) - P(u - H, v)) / (2 * H), dv = (P(u, v + H) - P(u, v - H)) / (2 * H);
                    double  zu = (Z(u + H, v) - Z(u - H, v)) / (2 * H), zv = (Z(u, v + H) - Z(u, v - H)) / (2 * H);
                    double  e = math.dot(du, du), f = math.dot(du, dv), g = math.dot(dv, dv);
                    double  by = math.sqrt((g * zu * zu - 2 * f * zu * zv + e * zv * zv) / (e * g - f * f));

                    var    site = SurfaceSite.At(maps, mp, hp, q, u, v, P(u, v), depth, oct, false);
                    worst = math.max(worst, math.abs(site.Slope - by) / math.max(0.02, by));
                    TerrainHeightFunction.Height(P(u, v), oct, TerrainHeightFunction.Macro(maps, mp, hp, q, mp.Layout.MacroLevel(depth), u, v, oct),
                                                 hp, mp.Cover.SlopeOctaves, out double3 detail);
                    left = math.max(left, math.abs(math.length(detail) - by) / math.max(0.02, by));
                }
                TestContext.WriteLine($"{s.Type}: relative slope error {worst:E2} at worst; {left:F2} with the base height left out");
                Assert.Less(worst, 1e-2, $"{s.Type}: the cover's slope is not the ground's");
                Assert.Greater(left, 0.05, $"{s.Type}: the base height has no slope here, so nothing was tried");
            }
        }

        static double Sum(double3 x, in HeightParams p, in MacroSample m, int octaves = 7)
            => p.HeightScale * LatticeNoise.Fbm(x / p.OctaveWavelength0, octaves, p.Persistence, p.Lacunarity, p.Seed, m.BandGain,
                   p.LowBandEnd, p.MidBandEnd, p.FinePersistence, p.CrossoverOctave, p.FirstOctave, p.CoarseGain,
                   p.HasGullies ? p.GullyStartOctave : p.OctaveCount, p.GullyDamping * (1.0 + (double)p.WetFloorDamping * m.Wetness),
                   p.HeightScale / p.OctaveWavelength0, p.SurfaceUp(x),
                   p.HasStripes ? p.StripeStartOctave : p.OctaveCount, p.HasStripes ? p.StripeEndOctave : p.OctaveCount,
                   p.HasStripes ? p.GullyAmplitude / (1.0 + (double)p.WetGullyFade * m.Wetness) : 0.0,
                   (double)p.GullySlope * p.GullySlope);

        // What each field does, one input at a time: no trees past the treeline, on cliffs, or at the
        // shore, exactly; none in a biome that has none, however wet; rock on every cliff; grass off
        // the rock and thinner under trees; and everything in 0..1 however the inputs are pushed.
        [Test]
        public void EachFieldFollowsItsInputs()
        {
            var hp = Detail(Planet);
            var c  = Shaping;
            c.ClearingStrength = 0f;
            var mp = MacroParams.Create(Planet, hp, Config(c, Forested));

            Assert.AreEqual(0.6f, Cover(hp, mp).x, 1e-6f, "flat, warm, high and dry ground has the biome's forest");
            Assert.AreEqual(0.1f, Cover(hp, mp).y, 1e-6f, "and its rock");
            Assert.AreEqual(0.5f * (1f - c.ForestShade * 0.6f), Cover(hp, mp).z, 1e-6f, "and its grass, shaded");

            Assert.AreEqual(0f, Cover(hp, mp, temperature: c.TreelineCold).x, "trees at the treeline");
            Assert.AreEqual(0.6f, Cover(hp, mp, temperature: c.TreelineWarm).x, 1e-6f, "the treeline reaches too far down");
            Assert.AreEqual(0f, Cover(hp, mp, slope: c.ForestSlopeEnd).x, "trees on a cliff");
            Assert.AreEqual(0f, Cover(hp, mp, height: (float)c.SeaLevel + c.ForestShoreClear).x, "trees on the beach");
            Assert.Greater(Cover(hp, mp, height: (float)c.SeaLevel + c.ForestShoreClear).z, 0f, "the beach's edge has lost its grass");
            Assert.AreEqual(1f, Cover(hp, mp, slope: c.RockSlopeEnd).y, "a cliff that is not rock");
            Assert.AreEqual(0f, Cover(hp, mp, slope: c.RockSlopeEnd).z, "grass on a cliff");
            Assert.AreEqual(float3.zero, Cover(hp, mp, height: (float)c.SeaLevel - 100f, slope: 2f), "cover under the sea");
            Assert.Greater(Cover(hp, mp, wetness: 1f).x, Cover(hp, mp).x, "a valley floor is no more wooded");

            float last = -1f;
            for (float t = c.TreelineCold - 2f; t <= c.TreelineWarm + 2f; t += 0.1f)
            {
                float f = Cover(hp, mp, temperature: t).x;
                Assert.GreaterOrEqual(f, last, $"the forest thins with warmth at {t} C");
                last = f;
            }

            var bare = Forested;
            bare.Cover = new float3(0f, 0.2f, 0f);
            var none = MacroParams.Create(Planet, hp, Config(Shaping, bare));
            var full = MacroParams.Create(Planet, hp, Config(Shaping, Forested));
            var rng  = new Unity.Mathematics.Random(0xC0Fu);
            for (int k = 0; k < 5000; k++)
            {
                double3 at = math.normalize(rng.NextDouble3(-1.0, 1.0)) * Planet.Radius;
                float   h = rng.NextFloat(-3000f, 3000f), g = rng.NextFloat(0f, 3f), w = rng.NextFloat(), t = rng.NextFloat(-30f, 40f);
                int     o = rng.NextInt(0, hp.OctaveCount);
                float3  x = Cover(hp, full, h, g, w, t, at, o);
                Assert.IsTrue(math.all(x >= 0f) && math.all(x <= 1f), $"cover {x} at {h} m, slope {g}, {t} C");
                Assert.AreEqual(0f, Cover(hp, none, h, g, w, t, at, o).x, "trees in a biome with none");
            }
        }

        // Clearings break up a mixed forest and leave the mean where it was, so a chunk too coarse to
        // carry them has the forest's mean density; and they leave solid forest and bare ground alone.
        [Test]
        public void ClearingsKeepTheMean()
        {
            var hp = Detail(Planet);
            foreach (float density in new[] { 0.5f, 1f })
            {
                var b = Forested;
                b.Cover.x = density;
                var mp = MacroParams.Create(Planet, hp, Config(Shaping, b));
                Assert.Greater(mp.Cover.ClearingEnd, mp.Cover.ClearingOctave, "the test world carries no clearings");

                var    rng = new Unity.Mathematics.Random(0xC1Eu);
                double sum = 0.0, least = 1.0, most = 0.0;
                const int N = 20000;
                for (int k = 0; k < N; k++)
                {
                    double3 at = math.normalize(rng.NextDouble3(-1.0, 1.0)) * Planet.Radius;
                    float   f  = Cover(hp, mp, at: at, octave: hp.OctaveCount - 1).x;
                    sum += f; least = math.min(least, f); most = math.max(most, f);
                    Assert.AreEqual(density, Cover(hp, mp, at: at, octave: mp.Cover.ClearingOctave - 1).x, 1e-6f,
                        "a band limit without the clearings has them");
                }
                TestContext.WriteLine($"density {density}: mean {sum / N:F3}, from {least:F2} to {most:F2}");
                Assert.AreEqual(density, sum / N, 0.02, "the clearings move the mean density");
                if (density < 1f) { Assert.Less(least, 0.1); Assert.Greater(most, 0.9); }
                else Assert.AreEqual(1.0, least, 1e-6, "clearings in solid forest");
            }
        }

        // Cover on or off, biomes with densities or without: the same heights to the bit, over real
        // maps with erosion, whose drainage the cover reads at depths the gullies do not. And
        // SurfaceSite's height is HeightAtPoint's.
        [Test]
        public void CoverMovesNoHeight()
        {
            var c     = ErosionBuildTests.Make("plane", SurfaceDef.PlaneGrid(100000.0, 2, 2), ErosionBuildTests.Incising(), general: true);
            var built = ErosionBuildTests.Build(c, out float2[] drainage, out _, out _);
            var maps  = new MacroTests.ArrayTexels(built, drainage);
            var hp    = c.Height.WithGullies(8f, c.Height.OctaveWavelength0 / 32.0, 2f);
            var with  = c.Config; with.Cover = Shaping;
            var on    = MacroParams.Create(c.Surface, hp, with);
            Assert.IsTrue(on.Cover.Enabled);
            Assert.IsFalse(c.Macro.Cover.Enabled);

            var rng = new Unity.Mathematics.Random(0xC03u);
            int wooded = 0, eroded = 0;
            for (int k = 0; k < 2000; k++)
            {
                double3 p     = SurfaceMath.SurfacePoint(c.Surface, c.Roots[rng.NextInt(0, 4)], rng.NextDouble(), rng.NextDouble());
                int     depth = rng.NextInt(0, 9);
                float   want  = TerrainHeightFunction.HeightAtPoint(c.Surface, p, depth, hp, c.Macro, maps);
                var     site  = SurfaceSite.AtPoint(c.Surface, p, depth, hp, on, maps);
                Assert.AreEqual(math.asuint(want), math.asuint(site.Height), $"depth {depth} at {p}: the cover moved the height");
                Assert.AreEqual(math.asuint(want), math.asuint(SurfaceSite.AtPoint(c.Surface, p, depth, hp, c.Macro, maps).Height));
                if (site.Cover.x > 0.1f) wooded++;
                if (site.Wetness > 0.2f) eroded++;
            }
            Assert.Greater(wooded, 100, "hardly any forest to check over");
            Assert.Greater(eroded, 20, "no wet ground to check over");
        }

        // Two quads reach a shared cube edge by different parameterisations, 1e-9 m apart, so their
        // climate and cover agree as closely as their heights do; and with the vertex's bytes, to a
        // step of rounding.
        [Test]
        public void CoverAgreesAcrossACubeEdge()
        {
            var hp    = Detail(Planet);
            var mp    = MacroParams.Create(Planet, hp, Config(Shaping, MacroTests.BiomeConfigs));
            var roots = SurfaceMath.BuildRoots(Planet);
            var maps  = new StressSceneTests.TexelReader(new StressSceneTests.LazyTexels(Planet, roots, mp));
            float worst = 0f, worstT = 0f, worstS = 0f;
            int   checkedPoints = 0;
            for (int q = 0; q < 6; q++)
            foreach (Edge edge in new[] { Edge.South, Edge.East, Edge.North, Edge.West })
            {
                var link = SurfaceMath.CubeEdgeLink(q, edge);
                for (int k = 0; k <= 32; k++)
                {
                    double along = k / 32.0;
                    EdgeUV(edge, along, out double u, out double v);
                    EdgeUV(link.Edge, link.Reversed ? 1.0 - along : along, out double u2, out double v2);
                    const int Depth = 8;
                    int oct = hp.MaxOctave(Depth);
                    var a = SurfaceSite.At(maps, mp, hp, q, u, v, SurfaceMath.SurfacePoint(Planet, roots[q], u, v), Depth, oct, false);
                    var b = SurfaceSite.At(maps, mp, hp, link.Face, u2, v2, SurfaceMath.SurfacePoint(Planet, roots[link.Face], u2, v2), Depth, oct, false);
                    worst  = math.max(worst, math.cmax(math.abs(a.Cover - b.Cover)));
                    worstT = math.max(worstT, math.abs(a.Temperature - b.Temperature));
                    worstS = math.max(worstS, math.abs(a.Slope - b.Slope));
                    checkedPoints++;
                }
            }
            TestContext.WriteLine($"{checkedPoints} points: cover within {worst:E2}, temperature within {worstT:E2} C, slope within {worstS:E2}");
            Assert.Less(worst, 1e-4f, "cover disagrees across a cube edge");
            Assert.Less(worstT, 1e-4f, "climate disagrees across a cube edge");
        }

        static void EdgeUV(Edge edge, double along, out double u, out double v)
        {
            u = edge == Edge.East ? 1.0 : edge == Edge.West ? 0.0 : along;
            v = edge == Edge.North ? 1.0 : edge == Edge.South ? 0.0 : along;
        }

        // A world with no macro layer, or no biomes, has no climate and no cover to carry, so
        // SampleScene's vertices keep zero bytes there.
        [Test]
        public void NoBiomesCarryNothing()
        {
            var hp   = Detail(Planet);
            var none = default(MacroParams);
            var site = SurfaceSite.At(new MacroTests.ArrayTexels(new float4[1], new float2[1]), none, hp, 0, 0.3, 0.4,
                                      SurfaceMath.SurfacePoint(Planet, SurfaceMath.BuildRoots(Planet)[0], 0.3, 0.4), 5, 9, true);
            Assert.AreNotEqual(0f, site.Height);
            Assert.AreEqual(0u, SurfaceSite.PackClimate(site, none));
            Assert.AreEqual(0, site.PackedCover);

            Assert.AreEqual((ushort)0x80FF, CoverFields.Pack(1f, 0.5f), "forest is the low byte");
            Assert.AreEqual(new float2(1f, 128f / 255f), CoverFields.Unpack(0xABCD80FFu));
        }

        [Test]
        public void CoverIsValidated()
        {
            var hp = Detail(Planet);
            void Refused(string what, Func<CoverConfig, CoverConfig> change) =>
                Assert.Throws<ArgumentOutOfRangeException>(
                    () => MacroParams.Create(Planet, hp, Config(change(Shaping), Forested)), what);

            Refused("a slope range reversed",      c => { c.ForestSlopeEnd = c.ForestSlopeStart; return c; });
            Refused("a rock range below zero",     c => { c.RockSlopeStart = -0.1f; return c; });
            Refused("a treeline reversed",         c => { c.TreelineWarm = c.TreelineCold - 1f; return c; });
            Refused("a shore reversed",            c => { c.ShoreFull = c.ShoreClear; return c; });
            Refused("the forest's shore reversed", c => { c.ForestShoreFull = c.ForestShoreClear; return c; });
            Refused("a NaN strength",              c => { c.ClearingStrength = float.NaN; return c; });
            Refused("a shade past one",            c => { c.ForestShade = 1.5f; return c; });
            Refused("no slope wavelength",         c => { c.SlopeWavelength = 0.0; return c; });
            Refused("an infinite sea",             c => { c.SeaLevel = double.PositiveInfinity; return c; });
            var dense = Forested; dense.Cover.x = 1.2f;
            Assert.Throws<ArgumentOutOfRangeException>(() => MacroParams.Create(Planet, hp, Config(Shaping, dense)), "a density past one");
            Assert.IsFalse(MacroParams.Create(Planet, hp, Config(Shaping)).Cover.Enabled, "cover without biomes");
            Assert.IsFalse(MacroParams.Create(Planet, hp, Config(null, Forested)).Cover.Enabled, "cover without a CoverConfig");
        }
    }
}
