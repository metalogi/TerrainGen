using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Sonoma.Core.Content
{
    // A corner of one triangle of a tile, about its own tree's base.
    public struct ForestCorner
    {
        public float3 Position;      // metres
        public float  Height;        // 0 at the tree's foot, 1 at its top
    }

    // How much of its ground a forest hides, and how high up its trees what is seen of them lies
    // (Docs/M7_Content_Plan.md, M7e, F5): by the trees to a cell and the sine of the view's elevation. Baked
    // from the tile itself, as a periodic forest rasterised onto the ground along the view. A sunbeam meets a
    // crown exactly where a viewer in the sun would see one, so the one table says what is lit as well: but of the
    // tile's finest level, whose shadows are the ones that are drawn, where what is seen from far off is its
    // coarsest. The two do not hide the same.
    //
    // It is a mean over the forest, so the bake's trees stand by plain random numbers and not by the
    // world's: only the spread of their places and sizes has to be the placement's.
    public static class ForestCanopy
    {
        public const int   Densities = 16, Elevations = 12;
        public const float MostDensity = 2f;            // trees to a cell
        public const float Cell = 4.8f;                 // the bake's cell, metres
        public const float LowestSine = 0.08715574f;    // of 5 degrees
        public const int   Trees = 64;                  // to a tile
        public const int   WidenAt = 10;                // the density that the levels are evened out at: 0.89 of a full forest's

        // Closer together at the thin end, where the cover climbs fastest.
        public static float DensityAt(int i) { float t = i / (Densities - 1f); return MostDensity * t * t; }
        public static float SineAt(int j) => math.lerp(LowestSine, 1f, j / (Elevations - 1f));

        // (share of the ground hidden, mean height of what is seen, share in shade for a sun there), between the
        // table's entries.
        public static float3 Look(NativeArray<float3> table, float density, float sine)
        {
            float  x = math.sqrt(math.saturate(density / MostDensity)) * (Densities - 1);
            float  y = math.saturate((sine - LowestSine) / (1f - LowestSine)) * (Elevations - 1);
            int    i = math.min((int)x, Densities - 2), j = math.min((int)y, Elevations - 2), at = j * Densities + i;
            return math.lerp(math.lerp(table[at], table[at + 1], x - i),
                             math.lerp(table[at + Densities], table[at + Densities + 1], x - i), y - j);
        }

        // Everything the table depends on. The asset keeps it, and a test compares.
        public static uint Hash(ForestCorner[][] levels, int[][] firsts, float sizeMin, float sizeMax)
        {
            uint h = 5u;     // this code's version: count it up when the bake changes, or ForestTrunk's
            void Add(uint x) => h = ScatterPlacement.Mix(h * 0x9E3779B1u + x);
            foreach (var corners in levels)
                foreach (var c in corners)
                {
                    Add(math.asuint(c.Position.x)); Add(math.asuint(c.Position.y)); Add(math.asuint(c.Position.z));
                    Add(math.asuint(c.Height));
                }
            foreach (var first in firsts)
                foreach (int i in first) Add((uint)i);
            foreach (float f in new[] { sizeMin, sizeMax, (float)ForestPlacement.Spread, Cell }) Add(math.asuint(f));
            return h;
        }

        // Row by row of elevation. first[t] is where tree t's corners begin, and first[Trees] where all end.
        // widen is the coarsest level's.
        public static float3[] Bake(ForestCorner[] fine, int[] fineFirst, ForestCorner[] coarse, int[] coarseFirst, float sizeMin, float sizeMax, float widen)
        {
            const int All = Densities * Elevations;
            float2[] seen = Bake(coarse, coarseFirst, sizeMin, sizeMax, widen, 0, All), shade = Bake(fine, fineFirst, sizeMin, sizeMax, 0f, 0, All);
            var      both = new float3[seen.Length];
            for (int i = 0; i < both.Length; i++) both[i] = new float3(seen[i], shade[i].x);
            return both;
        }

        // How much wider each level has to be, seen from overhead, to hide the same ground as the finest does:
        // simpler trees hide less from above and as much from the side, so without it the forest thins at each
        // change of level. It goes by the square of the sine of the view's elevation, here and in
        // SonomaForest.hlsl, so a view from the side is left alone. One number a level cannot be right at every
        // elevation, so it is right in the mean of two: from overhead, and from about 50 degrees.
        public static float[] Widening(ForestCorner[][] levels, int[][] firsts, float sizeMin, float sizeMax)
        {
            var   widen = new float[levels.Length];
            float Steep(int l, float wide) => Hidden(levels[l], firsts[l], sizeMin, sizeMax, wide, WidenAt, Elevations - 1) +
                                              Hidden(levels[l], firsts[l], sizeMin, sizeMax, wide, WidenAt, 8);
            float want = Steep(0, 0f);
            for (int l = 1; l < levels.Length; l++)
            {
                float lo = -0.3f, hi = 0.6f;
                for (int step = 0; step < 12; step++)
                {
                    float mid = 0.5f * (lo + hi);
                    if (Steep(l, mid) < want) lo = mid; else hi = mid;
                }
                widen[l] = 0.5f * (lo + hi);
            }
            return widen;
        }

        // One entry of a level's table: the share of the ground it hides.
        public static float Hidden(ForestCorner[] corners, int[] first, float sizeMin, float sizeMax, float widen, int density, int elevation) =>
            Bake(corners, first, sizeMin, sizeMax, widen, elevation * Densities + density, 1)[0].x;

        static float2[] Bake(ForestCorner[] corners, int[] first, float sizeMin, float sizeMax, float widen, int from, int count)
        {
            using var c     = new NativeArray<ForestCorner>(corners, Allocator.TempJob);
            using var f     = new NativeArray<int>(first, Allocator.TempJob);
            using var table = new NativeArray<float2>(count, Allocator.TempJob);
            new BakeJob { Corners = c, First = f, SizeMin = sizeMin, SizeMax = sizeMax, Widen = widen, From = from, Table = table }.Schedule(count, 1).Complete();
            return table.ToArray();
        }

        [BurstCompile(CompileSynchronously = true)]
        struct BakeJob : IJobParallelFor
        {
            const int   Side = 32, Resolution = 768, Forests = 2;
            const float Pixels = Resolution / (Side * Cell);

            [ReadOnly] public NativeArray<ForestCorner> Corners;
            [ReadOnly] public NativeArray<int>          First;
            public float SizeMin, SizeMax, Widen;
            public int   From;               // the table's entry that is the first here
            [WriteOnly] public NativeArray<float2> Table;

            public void Execute(int index)
            {
                int    i = (From + index) % Densities;
                float  sine = SineAt((From + index) / Densities);
                float2 view = new float2(math.sqrt(math.max(1f - sine * sine, 0f)), sine);
                var    near   = new NativeArray<float>(Resolution * Resolution, Allocator.Temp);
                var    height = new NativeArray<float>(Resolution * Resolution, Allocator.Temp);
                double hidden = 0.0, sum = 0.0;
                for (int n = 0; n < Forests; n++)
                {
                    for (int k = 0; k < near.Length; k++) near[k] = 0f;
                    // No trees hide nothing, but the height that a very few would show is still one.
                    Raster(math.max(DensityAt(i), 0.02f), view, 11u + (uint)n, near, height);
                    for (int k = 0; k < near.Length; k++)
                        if (near[k] > 0f) { hidden++; sum += height[k]; }
                }
                Table[index] = new float2(i == 0 ? 0f : (float)(hidden / ((double)Forests * near.Length)),
                                          hidden > 0.0 ? (float)(sum / hidden) : 0f);
            }

            // view is (x, up) towards the viewer. Along it onto the ground: what is furthest along it is seen.
            void Raster(float density, float2 view, uint seed, NativeArray<float> near, NativeArray<float> height)
            {
                var rng   = new Unity.Mathematics.Random(ScatterPlacement.Mix(seed) | 1u);
                var wide  = new float3(1f + Widen * view.y * view.y, 1f, 1f + Widen * view.y * view.y);
                var flips = new NativeArray<int>(Side / 8 * (Side / 8), Allocator.Temp);
                for (int k = 0; k < flips.Length; k++) flips[k] = rng.NextInt(0, Trees);
                // The second pass is a second tree in the cell, for densities over one.
                for (int pass = 0; pass < 2; pass++)
                for (int z = 0; z < Side; z++)
                for (int x = 0; x < Side; x++)
                {
                    float  threshold = rng.NextFloat() + pass, turn = rng.NextFloat(0f, 2f * math.PI), size = rng.NextFloat(SizeMin, SizeMax);
                    float2 at = (new float2(x, z) + 0.5f + (float)ForestPlacement.Spread * (rng.NextFloat2() - 0.5f)) * Cell;
                    if (threshold >= density) continue;
                    int tree = ((x & 7) + 8 * (z & 7)) ^ flips[(x >> 3) + Side / 8 * (z >> 3)] ^ (pass * 21);
                    math.sincos(turn, out float s, out float c);
                    for (int t = First[tree]; t < First[tree + 1]; t += 3)
                    {
                        float3 p0 = Stand(wide * Corners[t].Position, at, size, s, c), p1 = Stand(wide * Corners[t + 1].Position, at, size, s, c),
                               p2 = Stand(wide * Corners[t + 2].Position, at, size, s, c);
                        float3 n  = math.cross(p1 - p0, p2 - p0);
                        if (n.x * view.x + n.y * view.y <= 0f) continue;
                        Triangle(Project(p0, view), Project(p1, view), Project(p2, view),
                                 new float3(Corners[t].Height, Corners[t + 1].Height, Corners[t + 2].Height), near, height);
                    }
                }
            }

            static float3 Stand(float3 p, float2 at, float size, float s, float c) =>
                new float3(at.x + size * (c * p.x + s * p.z), size * p.y, at.y + size * (c * p.z - s * p.x));

            // Pixels on the ground, and metres along the view.
            static float3 Project(float3 p, float2 view)
            {
                float along = p.y / view.y;
                return new float3((p.x - along * view.x) * Pixels, p.z * Pixels, along);
            }

            static void Triangle(float3 a, float3 b, float3 c, float3 h, NativeArray<float> near, NativeArray<float> height)
            {
                float3 ab = b - a, ac = c - a;
                float area = ab.x * ac.y - ab.y * ac.x;
                if (math.abs(area) < 1e-9f) return;
                int2 lo = (int2)math.ceil(math.min(math.min(a.xy, b.xy), c.xy) - 0.5f);
                int2 hi = (int2)math.floor(math.max(math.max(a.xy, b.xy), c.xy) - 0.5f);
                for (int y = lo.y; y <= hi.y; y++)
                for (int x = lo.x; x <= hi.x; x++)
                {
                    float2 p = new float2(x, y) + 0.5f - a.xy;
                    float  u = (p.x * ac.y - p.y * ac.x) / area, v = (ab.x * p.y - ab.y * p.x) / area;
                    if (u < 0f || v < 0f || u + v > 1f) continue;
                    float along = a.z + u * ab.z + v * ac.z;
                    int   at    = Wrap(y) * Resolution + Wrap(x);
                    if (along <= near[at]) continue;      // near is 0 at the least: what is under the ground is not seen
                    near[at]   = along;
                    height[at] = math.saturate(h.x + u * (h.y - h.x) + v * (h.z - h.x));
                }
            }

            static int Wrap(int i) { i %= Resolution; return i < 0 ? i + Resolution : i; }
        }
    }
}
