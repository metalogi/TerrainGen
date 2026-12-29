using System;
using NUnit.Framework;
using Unity.Mathematics;
using Sonoma.Core.Generation;
using Sonoma.Core.Surface;

namespace Sonoma.Tests
{
    // Biomes from climate (C4), the per-band amplitude they and ruggedness set (C7), and the
    // climate's packing into the vertex (M7, C1). UnityEngine-free, so it runs in the harness.
    public class BiomeTests
    {
        static MacroParams Table(int sharpness = 2, float ruggedMin = 0f, float ruggedMax = 0f,
                                 params BiomeConfig[] biomes)
        {
            var s  = SurfaceDef.CubeSphere(6371000.0);
            var hp = HeightParams.Create(s, 33, 0.0, 20, 1000f, 0.5f, 2f, 42u);
            return MacroParams.Create(s, hp, new MacroConfig
            {
                LevelCount = 1, Persistence = 0.5f, Biomes = biomes, BiomeSharpness = sharpness,
                TemperatureScale = MacroTests.TemperatureScale, MoistureScale = MacroTests.MoistureScale,
                RuggednessGainMin = ruggedMin, RuggednessGainMax = ruggedMax,
            });
        }

        // The shipped table, in MacroTests.BiomeTable; here only its climates matter.
        static MacroParams Shipped(int sharpness = 2) => Table(sharpness, 0f, 0f, MacroTests.BiomeConfigs);

        static MacroSample Climate(float t, float m, float rugged = 0.5f)
            => new MacroSample { Temperature = t, Moisture = m, Ruggedness = rugged };

        // C4: the weights are a partition of unity -- non-negative, summing to one within float
        // rounding -- everywhere, far outside every biome's centre included, and continuous: a
        // small step in climate moves them by a bounded amount. A nearest-biome rule, or a kernel
        // with finite support and a fallback, fails the second half with a jump of 1 at a border.
        [Test]
        public void BiomeWeightsArePartitionOfUnityAndContinuous()
        {
            foreach (int sharpness in new[] { 1, 2, 4 })
            {
                var p = Shipped(sharpness);
                const float StepT = 0.01f, StepM = 0.0005f;   // a hundredth of a degree; 0.05% moisture
                double worstSum = 0.0, worstStep = 0.0;

                for (float t = -80f; t <= 80f; t += 0.97f)
                for (float m = -0.5f; m <= 1.5f; m += 0.031f)
                {
                    var w = Biomes.Classify(Climate(t, m), p);
                    Assert.IsTrue(math.all(w.Low >= 0f) && math.all(w.High >= 0f),
                        $"sharpness {sharpness} at ({t}, {m}): a negative weight {w.Low}, {w.High}");
                    worstSum = math.max(worstSum, math.abs(w.Sum - 1.0));

                    worstStep = math.max(worstStep, Largest(Biomes.Classify(Climate(t + StepT, m), p), w));
                    worstStep = math.max(worstStep, Largest(Biomes.Classify(Climate(t, m + StepM), p), w));
                }

                Assert.Less(worstSum, 1e-5, $"sharpness {sharpness}: the weights do not sum to one");
                // The steepest the weights get is where two biomes swap places as the nearest,
                // about 2 x sharpness / sqrt(DistanceFloor) per unit of normalised climate. These
                // steps are 6.7e-4 and 2e-3 of a unit, so the bound is generous and a jump is not.
                Assert.Less(worstStep, 0.05, $"sharpness {sharpness}: the weights jump by {worstStep} " +
                                             "for a small step in climate");
            }

            // Exactly on a biome's centre it takes nearly all the weight, and finitely.
            var shipped = Shipped();
            for (int b = 0; b < MacroTests.BiomeConfigs.Length; b++)
            {
                var c = MacroTests.BiomeConfigs[b];
                Assert.Greater(Biomes.Classify(Climate(c.Temperature, c.Moisture), shipped)[b], 0.99f,
                    $"biome {b} on its own centre");
            }
        }

        static float Largest(in BiomeWeights a, in BiomeWeights b)
            => math.max(math.cmax(math.abs(a.Low - b.Low)), math.cmax(math.abs(a.High - b.High)));

        // M7b: a table of four or fewer classifies to the bits it did when four was the most there
        // were, so going to eight slots moved no height by itself. Against a frozen copy of M5b's
        // classifier. Nothing shipped has four any more, so the four are M5b's own.
        [Test]
        public void FourBiomesKeepTheirBits()
        {
            var all = new[]
            {
                new BiomeConfig { Temperature = 15f, Moisture = 0.55f }, new BiomeConfig { Temperature = 27f, Moisture = 0.15f },
                new BiomeConfig { Temperature = -8f, Moisture = 0.40f }, new BiomeConfig { Temperature = 24f, Moisture = 0.85f },
            };
            var rng = new Unity.Mathematics.Random(77u);
            for (int count = 1; count <= 4; count++)
            foreach (int sharpness in new[] { 1, 2, 5 })
            {
                var some = new BiomeConfig[count];
                Array.Copy(all, some, count);
                var p = Table(sharpness, 0f, 0f, some);
                for (int k = 0; k < 2000; k++)
                {
                    float  t = rng.NextFloat(-60f, 60f), m = rng.NextFloat(-0.5f, 1.5f);
                    float4 was = FrozenClassify(t, m, p);
                    var    now = Biomes.Classify(t, m, p);
                    Assert.IsTrue(math.all(math.asuint(was) == math.asuint(now.Low)),
                        $"{count} biomes, sharpness {sharpness}, at ({t}, {m}): {now.Low}, was {was}");
                    Assert.IsTrue(math.all(now.High == 0f), $"{count} biomes: weight {now.High} in an empty slot");
                }
            }
        }

        // M5b's Biomes.Classify, as it stood. Do not tidy.
        static float4 FrozenClassify(float temperature, float moisture, in MacroParams p)
        {
            double4 dt = (temperature - (double4)p.BiomeTemperature.c0) * p.InverseTemperatureScale;
            double4 dm = (moisture    - (double4)p.BiomeMoisture.c0)    * p.InverseMoistureScale;
            double4 d2 = dt * dt + dm * dm + 1e-4f;

            bool4  used    = new int4(0, 1, 2, 3) < p.BiomeCount;
            double nearest = math.cmin(math.select(double.MaxValue, d2, used));
            double4 ratio  = math.select(0.0, nearest / d2, used);

            double4 w = ratio;
            for (int k = 1; k < p.BiomeSharpness; k++) w *= ratio;
            return (float4)(w / math.csum(w));
        }

        // The shipped table at its shipped scales puts climates where they belong: deep cold is ice and
        // cold is ice or tundra however wet, hot and dry is desert, hot and wet is rainforest, and
        // between them wetness makes forest of what is grass where it is dry.
        //
        // The cold half is the one that went wrong. In M5b's table of four, at a moisture scale of
        // 0.25 the whole 0..1 moisture range was four units of climate distance, as much as 60
        // degrees, so cold, wet ground at -10 C and moisture 1 sat as near rainforest (24 C, 0.85) as
        // tundra (-8 C, 0.4), and a planet whose south polar region came out wet drew it as rainforest
        // while the dry north was tundra. At 0.5, moisture spans two units and temperature dominates
        // the extremes; and the two cold biomes sit at the middle of the moisture range.
        [Test]
        public void ShippedBiomesFollowClimate()
        {
            var p = Shipped();
            int Ice = Slot("Ice"), Tundra = Slot("Tundra"), Desert = Slot("Desert"), Rainforest = Slot("Rainforest");

            void Expect(int biome, float t, float m, string why, int or = -1)
            {
                var w = Biomes.Classify(Climate(t, m), p);
                Assert.Greater(w[biome] + (or >= 0 ? w[or] : 0f), 0.6f, $"{why}: at {t} C, moisture {m}, weights {w.Low}, {w.High}");
            }

            for (float m = 0f; m <= 1.001f; m += 0.1f)
            {
                for (float t = -60f; t <= -25f; t += 5f) Assert.AreEqual(Ice, Biomes.Classify(Climate(t, m), p).Largest, $"{t} C, {m}");
                for (float t = -60f; t <= -12f; t += 4f) Expect(Ice, t, m, "cold is ice or tundra at any moisture", Tundra);
            }

            for (float m = 0f; m <= 0.2001f; m += 0.1f)
            for (float t = 28f; t <= 40f; t += 4f)
                Expect(Desert, t, m, "hot and dry is desert");

            for (float m = 0.8f; m <= 1.001f; m += 0.1f)
            for (float t = 22f; t <= 40f; t += 6f)
                Expect(Rainforest, t, m, "hot and wet is rainforest");

            Expect(Slot("Grassland"),       14f, 0.30f, "temperate and dry is grassland");
            Expect(Slot("TemperateForest"), 14f, 0.75f, "temperate and wet is forest");
            Expect(Slot("Boreal"),           3f, 0.65f, "cool and wet is boreal forest");
            Expect(Slot("Savanna"),         25f, 0.50f, "hot and between is savanna");
        }

        static int Slot(string name)
        {
            int slot = Array.FindIndex(MacroTests.BiomeTable, b => b.Asset.EndsWith("/" + name + ".asset"));
            Assert.GreaterOrEqual(slot, 0, $"no biome asset named {name} in the shipped table");
            return slot;
        }

        // No biomes: no weights, and every band gain exactly zero -- the M5a height to the bit.
        // Biomes whose amplitudes are all one, and a ruggedness range of 1..1: the same.
        [Test]
        public void BandGainIsTheIdentityByDefault()
        {
            var none = Table();
            Assert.AreEqual(0f, Biomes.Classify(Climate(20f, 0.5f), none).Sum);
            var m = Biomes.Modulate(Climate(20f, 0.5f, 0.9f), none);
            Assert.IsTrue(math.all(m.BandGain == 0f), $"no biomes: gain {m.BandGain}");

            var flat = Table(2, 0f, 0f, new BiomeConfig { Temperature = 0f, Moisture = 0f },
                                        new BiomeConfig { Temperature = 30f, Moisture = 1f });
            for (float t = -20f; t <= 40f; t += 7f)
            {
                var g = Biomes.Modulate(Climate(t, 0.4f, 0.7f), flat).BandGain;
                Assert.IsTrue(math.all(g == 0f), $"unit amplitudes at {t} degrees: gain {g}");
            }

            Assert.IsTrue(math.all(MacroSample.Zero.BandGain == 0f));
            Assert.AreEqual(1f, none.MaxAmplitude);
        }

        // C7: one biome's weight carries its gains; ruggedness scales only the mid band, the
        // mountain band, from RuggednessGainMin at 0 to RuggednessGainMax at 1, and leaves the low
        // and high bands to the biomes; MaxBandAmplitude is each band's largest amplitude anywhere.
        [Test]
        public void BandGainBlendsBiomesAndRuggedness()
        {
            var a = new BiomeConfig { Temperature = 0f,  Moisture = 0f, Gain = new float3(-0.5f, 0.5f, 1f) };
            var b = new BiomeConfig { Temperature = 30f, Moisture = 1f, Gain = new float3(0.5f, -0.5f, 0f) };
            var p = Table(2, -0.5f, 1f, a, b);

            float3 G(float4 w, float rugged) => Biomes.BandGain(new BiomeWeights(w), rugged, p);
            float3 only = new float3(0.5f, 1.5f, 2f);                  // a's amplitudes
            Assert.AreEqual(only.x - 1f, G(new float4(1, 0, 0, 0), 0.5f).x, 1e-6, "low band ignores ruggedness");
            Assert.AreEqual(only.y * 0.5f - 1f, G(new float4(1, 0, 0, 0), 0f).y, 1e-6, "mid at no ruggedness");
            Assert.AreEqual(only.y * 1.25f - 1f, G(new float4(1, 0, 0, 0), 0.5f).y, 1e-6, "mid at half ruggedness");
            Assert.AreEqual(only.y * 2f - 1f, G(new float4(1, 0, 0, 0), 1f).y, 1e-6, "mid at full ruggedness");
            Assert.AreEqual(only.z - 1f, G(new float4(1, 0, 0, 0), 0f).z, 1e-6, "high band ignores ruggedness");
            Assert.AreEqual(only.z - 1f, G(new float4(1, 0, 0, 0), 1f).z, 1e-6, "high band ignores ruggedness");

            float3 half = G(new float4(0.5f, 0.5f, 0, 0), 0.5f);
            Assert.AreEqual(0f, half.x, 1e-6, "an even blend of -0.5 and 0.5");

            // Each band's largest: b's low band, a's mid band at full ruggedness (1.5 x 2), a's
            // high band.
            Assert.AreEqual(new float3(1.5f, 3f, 2f), p.MaxBandAmplitude);
            Assert.AreEqual(3f, p.MaxAmplitude, 1e-6);
        }

        // C1: the climate as the vertex carries it. Each half is within half a 16-bit step, the high
        // byte comes first, what is off the range is clamped to it, and the weights the packed climate
        // gives are the climate's own to well under a colour byte.
        [Test]
        public void ClimatePacksIntoFourBytes()
        {
            var p   = Shipped();
            var rng = new Unity.Mathematics.Random(31u);
            const float StepT = Biomes.TemperatureSpan / 65535f, StepM = 1f / 65535f;
            float worst = 0f;
            for (int k = 0; k < 5000; k++)
            {
                float  t = rng.NextFloat(-90f, 60f), m = rng.NextFloat(0f, 1f);
                float2 back = Biomes.UnpackClimate(Biomes.PackClimate(t, m));
                Assert.AreEqual(t, back.x, 0.5f * StepT + 2e-5f, $"temperature of ({t}, {m})");
                Assert.AreEqual(m, back.y, 0.5f * StepM + 1e-7f, $"moisture of ({t}, {m})");
                worst = math.max(worst, Largest(Biomes.Classify(t, m, p), Biomes.Classify(back.x, back.y, p)));
            }
            Assert.Less(worst, 0.5f / 255f, "packing moves a biome weight by a visible step");

            Assert.AreEqual(0x00000000u, Biomes.PackClimate(Biomes.TemperatureMin, 0f));
            Assert.AreEqual(0x0000FFFFu, Biomes.PackClimate(Biomes.TemperatureMin + Biomes.TemperatureSpan, 0f));
            Assert.AreEqual(0xFFFF0000u, Biomes.PackClimate(Biomes.TemperatureMin, 1f));
            Assert.AreEqual(0x00000001u, Biomes.PackClimate(Biomes.TemperatureMin + 256f * StepT, 0f), "the high byte is first");
            Assert.AreEqual(0x0000FFFFu, Biomes.PackClimate(500f, -1f), "off the range is clamped");
            Assert.AreEqual(0xFFFF0000u, Biomes.PackClimate(-500f, 2f), "off the range is clamped");
        }

        // C2: with no erosion and no detail the temperature at the ground is the macro layer's to the
        // bit; a mountain the detail raises is colder by the lapse rate; ground under zero is not
        // warmer for its depth; and erosion's cut warms what it lowered, because the generator cooled
        // by the height before it.
        [Test]
        public void LocalTemperatureFollowsTheGroundDrawn()
        {
            var p = Shipped();
            p.LapseRate = 6.5f / 1000f;
            var m = new MacroSample { Temperature = 11.3f, BaseHeight = 1234.5 };

            Assert.AreEqual(m.Temperature, Biomes.LocalTemperature(m, 1234.5f, p), "the base height itself");
            Assert.AreEqual(m.Temperature - 6.5f, Biomes.LocalTemperature(m, 2234.5f, p), 1e-4f, "a kilometre up");

            float shore = Biomes.LocalTemperature(m, 0f, p);
            Assert.AreEqual(m.Temperature + 6.5f * 1.2345f, shore, 1e-4f, "a valley down to zero");
            Assert.AreEqual(shore, Biomes.LocalTemperature(m, -3000f, p), "the sea floor is no warmer than the shore");

            m.Correction = -500f;   // 500 m cut out of a base height of 1,734.5
            Assert.AreEqual(m.Temperature + 6.5f * 0.5f, Biomes.LocalTemperature(m, 1234.5f, p), 1e-4f, "an eroded valley");
        }

        // C5: the band-gain sum with zero gains is the original sum to the bit, and with gains it
        // scales each octave by its band's amplitude and stays a strict prefix of itself.
        [Test]
        public void FbmBandGainsScaleTheirOctaves()
        {
            var rng = new Unity.Mathematics.Random(5u);
            const int Octaves = 12, Low = 3, Mid = 7;
            var gain = new float3(-0.5f, 0.75f, 2f);

            for (int k = 0; k < 300; k++)
            {
                double3 p = rng.NextDouble3(-1000.0, 1000.0);
                double original = LatticeNoise.Fbm(p, Octaves, 0.5f, 2f, 42u);
                double zero     = LatticeNoise.Fbm(p, Octaves, 0.5f, 2f, 42u, float3.zero, Low, Mid);
                Assert.AreEqual(math.asulong(original), math.asulong(zero), $"zero gains at {p}");

                // Octave by octave: each one's contribution is its band's amplitude times the
                // original's, so the difference between successive prefixes says which band it is in.
                for (int n = 1; n <= Octaves; n++)
                {
                    int    o        = n - 1;
                    double plain    = LatticeNoise.Fbm(p, n, 0.5f, 2f, 42u) - LatticeNoise.Fbm(p, n - 1, 0.5f, 2f, 42u);
                    double scaled   = LatticeNoise.Fbm(p, n, 0.5f, 2f, 42u, gain, Low, Mid)
                                    - LatticeNoise.Fbm(p, n - 1, 0.5f, 2f, 42u, gain, Low, Mid);
                    double amp      = 1.0 + (o < Low ? gain.x : o < Mid ? gain.y : gain.z);
                    Assert.AreEqual(amp * plain, scaled, 1e-12 * math.max(1.0, math.abs(plain)),
                        $"octave {o} at {p}");
                }
            }
        }

        // The band edges are wavelengths, turned into octave counts by the exponent, as K0 is:
        // on Earth 50 km and 500 m end the low band after octave 7 (81 km) and the mid band after
        // octave 14 (635 m). An edge exactly on an octave's wavelength keeps that octave in the
        // band above it, which a library log2 returning just under the integer would not.
        [Test]
        public void BandEdgesFallByExponent()
        {
            var earth = EarthScaleTests.Params(EarthScaleTests.OctaveCount).WithBands(50000.0, 500.0);
            Assert.AreEqual(8,  earth.LowBandEnd);
            Assert.AreEqual(15, earth.MidBandEnd);

            var p     = EarthScaleTests.Params(EarthScaleTests.OctaveCount);
            var exact = p.WithBands(p.OctaveWavelength0 / 8.0, p.OctaveWavelength0 / 1024.0);
            Assert.AreEqual(4,  exact.LowBandEnd, "octave 3's wavelength is exactly the edge");
            Assert.AreEqual(11, exact.MidBandEnd, "octave 10's wavelength is exactly the edge");

            // Above octave 0, and below the last: clamped to the octaves there are.
            var wide = p.WithBands(p.OctaveWavelength0 * 4.0, 1e-9);
            Assert.AreEqual(0, wide.LowBandEnd);
            Assert.AreEqual(EarthScaleTests.OctaveCount, wide.MidBandEnd);

            Assert.Throws<ArgumentOutOfRangeException>(() => p.WithBands(500.0, 50000.0), "edges reversed");
            Assert.Throws<ArgumentOutOfRangeException>(() => p.WithBands(500.0, 0.0), "zero edge");
            Assert.AreEqual(0, p.LowBandEnd, "Create leaves every octave in the high band");
            Assert.AreEqual(0, p.MidBandEnd);
        }

        // Configuration is validated in MacroParams.Create.
        [Test]
        public void BiomeTablesAreValidated()
        {
            var one = new BiomeConfig { Temperature = 10f, Moisture = 0.5f };
            var nine = new BiomeConfig[Biomes.MaxBiomes + 1];
            Array.Fill(nine, one);
            Assert.Throws<ArgumentOutOfRangeException>(() => Table(2, 0f, 0f, nine), "nine biomes");
            Assert.Throws<ArgumentOutOfRangeException>(() => Table(0, 0f, 0f, one), "sharpness 0");
            Assert.Throws<ArgumentOutOfRangeException>(() => Table(2, 0.5f, -0.5f, one), "ruggedness range reversed");
            Assert.Throws<ArgumentOutOfRangeException>(() => Table(2, -2f, 0f, one), "negative ruggedness amplitude");
            var flatten = new BiomeConfig { Temperature = 10f, Gain = new float3(-1.5f, 0f, 0f) };
            Assert.Throws<ArgumentOutOfRangeException>(() => Table(2, 0f, 0f, flatten), "negative band amplitude");
            var eight = new BiomeConfig[Biomes.MaxBiomes];
            Array.Fill(eight, one);
            Assert.DoesNotThrow(() => Table(2, 0f, 0f, eight));
        }
    }
}
