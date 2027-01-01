using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Sonoma.Core.Content
{
    // A corner of one triangle of a tuft, about its foot.
    public struct GrassCorner
    {
        public float3 Spine;         // on the middle of its blade, metres
        public float  Along;         // 0 at the blade's root, 1 at its tip
        public float3 Edge;          // from there to the corner
        public float  Blade;         // which blade, 0..15: the last are the first to go with distance
    }

    // How much of the ground plants hide, and how far up their blades what is seen of them lies
    // (Docs/M7_Content_Plan.md, M7g, H4): by the density of the tufts and the sine of the view's elevation, for each
    // kind. Baked from the tufts themselves, as a periodic meadow drawn onto the ground along the view.
    //
    // It is what takes the ground's colour apart into plants and soil, and what puts it together again past the last
    // tuft, so that the two are one colour. SonomaGrass.hlsl reads the same table by the same rules.
    public static class GrassCover
    {
        public const int   Densities = 16, Elevations = 16;
        public const float MostDensity = 2f;            // times a full meadow's: GrassParams.MostSize squared, and a little
        public const float LowestSine = 0.0261769f;     // of 1.5 degrees

        // Both closer together at the low end, where the cover climbs fastest.
        public static float DensityAt(int i) { float t = i / (Densities - 1f); return MostDensity * t * t; }
        public static float SineAt(int j) { float t = j / (Elevations - 1f); return math.lerp(LowestSine, 1f, t * t); }

        // (hidden by grass, how far up its blades, hidden by undergrowth, how far up its leaves).
        public static float2 Look(NativeArray<float4> table, int kind, float density, float sine)
        {
            float x = math.sqrt(math.saturate(density / MostDensity)) * (Densities - 1);
            float y = math.sqrt(math.saturate((sine - LowestSine) / (1f - LowestSine))) * (Elevations - 1);
            int   i = math.min((int)x, Densities - 2), j = math.min((int)y, Elevations - 2), at = j * Densities + i;
            float4 v = math.lerp(math.lerp(table[at], table[at + 1], x - i), math.lerp(table[at + Densities], table[at + Densities + 1], x - i), y - j);
            return kind == 0 ? v.xy : v.zw;
        }

        // The plants at a place, in the table's terms.
        public struct Meadow
        {
            public float2 Density;       // grass, undergrowth: the table's, their size with it
            public float3 Grass, Under;  // linear
        }

        // (the plants' colour as it is seen, the share of the ground they hide). root is how light a blade is at its
        // foot, for each kind, against 1 at its tip. A colour is the plants' from overhead in a full meadow.
        public static float4 Seen(NativeArray<float4> table, in Meadow m, float sine, float2 root)
        {
            float2 g = Look(table, 0, m.Density.x, sine), u = Look(table, 1, m.Density.y, sine);
            float2 tone = math.lerp(root, 1f, new float2(g.y, u.y)) / Overhead(table, root);
            float  both = math.max(g.x + u.x, 1e-6f);
            return new float4((m.Grass * (g.x * tone.x) + m.Under * (u.x * tone.y)) / both, 1f - (1f - g.x) * (1f - u.x));
        }

        // The mean lightness of what is seen of a full meadow from overhead, by which a colour is divided so that it is
        // the one that was asked for.
        public static float2 Overhead(NativeArray<float4> table, float2 root) =>
            math.lerp(root, 1f, new float2(Look(table, 0, 1f, 1f).y, Look(table, 1, 1f, 1f).y));

        // The soil that with these plants over it is this colour from overhead. Not in 0..1 where no soil could be.
        public static float3 Soil(NativeArray<float4> table, in Meadow m, float3 ground, float2 root)
        {
            float4 plants = Seen(table, m, 1f, root);
            return (ground - plants.w * plants.xyz) / (1f - plants.w);
        }

        // Everything the table depends on. The asset keeps it, and a test compares.
        public static uint Hash(GrassCorner[][] kinds, float tuftsPerMetre, float sizeVary)
        {
            uint h = 1u;     // this code's version: count it up when the bake changes
            void Add(float x) => h = ScatterPlacement.Mix(h * 0x9E3779B1u + math.asuint(x));
            foreach (var corners in kinds)
                foreach (var c in corners)
                {
                    Add(c.Spine.x); Add(c.Spine.y); Add(c.Spine.z); Add(c.Along);
                    Add(c.Edge.x);  Add(c.Edge.y);  Add(c.Edge.z);  Add(c.Blade);
                }
            Add(tuftsPerMetre); Add(sizeVary);
            return h;
        }

        // Row by row of elevation, from the finest level of grass and of undergrowth.
        public static float4[] Bake(GrassCorner[] grass, GrassCorner[] under, float tuftsPerMetre, float sizeVary)
        {
            const int All = Densities * Elevations;
            float2[] g = Bake(grass, tuftsPerMetre, sizeVary, 1f, 0, All), u = Bake(under, tuftsPerMetre, sizeVary, 1f, 0, All);
            var both = new float4[All];
            for (int i = 0; i < All; i++) both[i] = new float4(g[i], u[i]);
            return both;
        }

        // The share of the ground hidden by one level, with this share of its blades left (GrassPlacement.Share).
        public static float Hidden(GrassCorner[] corners, float tuftsPerMetre, float sizeVary, float share, int density, int elevation) =>
            Bake(corners, tuftsPerMetre, sizeVary, share, elevation * Densities + density, 1)[0].x;

        static float2[] Bake(GrassCorner[] corners, float tuftsPerMetre, float sizeVary, float share, int from, int count)
        {
            using var c     = new NativeArray<GrassCorner>(corners, Allocator.TempJob);
            using var table = new NativeArray<float2>(count, Allocator.TempJob);
            new BakeJob { Corners = c, TuftsPerMetre = tuftsPerMetre, SizeVary = sizeVary, Share = share, From = from, Table = table }.Schedule(count, 1).Complete();
            return table.ToArray();
        }

        [BurstCompile(CompileSynchronously = true)]
        struct BakeJob : IJobParallelFor
        {
            const int   Side = 16, Resolution = 1024, Meadows = 2;
            const float Cell = 0.36f, Pixels = Resolution / (Side * Cell);

            [ReadOnly] public NativeArray<GrassCorner> Corners;
            public float TuftsPerMetre, SizeVary, Share;
            public int   From;               // the table's entry that is the first here
            [WriteOnly] public NativeArray<float2> Table;

            public void Execute(int index)
            {
                int    i    = (From + index) % Densities;
                float  sine = SineAt((From + index) / Densities);
                float2 view = new float2(math.sqrt(math.max(1f - sine * sine, 0f)), sine);
                var    near  = new NativeArray<float>(Resolution * Resolution, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                var    along = new NativeArray<float>(Resolution * Resolution, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                double hidden = 0.0, sum = 0.0;
                for (int n = 0; n < Meadows; n++)
                {
                    for (int k = 0; k < near.Length; k++) near[k] = 0f;
                    // No plants hide nothing, but what the first few would show is still wanted.
                    Raster(math.max(DensityAt(i), 0.02f), view, 11u + (uint)n, near, along);
                    for (int k = 0; k < near.Length; k++)
                        if (near[k] > 0f) { hidden++; sum += along[k]; }
                }
                Table[index] = new float2(i == 0 ? 0f : (float)(hidden / ((double)Meadows * near.Length)), hidden > 0.0 ? (float)(sum / hidden) : 0f);
            }

            // view is (x, up) towards the viewer. Along it onto the ground: what is furthest along it is seen.
            void Raster(float density, float2 view, uint seed, NativeArray<float> near, NativeArray<float> along)
            {
                var   rng  = new Unity.Mathematics.Random(ScatterPlacement.Mix(seed) | 1u);
                float most = density * TuftsPerMetre * Cell * Cell, wide = 1f / GrassPlacement.Kept(Share);
                for (int pass = 0; pass < 3; pass++)
                for (int z = 0; z < Side; z++)
                for (int x = 0; x < Side; x++)
                {
                    float  threshold = rng.NextFloat() + pass, turn = rng.NextFloat(0f, 2f * math.PI), size = 1f + SizeVary * rng.NextFloat(-1f, 1f), own = rng.NextFloat();
                    float2 at = (new float2(x, z) + rng.NextFloat2()) * Cell;
                    if (threshold >= most) continue;
                    math.sincos(turn, out float s, out float c);
                    for (int t = 0; t < Corners.Length; t += 3)
                    {
                        GrassCorner p = Corners[t], q = Corners[t + 1], r = Corners[t + 2];
                        float keep = wide * GrassPlacement.Keep(Share, (p.Blade + own) / GrassPlacement.Blades);
                        if (keep <= 0f) continue;
                        Triangle(Project(Stand(p, keep, at, size, s, c), view), Project(Stand(q, keep, at, size, s, c), view),
                                 Project(Stand(r, keep, at, size, s, c), view), new float3(p.Along, q.Along, r.Along), near, along);
                    }
                }
            }

            static float3 Stand(in GrassCorner k, float wide, float2 at, float size, float s, float c)
            {
                float3 p = size * (k.Spine + wide * k.Edge);
                return new float3(at.x + c * p.x + s * p.z, p.y, at.y + c * p.z - s * p.x);
            }

            // Pixels on the ground, and metres along the view.
            static float3 Project(float3 p, float2 view)
            {
                float far = p.y / view.y;
                return new float3((p.x - far * view.x) * Pixels, p.z * Pixels, far);
            }

            // Row by row and only between its edges: seen from low down a blade is a sliver metres long.
            static void Triangle(float3 a, float3 b, float3 c, float3 h, NativeArray<float> near, NativeArray<float> along)
            {
                float2 ab = b.xy - a.xy, ac = c.xy - a.xy;
                float  area = ab.x * ac.y - ab.y * ac.x;
                if (math.abs(area) < 1e-9f) return;
                int from = (int)math.ceil(math.min(math.min(a.y, b.y), c.y) - 0.5f), to = (int)math.floor(math.max(math.max(a.y, b.y), c.y) - 0.5f);
                for (int y = from; y <= to; y++)
                {
                    float2 span = new float2(float.MaxValue, float.MinValue);
                    Cross(a.xy, b.xy, y + 0.5f, ref span); Cross(b.xy, c.xy, y + 0.5f, ref span); Cross(c.xy, a.xy, y + 0.5f, ref span);
                    // Rounding can take a row past every edge, and what is left in span is then no number of pixels.
                    if (!(span.x < span.y)) continue;
                    int row = Wrap(y) * Resolution;
                    for (int x = (int)math.ceil(span.x - 0.5f); x <= (int)math.ceil(span.y - 0.5f) - 1; x++)
                    {
                        float2 p = new float2(x, y) + 0.5f - a.xy;
                        float  u = (p.x * ac.y - p.y * ac.x) / area, v = (ab.x * p.y - ab.y * p.x) / area;
                        float  far = a.z + u * (b.z - a.z) + v * (c.z - a.z);
                        int    at  = row + Wrap(x);
                        if (far <= near[at]) continue;      // near is 0 at the least: what is under the ground is not seen
                        near[at]  = far;
                        along[at] = math.saturate(h.x + u * (h.y - h.x) + v * (h.z - h.x));
                    }
                }
            }

            static void Cross(float2 a, float2 b, float y, ref float2 span)
            {
                if (a.y <= y == b.y <= y) return;
                float x = a.x + (y - a.y) / (b.y - a.y) * (b.x - a.x);
                span = new float2(math.min(span.x, x), math.max(span.y, x));
            }

            static int Wrap(int i) => i & (Resolution - 1);
        }
    }
}
