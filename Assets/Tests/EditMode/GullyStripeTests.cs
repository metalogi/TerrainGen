using NUnit.Framework;
using Unity.Mathematics;
using Sonoma.Core.Generation;
using Sonoma.Core.Surface;

namespace Sonoma.Tests
{
    // M5c-2, G2 (Docs/M5_MacroLayer_Plan.md, E6 and "Building M5c-2, G2"): the gully term's steered
    // stripes. GullyOctaves octaves from HeightParams.StripeStartOctave each add phacelle-style stripes
    // at their own wavelength, running down the slope of everything coarser. These hold the identity
    // when off, the octaves counted by exponent, the polynomial sine and cosine, the stripes' direction,
    // each octave inside its bound, the slope ramp, the wet fade, and agreement across a cube edge.
    public class GullyStripeTests
    {
        // Earth's detail as EarthStress runs it, G1 included, but without the stripes, which these tests
        // apply themselves.
        static HeightParams Earth => EarthScaleTests.SpectrumParams
            .WithGullies(EarthScaleTests.GullyDamping, EarthScaleTests.GullyStartWavelength, EarthScaleTests.WetFloorDamping)
            .WithBands(150000.0, 5000.0).WithContinentalCutoff(1000000.0, 0f);

        static HeightParams Striped(in HeightParams p, float amplitude = 0.6f, float wetFade = 0f)
            => p.WithSteeredGullies(amplitude, 3000.0, 5, 0.2f, wetFade);

        static double3 RandomPoint(ref Unity.Mathematics.Random rng)
        {
            var s = EarthScaleTests.Earth;
            return SurfaceMath.SurfacePoint(s, SurfaceMath.BuildRoots(s)[rng.NextInt(0, 6)], rng.NextDouble(), rng.NextDouble());
        }

        // A mountain belt's bands: the mid band up to three times, the fine band at the biomes' 0.9.
        static MacroSample Belt(ref Unity.Mathematics.Random rng)
            => new MacroSample { BandGain = new float3(0f, rng.NextFloat(0f, 2f), -0.1f) };

        // The polynomial pair is sin(2 pi x) and cos(2 pi x) to 1e-10, at any x, and exact at the
        // quarter turns, where the quadrant rotation alone sets it.
        [Test]
        public void SinCos2PiMatchesTheLibrary()
        {
            var    rng   = new Unity.Mathematics.Random(0x51Cu);
            double worst = 0.0;
            for (int k = 0; k < 100000; k++)
            {
                double x = rng.NextDouble(-40.0, 40.0);
                LatticeNoise.SinCos2Pi(x, out double s, out double c);
                worst = math.max(worst, math.max(math.abs(s - System.Math.Sin(2.0 * System.Math.PI * x)),
                                                 math.abs(c - System.Math.Cos(2.0 * System.Math.PI * x))));
            }
            TestContext.WriteLine($"worst error over 100,000 points: {worst:E2}");
            Assert.Less(worst, 1e-10, "the polynomial sine and cosine");

            double[] sin = { 0, 1, 0, -1 }, cos = { 1, 0, -1, 0 };
            for (int q = -8; q <= 8; q++)
            {
                LatticeNoise.SinCos2Pi(q * 0.25, out double s, out double c);
                Assert.AreEqual(sin[(q % 4 + 4) % 4], s, 0.0, $"sin at {q} quarter turns");
                Assert.AreEqual(cos[(q % 4 + 4) % 4], c, 0.0, $"cos at {q} quarter turns");
            }
        }

        // Off is off: amplitude 0 leaves the stripes unset and the height G1's to the bit, and the
        // striped sum is G1's to the bit with amplitude 0 or with no octave in its range.
        [Test]
        public void StripesOffKeepTheBits()
        {
            var p   = Earth;
            var off = p.WithSteeredGullies(0f, 3000.0, 5, 0.2f, 2f);
            Assert.IsFalse(off.HasStripes, "amplitude 0 turned the stripes on");
            Assert.AreEqual(0f, off.WetGullyFade, "amplitude 0 kept a wet fade");
            Assert.AreEqual(p.FirstGullyOctave, off.FirstGullyOctave, "amplitude 0 moved the first gully octave");

            var rng = new Unity.Mathematics.Random(0x0FFu);
            for (int k = 0; k < 200; k++)
            {
                double3 point = RandomPoint(ref rng);
                var     macro = new MacroSample { BaseHeight = 123.0, BandGain = rng.NextFloat3(-0.5f, 2f), Wetness = 0.6f };
                int     oct   = p.MaxOctave(rng.NextInt(0, EarthScaleTests.MaxDepth + 1));
                Assert.AreEqual(math.asuint(TerrainHeightFunction.Height(point, oct, macro, p)),
                                math.asuint(TerrainHeightFunction.Height(point, oct, macro, off)),
                                $"amplitude 0 changed the height at {point}");

                double3 n  = point / p.OctaveWavelength0;
                double  sc = p.HeightScale / p.OctaveWavelength0;
                double3 up = p.SurfaceUp(point);
                for (int c = 1; c <= p.OctaveCount; c++)
                {
                    double g1 = LatticeNoise.Fbm(n, c, p.Persistence, p.Lacunarity, p.Seed, macro.BandGain, p.LowBandEnd,
                                                 p.MidBandEnd, p.FinePersistence, p.CrossoverOctave, p.FirstOctave,
                                                 p.CoarseGain, p.GullyStartOctave, 8.0, sc, up);
                    double none = LatticeNoise.Fbm(n, c, p.Persistence, p.Lacunarity, p.Seed, macro.BandGain, p.LowBandEnd,
                                                   p.MidBandEnd, p.FinePersistence, p.CrossoverOctave, p.FirstOctave,
                                                   p.CoarseGain, p.GullyStartOctave, 8.0, sc, up, 0, c, 0.0, 0.04);
                    double past = LatticeNoise.Fbm(n, c, p.Persistence, p.Lacunarity, p.Seed, macro.BandGain, p.LowBandEnd,
                                                   p.MidBandEnd, p.FinePersistence, p.CrossoverOctave, p.FirstOctave,
                                                   p.CoarseGain, p.GullyStartOctave, 8.0, sc, up, c, c + 5, 0.6, 0.04);
                    Assert.AreEqual(math.asulong(g1), math.asulong(none), $"{c} octaves: the striped sum at amplitude 0 is not G1's");
                    Assert.AreEqual(math.asulong(g1), math.asulong(past), $"{c} octaves: the striped sum with nothing in range is not G1's");
                }
            }
        }

        // The first striped octave is counted as G1's start is, inclusive at an exact wavelength, and
        // the range runs GullyOctaves on, clamped to the octaves there are.
        [Test]
        public void StripeOctavesCountByExponent()
        {
            var    p  = Earth;
            double l3 = p.OctaveWavelength0 / 8.0;
            Assert.AreEqual(3, p.WithSteeredGullies(1f, l3, 4, 0.2f, 0f).StripeStartOctave, "octave 3's wavelength exactly");
            Assert.AreEqual(3, p.WithSteeredGullies(1f, l3 * 1.01, 4, 0.2f, 0f).StripeStartOctave, "just above octave 3's wavelength");
            Assert.AreEqual(4, p.WithSteeredGullies(1f, l3 * 0.99, 4, 0.2f, 0f).StripeStartOctave, "just below octave 3's wavelength");
            Assert.AreEqual(7, p.WithSteeredGullies(1f, l3, 4, 0.2f, 0f).StripeEndOctave, "four octaves from 3");
            Assert.AreEqual(p.OctaveCount, p.WithSteeredGullies(1f, 1e-3, 4, 0.2f, 0f).StripeEndOctave, "past the last octave");

            var earth = Striped(Earth);
            Assert.AreEqual(12, earth.StripeStartOctave, "EarthStress: 3 km starts at octave 12, 2.5 km");
            Assert.AreEqual(17, earth.StripeEndOctave, "EarthStress: five octaves, to 156 m");
            Assert.AreEqual(math.min(earth.GullyStartOctave, earth.StripeStartOctave), earth.FirstGullyOctave);

            Assert.Throws<System.InvalidOperationException>(() => default(HeightParams).WithSteeredGullies(1f, 1000.0, 4, 0.2f, 0f));
            Assert.Throws<System.ArgumentOutOfRangeException>(() => p.WithSteeredGullies(-1f, 1000.0, 4, 0.2f, 0f), "negative amplitude");
            Assert.Throws<System.ArgumentOutOfRangeException>(() => p.WithSteeredGullies(float.NaN, 1000.0, 4, 0.2f, 0f), "NaN amplitude");
            Assert.Throws<System.ArgumentOutOfRangeException>(() => p.WithSteeredGullies(1f, 0.0, 4, 0.2f, 0f), "no wavelength");
            Assert.Throws<System.ArgumentOutOfRangeException>(() => p.WithSteeredGullies(1f, 1000.0, 0, 0.2f, 0f), "no octaves");
            Assert.Throws<System.ArgumentOutOfRangeException>(() => p.WithSteeredGullies(1f, 1000.0, 4, 0f, 0f), "a zero slope");
            Assert.Throws<System.ArgumentOutOfRangeException>(() => p.WithSteeredGullies(1f, 1000.0, 4, 0.2f, -1f), "negative wet fade");
        }

        // The stripes run down the slope: each corner's phase advances along s alone, so across s the
        // pattern changes fast and along the slope only as the blend's weights do. The derivative the
        // sum steers by is along s, and is the phase's: it agrees with the pattern's own rate along s
        // wherever the corners agree, which is most of the area.
        [Test]
        public void StripesRunDownTheSlope()
        {
            var    rng = new Unity.Mathematics.Random(0x57Eu);
            double across = 0.0, along = 0.0, agree = 0.0, total = 0.0, steepest = 0.0;
            const double h = 1e-5;
            for (int k = 0; k < 4000; k++)
            {
                double3 q = rng.NextDouble3(-1000.0, 1000.0);
                double3 s = math.normalize(rng.NextDouble3(-1.0, 1.0));
                double3 d = math.normalize(math.cross(s, rng.NextDouble3(-1.0, 1.0)));
                double  v = LatticeNoise.Stripes(q, s, 7u, out double3 der);
                Assert.Less(math.abs(v), 1.0, "a stripe outside (-1, 1)");
                Assert.Less(math.length(math.cross(der, s)), 1e-12 * (1.0 + math.length(der)), "the derivative is not along s");

                double ds = (LatticeNoise.Stripes(q + h * s, s, 7u, out _) - LatticeNoise.Stripes(q - h * s, s, 7u, out _)) / (2 * h);
                double dd = (LatticeNoise.Stripes(q + h * d, s, 7u, out _) - LatticeNoise.Stripes(q - h * d, s, 7u, out _)) / (2 * h);
                steepest = math.max(steepest, math.max(math.abs(ds), math.abs(dd)));
                across += math.abs(ds);
                along  += math.abs(dd);
                total  += 1.0;
                if (math.abs(math.dot(der, s) - ds) < 0.25 * math.max(1.0, math.abs(ds))) agree += 1.0;
            }
            TestContext.WriteLine($"mean rate across the slope {across / total:F3}, along it {along / total:F3}; " +
                                  $"derivative agrees at {agree / total:P1}; steepest {steepest:F2}");
            // No spikes where the corners' phases cancel: the soft normalisation keeps the steepest rate
            // near a full-contrast stripe's 2 pi / sqrt 2: 4.6 measured. A fade constant of 1e-2 there
            // measured 14.1 on these samples, and made slopes of 12 on Earth's belts
            // (LatticeNoise.StripeFadeMagnitude2).
            Assert.Less(steepest, 6.0, "the stripes spike where their corners' phases cancel");
            Assert.Greater(across, 3.0 * along, "the stripes do not run down the slope");
            Assert.Greater(agree / total, 0.6, "the steering derivative is not the stripes' rate across the slope");
        }

        // Each octave adds at most its own noise bound and the stripes' share of it, so the height stays
        // inside MaxAbsHeight, which grows by exactly the stripes' share of their octaves; and the
        // stripes really add relief in the belts.
        [Test]
        public void StripesKeepTheBound()
        {
            var p = Earth;
            var g = Striped(p);
            double plain = TerrainHeightFunction.MaxAbsHeight(p, MacroParams.Disabled);
            double bound = TerrainHeightFunction.MaxAbsHeight(g, MacroParams.Disabled);
            double share = 0.0;
            for (int k = g.StripeStartOctave; k < g.StripeEndOctave; k++) share += g.OctaveAmplitude(k);
            Assert.AreEqual(plain + g.HeightScale * g.GullyAmplitude * share, bound, 1e-9 * bound,
                            "the bound does not grow by the stripes' share");

            var    rng  = new Unity.Mathematics.Random(0xB0B0u);
            double diff = 0.0;
            for (int k = 0; k < 1000; k++)
            {
                double3 point = RandomPoint(ref rng);
                var     macro = Belt(ref rng);
                int     top   = g.OctaveCount - 1;
                Assert.LessOrEqual(math.abs(TerrainHeightFunction.Height(point, top, macro, g)), bound, $"{point} leaves the bound");

                for (int o = g.StripeStartOctave; o <= g.StripeEndOctave; o++)
                {
                    double step  = TerrainHeightFunction.Height(point, o, macro, g) - TerrainHeightFunction.Height(point, o - 1, macro, g);
                    float  gain  = o < g.LowBandEnd ? macro.BandGain.x : o < g.MidBandEnd ? macro.BandGain.y : macro.BandGain.z;
                    double limit = g.HeightScale * g.OctaveAmplitude(o) * math.abs(1.0 + gain)
                                 * (o < g.StripeEndOctave ? 1.0 + g.GullyAmplitude : 1.0);
                    Assert.LessOrEqual(math.abs(step), limit + 1e-2, $"octave {o} at {point} adds more than its bound");
                }

                double a = TerrainHeightFunction.Height(point, top, macro, g) - TerrainHeightFunction.Height(point, top, macro, p);
                diff += a * a;
            }
            TestContext.WriteLine($"rms the stripes change the height by: {math.sqrt(diff / 1000):F2} m");
            Assert.Greater(math.sqrt(diff / 1000), 5.0, "the stripes barely change the terrain");
        }

        // The ramp takes the stripes to nothing on the flat: on a plane of almost no relief they move the
        // height by a tiny share of what they can add, and on the same plane at real relief by far more.
        [Test]
        public void StripesNeedASlope()
        {
            var s     = SurfaceDef.PlaneGrid(20000.0, 2, 2);
            var roots = SurfaceMath.BuildRoots(s);
            double Rms(float heightScale)
            {
                var p   = HeightParams.Create(s, 33, 0.0, 16, heightScale, 0.6f, 2f, 9u);
                var g   = p.WithSteeredGullies(0.6f, p.OctaveWavelength0 / 64.0, 5, 0.2f, 0f);
                var rng = new Unity.Mathematics.Random(0xF1A7u);
                double sum = 0.0;
                for (int k = 0; k < 500; k++)
                {
                    double3 point = SurfaceMath.SurfacePoint(s, roots[rng.NextInt(0, 4)], rng.NextDouble(), rng.NextDouble());
                    double  d     = TerrainHeightFunction.Height(point, 15, MacroSample.Zero, g)
                                  - TerrainHeightFunction.Height(point, 15, MacroSample.Zero, p);
                    sum += d * d;
                }
                return math.sqrt(sum / 500) / heightScale;
            }
            double flat = Rms(1f), steep = Rms(4000f);
            TestContext.WriteLine($"stripes' rms per metre of HeightScale: flat {flat:E2}, steep {steep:E2}");
            Assert.Less(flat, 0.01 * steep, "the stripes do not fade out on the flat");
        }

        // The wet fade divides the stripes' amplitude by 1 + WetGullyFade x wetness, a macro value, and
        // TerrainHeightFunction.Macro reads the wetness whenever the band limit reaches the stripes and
        // the fade is on, damping or no damping.
        [Test]
        public void WetFadeDividesTheStripes()
        {
            var p   = EarthScaleTests.SpectrumParams.WithBands(150000.0, 5000.0).WithContinentalCutoff(1000000.0, 0f);
            var wet = Striped(p, 0.6f, 2f);
            Assert.IsFalse(wet.HasGullies, "no damping here");
            Assert.IsTrue(wet.ReadsWetness(wet.StripeStartOctave), "the fade reads wetness at the first striped octave");
            Assert.IsFalse(wet.ReadsWetness(wet.StripeStartOctave - 1), "the fade reads wetness short of the stripes");
            Assert.IsFalse(Striped(p).ReadsWetness(p.OctaveCount - 1), "wetness read with the fade off");

            var rng = new Unity.Mathematics.Random(0xFADEu);
            int oct = wet.OctaveCount - 1;
            for (int k = 0; k < 200; k++)
            {
                double3 point = RandomPoint(ref rng);
                var     macro = Belt(ref rng);
                float   w     = rng.NextFloat(0f, 1f);
                macro.Wetness = w;
                var faded = Striped(p, 0.6f / (1f + 2f * w), 0f);
                var dry   = macro; dry.Wetness = 0f;
                Assert.AreEqual(TerrainHeightFunction.Height(point, oct, dry, faded),
                                TerrainHeightFunction.Height(point, oct, macro, wet), 1e-3,
                                $"the wet fade at {point}, wetness {w}");
                Assert.AreEqual(math.asuint(TerrainHeightFunction.Height(point, wet.StripeStartOctave - 1, dry, wet)),
                                math.asuint(TerrainHeightFunction.Height(point, wet.StripeStartOctave - 1, macro, wet)),
                                "wetness moved the height short of the stripes");
            }
        }

        // Across a cube edge the faces' points differ by about a nanometre, and the stripes, steered by
        // the point's own slope and up, keep the heights as close as the positions.
        [Test]
        public void StripesAgreeAcrossCubeEdges()
        {
            var    s     = EarthScaleTests.Earth;
            var    roots = SurfaceMath.BuildRoots(s);
            var    p     = Striped(Earth);
            int    oct   = p.OctaveCount - 1;
            var    belt  = new MacroSample { BandGain = new float3(0f, 2f, -0.1f) };
            double worst = 0.0;

            for (int face = 0; face < 6; face++)
            for (int e = 0; e < 4; e++)
            {
                var edge = (Edge)e;
                var link = SurfaceMath.CubeEdgeLink(face, edge);
                for (int k = 1; k < 32; k++)
                {
                    double t = k / 32.0;
                    EdgeUV(edge, t, out double u, out double v);
                    EdgeUV(link.Edge, link.Reversed ? 1.0 - t : t, out double un, out double vn);
                    double3 a = SurfaceMath.SurfacePoint(s, roots[face], u, v);
                    double3 b = SurfaceMath.SurfacePoint(s, roots[link.Face], un, vn);
                    worst = math.max(worst, math.abs(TerrainHeightFunction.Height(a, oct, belt, p)
                                                   - TerrainHeightFunction.Height(b, oct, belt, p)));
                }
            }
            TestContext.WriteLine($"worst height disagreement across a cube edge with stripes: {worst:E3} m");
            Assert.Less(worst, 1e-3, "the stripes disagree across a cube edge");
        }

        static void EdgeUV(Edge e, double t, out double u, out double v)
        {
            switch (e)
            {
                case Edge.South: u = t;   v = 0.0; return;
                case Edge.East:  u = 1.0; v = t;   return;
                case Edge.North: u = t;   v = 1.0; return;
                default:         u = 0.0; v = t;   return;
            }
        }
    }
}
