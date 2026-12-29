using Unity.Mathematics;

namespace Sonoma.Core.Generation
{
    // A weight for each of the eight biome slots, summing to one, or all zero without biomes
    // (Biomes.Classify).
    public struct BiomeWeights
    {
        public float4 Low, High;   // slots 0..3 and 4..7

        public BiomeWeights(float4 low, float4 high = default)
        {
            Low  = low;
            High = high;
        }

        public float this[int biome] => biome < 4 ? Low[biome] : High[biome - 4];

        public float Sum => math.csum(Low) + math.csum(High);

        // The slot with the largest weight, the lowest of equals.
        public int Largest
        {
            get
            {
                int top = 0;
                for (int b = 1; b < Biomes.MaxBiomes; b++) if (this[b] > this[top]) top = b;
                return top;
            }
        }

        // A per-biome value blended by the weights, in double: the band gains, and the cover
        // densities (CoverFields).
        public double Blend(in float4x2 values)
            => math.dot((double4)Low, values.c0) + math.dot((double4)High, values.c1);
    }
}
