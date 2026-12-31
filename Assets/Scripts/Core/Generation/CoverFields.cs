using System;
using Unity.Mathematics;

namespace Sonoma.Core.Generation
{
    // What shapes the biomes' cover densities, as configured: what CoverSettings holds, as a plain
    // struct so pure code and the tests can build one without a ScriptableObject. Slopes are in
    // metres per metre, the tangent of the angle.
    public struct CoverConfig
    {
        public double SeaLevel;            // metres above the base surface, the scene's own
        public double SlopeWavelength;     // the shortest detail octave the slope counts, metres
        public float  ForestSlopeStart, ForestSlopeEnd;   // forest thins from one and is gone at the other
        public float  RockSlopeStart, RockSlopeEnd;       // bare rock takes over between them
        public float  TreelineCold, TreelineWarm;         // degrees C, local: no trees at the first, all at the second
        public float  ShoreClear, ShoreFull;              // metres above the sea: nothing grows below the first
        public float  ForestShoreClear, ForestShoreFull;  // the same for forest alone, which keeps off the beach
        public float  WetForest;           // forest on the wettest ground is 1 + this times as dense
        public double ClearingWavelength;  // the clearing noise's longest octave, metres; 0 for none
        public int    ClearingOctaves;
        public float  ClearingStrength;
        public float  ForestShade;         // the share of the grass a full forest shades out, 0..1
        public uint   Seed;
    }

    // The same, resolved once at setup and copied into jobs inside MacroParams. Blittable, and
    // default is "no cover".
    public struct CoverParams
    {
        public bool     Enabled;
        public float4x2 Forest, Rock, Grass;        // densities by biome slot, laid out as MacroParams' tables
        public int      SlopeOctaves;               // the slope is octaves 0 .. SlopeOctaves - 1's
        public int      ClearingOctave, ClearingEnd;// the detail octaves whose wavelengths the clearings take
        public double   SeaLevel;
        public float    ForestSlopeStart, ForestSlopeEnd, RockSlopeStart, RockSlopeEnd;
        public float    TreelineCold, TreelineWarm, ShoreClear, ShoreFull, ForestShoreClear, ForestShoreFull;
        public float    WetForest, ClearingStrength, ForestShade;
        public uint     Seed;

        public static CoverParams Create(in HeightParams hp, in MacroConfig macro)
        {
            if (!macro.Cover.HasValue || macro.Biomes == null || macro.Biomes.Length == 0) return default;
            CoverConfig c = macro.Cover.Value;

            if (!math.isfinite(c.SeaLevel))
                throw new ArgumentOutOfRangeException(nameof(macro), "CoverParams: the sea level must be finite.");
            if (!(c.SlopeWavelength > 0.0) || !math.isfinite(c.SlopeWavelength))
                throw new ArgumentOutOfRangeException(nameof(macro),
                    "CoverParams: the slope wavelength must be finite and positive.");
            if (!Ordered(c.ForestSlopeStart, c.ForestSlopeEnd) || !Ordered(c.RockSlopeStart, c.RockSlopeEnd) ||
                c.ForestSlopeStart < 0f || c.RockSlopeStart < 0f)
                throw new ArgumentOutOfRangeException(nameof(macro),
                    "CoverParams: each slope range must be finite, not negative, and start below its end.");
            if (!Ordered(c.TreelineCold, c.TreelineWarm) || !Ordered(c.ShoreClear, c.ShoreFull) ||
                !Ordered(c.ForestShoreClear, c.ForestShoreFull))
                throw new ArgumentOutOfRangeException(nameof(macro),
                    "CoverParams: the treeline and shore ranges must be finite and start below their ends.");
            if (!(c.WetForest >= 0f) || !(c.ClearingStrength >= 0f) || !math.isfinite(c.WetForest) ||
                !math.isfinite(c.ClearingStrength) || !(c.ForestShade >= 0f && c.ForestShade <= 1f))
                throw new ArgumentOutOfRangeException(nameof(macro),
                    "CoverParams: the wet forest and clearing strengths must be finite and not negative, " +
                    "and the forest shade in 0..1.");
            if (!(c.ClearingWavelength >= 0.0) || !math.isfinite(c.ClearingWavelength) || c.ClearingOctaves < 0)
                throw new ArgumentOutOfRangeException(nameof(macro),
                    "CoverParams: the clearing wavelength must be finite and not negative, and so must its octave count.");

            float4x2 forest = 0f, rock = 0f, grass = 0f;
            for (int b = 0; b < macro.Biomes.Length; b++)
            {
                float3 d = macro.Biomes[b].Cover;
                if (!(math.all(d >= 0f) && math.all(d <= 1f)))
                    throw new ArgumentOutOfRangeException(nameof(macro),
                        "CoverParams: a biome's forest, rock and grass densities must be in 0..1.");
                forest[b >> 2][b & 3] = d.x;
                rock[b >> 2][b & 3]   = d.y;
                grass[b >> 2][b & 3]  = d.z;
            }

            // The clearings take the detail octaves' own wavelengths, so the height's band limit is
            // theirs too: the first one no longer than ClearingWavelength, and those after it.
            bool clearings = c.ClearingWavelength > 0.0 && c.ClearingOctaves > 0 && c.ClearingStrength > 0f;
            int  first     = clearings ? hp.LongerThan(c.ClearingWavelength) : 0;
            return new CoverParams
            {
                Enabled          = true,
                Forest           = forest,
                Rock             = rock,
                Grass            = grass,
                SlopeOctaves     = hp.BandEnd(c.SlopeWavelength),
                ClearingOctave   = first,
                ClearingEnd      = clearings ? math.min(first + c.ClearingOctaves, hp.OctaveCount) : 0,
                SeaLevel         = c.SeaLevel,
                ForestSlopeStart = c.ForestSlopeStart,
                ForestSlopeEnd   = c.ForestSlopeEnd,
                RockSlopeStart   = c.RockSlopeStart,
                RockSlopeEnd     = c.RockSlopeEnd,
                TreelineCold     = c.TreelineCold,
                TreelineWarm     = c.TreelineWarm,
                ShoreClear       = c.ShoreClear,
                ShoreFull        = c.ShoreFull,
                ForestShoreClear = c.ForestShoreClear,
                ForestShoreFull  = c.ForestShoreFull,
                WetForest        = c.WetForest,
                ClearingStrength = c.ClearingStrength,
                ForestShade      = c.ForestShade,
                Seed             = c.Seed,
            };
        }

        static bool Ordered(float a, float b) => math.isfinite(a) && math.isfinite(b) && a < b;
    }

    // Forest, rock and grass density at a surface point, each 0..1 (Docs/M7_Content_Plan.md, M7b).
    //
    // A pure function of the point, a band limit and values that agree wherever the height does, so
    // two chunks sharing a vertex agree on its cover, and a fully morphed child reads its parent's.
    // Nothing here is read back by the height. In double and narrowed once, with only + - x / and a
    // square root before it, as Biomes is, so Burst and managed code agree to the bit.
    public static class CoverFields
    {
        // (forest, rock, grass). weights and temperature are the local climate's (Biomes.
        // LocalTemperature), slope is TerrainHeightFunction.Height's, and maxOctave the height's own
        // band limit, which is the clearings' too.
        public static float3 Evaluate(in double3 surfacePos, int maxOctave, float height, float slope, float wetness,
                                      float temperature, in BiomeWeights weights, in CoverParams c, in HeightParams p)
        {
            if (!c.Enabled) return 0f;

            double above = height - c.SeaLevel;
            double shore = Ramp(above, c.ShoreClear, c.ShoreFull);
            double steep = Ramp(slope, c.RockSlopeStart, c.RockSlopeEnd);

            // Every factor but the wetness's is at most 1, and that one multiplies, so wherever one
            // is 0 -- past the treeline, on a cliff, at the shore, or in a biome with no trees -- so is
            // the forest, exactly.
            double forest = weights.Blend(c.Forest)
                          * Ramp(temperature, c.TreelineCold, c.TreelineWarm)
                          * (1.0 - Ramp(slope, c.ForestSlopeStart, c.ForestSlopeEnd))
                          * Ramp(above, c.ForestShoreClear, c.ForestShoreFull)
                          * (1.0 + (double)c.WetForest * wetness);
            forest = math.saturate(forest);

            // The clearing noise is zero-mean and strongest at half density, so it breaks up a mixed
            // forest into stands and clearings, leaves solid forest and bare ground alone, and a
            // coarse vertex, whose band limit leaves it out, reads about the mean of what it covers.
            double open = 4.0 * forest * (1.0 - forest);
            if (open > 0.0 && c.ClearingEnd > c.ClearingOctave)
                forest = math.saturate(forest + c.ClearingStrength * open * Clearings(surfacePos, maxOctave, c, p));

            // Rock keeps to the land as well, but reaches a little below where plants do: down to one
            // shore's height under ShoreClear.
            double bare  = weights.Blend(c.Rock);
            double rock  = (bare + (1.0 - bare) * steep)
                         * Ramp(above, 2.0 * c.ShoreClear - c.ShoreFull, c.ShoreClear);
            double grass = weights.Blend(c.Grass) * (1.0 - steep) * shore * (1.0 - c.ForestShade * forest);

            return (float3)math.saturate(new double3(forest, rock, grass));
        }

        // Up to about +-1, zero-mean, at the detail octaves' wavelengths and its own seed.
        static double Clearings(in double3 surfacePos, int maxOctave, in CoverParams c, in HeightParams p)
        {
            double sum = 0.0, amp = 1.0;
            int    end = math.min(c.ClearingEnd, maxOctave + 1);
            for (int k = c.ClearingOctave; k < end; k++)
            {
                double scale = (double)(1L << k) / p.OctaveWavelength0;
                sum += amp * LatticeNoise.Gradient3D(surfacePos * scale, c.Seed + (uint)k);
                amp *= 0.5;
            }
            return sum;
        }

        // 0 at or below a, 1 at or above b, and smooth between.
        static double Ramp(double x, double a, double b)
        {
            double t = math.saturate((x - a) / (b - a));
            return t * t * (3.0 - 2.0 * t);
        }

        // Forest and wetness as the vertex carries them (C3), one byte each, forest the lower. The
        // mesh job puts the vertex's in TEXCOORD4's low half and its morph target's in the high one.
        public static ushort Pack(float forest, float wetness)
            => (ushort)((uint)math.round(math.saturate(forest) * 255f) | ((uint)math.round(math.saturate(wetness) * 255f) << 8));

        // (forest, wetness)
        public static float2 Unpack(uint packed) => new float2(packed & 0xFFu, (packed >> 8) & 0xFFu) / 255f;
    }
}
