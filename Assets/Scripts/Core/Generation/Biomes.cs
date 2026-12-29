using Unity.Mathematics;

namespace Sonoma.Core.Generation
{
    // Biomes from climate: which biomes a macro sample belongs to, and how much each band of the
    // detail noise is scaled there. Docs/M5_MacroLayer_Plan.md C4 and C7, and
    // Docs/M7_Content_Plan.md C1 and C2.
    //
    // Classified from the interpolated climate rather than read from the maps, because a
    // bicubic read of a categorical field is meaningless -- halfway between desert (2) and
    // tundra (4) it reads grassland (3). The weights are continuous in the climate everywhere:
    // inverse-square distance in a normalised (temperature, moisture) plane, raised to an
    // integer sharpness and normalised to sum to one. A nearest-biome rule, or any kernel with
    // finite support and a fallback, would draw a hard edge where the envelopes stop overlapping.
    //
    // Pure: the inputs are a macro sample that is bit-identical across a shared root-quad edge,
    // so the weights and gains are too, and two chunks sharing a vertex agree on its height and
    // its colour.
    //
    // Computed in double and narrowed to float once, at the end, because the float form was not
    // the same bits in Burst and in managed code. No transcendental function was involved, and
    // FloatMode.Strict changed nothing: on the narrow ring a quarter of the top-level nodes got
    // weights an ULP apart, which moved the eroded terrain (Tools > Sonoma > Compare Erosion
    // Builds, stage 2b, amendment 12 of the M5 plan). Every other float stage before the height
    // is computed in double and matched; this chain of float arithmetic was the first to part.
    public static class Biomes
    {
        // Eight since M7b. The vertex carries climate rather than weights (M7, C1), so this is only
        // the size of the tables here and in SonomaBiomes.hlsl.
        public const int MaxBiomes = 8;

        // Added to every squared climate distance, so a sample exactly on a biome's centre has
        // a finite weight and the weights stay continuous through it. In normalised units: at
        // the shipped scales, a hundredth of a degree and a ten-thousandth of moisture.
        public const float DistanceFloor = 1e-4f;

        // Weights of biomes 0..BiomeCount-1, summing to one; zero without biomes.
        public static BiomeWeights Classify(in MacroSample m, in MacroParams p)
            => Classify(m.Temperature, m.Moisture, p);

        // Taken relative to the nearest biome, (d_nearest^2 / d_b^2)^sharpness, so the largest
        // weight before normalising is exactly one and nothing overflows or underflows at any
        // sharpness. The ratio is continuous because the nearest distance is.
        //
        // The second four are summed after the first, so a table of four or fewer, whose second
        // half is exactly zero, keeps the bits it had when four was the most there were
        // (BiomeTests.FourBiomesKeepTheirBits).
        //
        // SonomaBiomes.hlsl repeats this per fragment, and BiomeShaderTests holds it to this.
        public static BiomeWeights Classify(float temperature, float moisture, in MacroParams p)
        {
            if (p.BiomeCount == 0) return default;

            double4 a = Distance2(temperature, moisture, p.BiomeTemperature.c0, p.BiomeMoisture.c0, p);
            double4 b = Distance2(temperature, moisture, p.BiomeTemperature.c1, p.BiomeMoisture.c1, p);

            bool4  ua      = new int4(0, 1, 2, 3) < p.BiomeCount;
            bool4  ub      = new int4(4, 5, 6, 7) < p.BiomeCount;
            double nearest = math.min(math.cmin(math.select(double.MaxValue, a, ua)),
                                      math.cmin(math.select(double.MaxValue, b, ub)));
            double4 ra = math.select(0.0, nearest / a, ua);
            double4 rb = math.select(0.0, nearest / b, ub);

            double4 wa = ra, wb = rb;
            for (int k = 1; k < p.BiomeSharpness; k++)
            {
                wa *= ra;
                wb *= rb;
            }
            double sum = math.csum(wa) + math.csum(wb);
            return new BiomeWeights((float4)(wa / sum), (float4)(wb / sum));
        }

        static double4 Distance2(float temperature, float moisture, float4 biomeTemperature, float4 biomeMoisture,
                                 in MacroParams p)
        {
            double4 dt = (temperature - (double4)biomeTemperature) * p.InverseTemperatureScale;
            double4 dm = (moisture    - (double4)biomeMoisture)    * p.InverseMoistureScale;
            return dt * dt + dm * dm + DistanceFloor;
        }

        // The detail noise's band gains here, relative to one (C5): the biomes' gains blended by
        // their weights, then the mid band scaled by ruggedness. The mid band is the mountain
        // band, a few kilometres to a hundred or two, and ruggedness is what makes belts of
        // mountains and plains between them. It leaves the low band, the continental shapes, to
        // climate alone. It leaves the high band alone too: the fine octaves spend the LOD
        // relief allowance far faster per metre of height than the mountain band does, so
        // scaling them with it priced the mountains out (the M5b mountain-belt amendment). With
        // no biomes and a ruggedness range of 0..0 every term is exactly zero, and the height is
        // the M5a height to the bit.
        public static float3 BandGain(in BiomeWeights weights, float ruggedness, in MacroParams p)
        {
            double3 amplitude = 1.0 + new double3(weights.Blend(p.BiomeLowGain),
                                                  weights.Blend(p.BiomeMidGain),
                                                  weights.Blend(p.BiomeHighGain));
            double rugged = 1.0 + math.lerp((double)p.RuggednessGainMin, p.RuggednessGainMax, math.saturate((double)ruggedness));
            amplitude.y *= rugged;
            return (float3)(amplitude - 1.0);
        }

        // Classifies a macro sample and folds its band gains into it: what the sample jobs and
        // TerrainHeightFunction.HeightAtPoint pass to the height function. By the macro
        // temperature, never the local one below: these gains scale the detail, so taking their
        // climate from the detail's own height would be circular (M7, C2).
        public static MacroSample Modulate(MacroSample m, in MacroParams p)
        {
            m.BandGain = BandGain(Classify(m, p), m.Ruggedness, p);
            return m;
        }

        // The temperature at the ground, which shading and cover take (M7, C2). The macro layer's
        // falls with the macro base height alone, so a mountain the detail octaves raise is as warm
        // as the plain beside it. This one falls with the height drawn: LapseRate times how much
        // higher that is than the base height the generator cooled by, both counted from zero up, as
        // the generator counts. Treelines and snowlines follow from it.
        //
        // The generator cooled by the base height before erosion, which is the stored one less the
        // correction D (MacroSample.Correction).
        public static float LocalTemperature(in MacroSample m, float height, in MacroParams p)
            => (float)(m.Temperature + (double)p.LapseRate *
                       (math.max(m.BaseHeight - m.Correction, 0.0) - math.max((double)height, 0.0)));

        // The range the vertex carries temperature over, in degrees C, in 16 bits: steps of 0.0024.
        // Far outside anything a biome is centred on, and clamped, so a peak colder than it is
        // drawn as the coldest there is. SonomaBiomes.hlsl has the same two numbers.
        public const float TemperatureMin = -96f, TemperatureSpan = 160f;

        // The climate as the vertex carries it (M7, C1): temperature then moisture, each 16 bits
        // over two UNorm8 bytes, the high byte first, as the water's floor depth is
        // (ChunkMeshLayout.EncodeFloor). COLOR.r is the lowest byte.
        public static uint PackClimate(float temperature, float moisture)
        {
            uint t = Unorm16((temperature - TemperatureMin) / TemperatureSpan);
            uint m = Unorm16(moisture);
            return (t >> 8) | ((t & 0xFFu) << 8) | ((m >> 8) << 16) | ((m & 0xFFu) << 24);
        }

        // (temperature, moisture)
        public static float2 UnpackClimate(uint packed)
        {
            uint t = ((packed & 0xFFu) << 8) | ((packed >> 8) & 0xFFu);
            uint m = (((packed >> 16) & 0xFFu) << 8) | (packed >> 24);
            return new float2(TemperatureMin + TemperatureSpan * (t / 65535f), m / 65535f);
        }

        static uint Unorm16(float x) => (uint)math.round(math.saturate(x) * 65535f);
    }
}
