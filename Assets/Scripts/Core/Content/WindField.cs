using System;
using Unity.Mathematics;

namespace Sonoma.Core.Content
{
    public struct WindConfig
    {
        public float3 Direction;       // world; any length but zero
        public float  Speed;           // metres a second the gusts travel
        public float  Gustiness;       // 0 a steady wind, 1 one that drops to nothing between gusts
        public uint   Seed;
    }

    // The wind (Docs/M7_Content_Plan.md, M7g, H5), resolved and validated once. It blows one way over the whole world, laid
    // flat on the ground, and its gusts are four sines that travel with it. SonomaWind.hlsl is this in HLSL, and
    // WindTests holds the two together.
    //
    // Each gust fits a whole number of times into WorldOriginSystem.TextureModulus along every axis. So the shader can
    // read it at the render-space position plus _SonomaTextureOrigin, which is small, and a rebase, which
    // moves that sum by whole periods, moves no gust. Only the time's part is worked out here, in double.
    public struct WindField
    {
        public const int    Gusts  = 4;
        public const double Period = 1024.0;        // WorldOriginSystem.TextureModulus
        public const double Clock  = 64.0;          // seconds; whatever moves by itself does so a whole number of times in it

        public float3   Direction;                  // unit
        public int3x4   Cycles;                     // of each gust to a Period, along each axis
        public float4   Amplitude;                  // adding up to the gustiness
        public double4  Frequency;                  // cycles a second
        public double4  Phase0;

        static readonly double4 s_lengths = new double4(200.0, 118.0, 64.0, 33.0);      // metres, about: whole cycles are what is kept
        static readonly float4  s_shares  = new float4(0.34f, 0.28f, 0.22f, 0.16f);

        public static WindField Create(in WindConfig c)
        {
            float length = math.length(c.Direction);
            if (!(length > 1e-6f) || float.IsInfinity(length)) throw new ArgumentOutOfRangeException(nameof(c), "the wind's direction must be a finite, nonzero vector.");
            if (!(c.Speed >= 0f && c.Speed <= 100f)) throw new ArgumentOutOfRangeException(nameof(c), "the wind's speed must be 0 to 100 m/s.");
            if (!(c.Gustiness >= 0f && c.Gustiness <= 1f)) throw new ArgumentOutOfRangeException(nameof(c), "the gustiness must be 0 to 1.");

            var w = new WindField { Direction = c.Direction / length, Amplitude = s_shares * c.Gustiness };
            double3 along = w.Direction, side = math.normalize(math.cross(along, math.abs(along.x) < 0.9 ? new double3(1, 0, 0) : new double3(0, 1, 0)));
            double3 other = math.cross(along, side);
            var rng = new Unity.Mathematics.Random(c.Seed * 0x9E3779B9u | 1u);
            double turn = rng.NextDouble(0.0, 2.0 * math.PI_DBL);
            for (int i = 0; i < Gusts; i++)
            {
                // Each askew of the wind by 20 to 35 degrees and a quarter turn round it from the last, so that they cross
                // and make patches, whichever way the ground faces.
                math.sincos(math.radians(rng.NextDouble(20.0, 35.0)), out double s, out double co);
                math.sincos(turn + i * 0.5 * math.PI_DBL, out double ts, out double tc);
                double3 k = (along * co + (side * tc + other * ts) * s) * (Period / s_lengths[i]);
                int3 whole = (int3)math.round(k);
                w.Cycles[i]    = whole;
                w.Frequency[i] = math.dot((double3)whole / Period, along) * c.Speed * rng.NextDouble(0.85, 1.15);
                w.Phase0[i]    = rng.NextDouble();
            }
            return w;
        }

        // What the shader adds to each gust's phase: the time's part, 0 to 1. Worked out whole each frame.
        public float4 PhaseAt(double time)
        {
            double4 p = Phase0 - Frequency * time;
            return (float4)(p - math.floor(p));
        }

        // The time as a share of the Clock.
        public static float ClockAt(double time) => (float)math.frac(time / Clock);

        // How much harder it blows at a point than on average, from -Gustiness to +Gustiness: the truth, in double.
        public double Gust(double3 point, double time)
        {
            double sum = 0.0;
            for (int i = 0; i < Gusts; i++)
                sum += Amplitude[i] * math.sin(2.0 * math.PI_DBL * math.frac(math.dot((double3)Cycles[i] / Period, point) - Frequency[i] * time + Phase0[i]));
            return sum;
        }

        // The same as the shader has it, in float, from a render-space position and the origin it adds.
        public float Gust(float3 position, float3 textureOrigin, float4 phase)
        {
            float sum = 0f;
            float3 p = position + textureOrigin;
            for (int i = 0; i < Gusts; i++)
                sum += Amplitude[i] * math.sin(2f * math.PI * math.frac(math.dot((float3)Cycles[i] / (float)Period, p) + phase[i]));
            return sum;
        }

        // The way it blows over ground with this up: shorter the more it would blow into the ground, and nothing at the two
        // points of a planet that it is square to.
        public float3 Along(float3 up) => Direction - up * math.dot(Direction, up);
    }
}
