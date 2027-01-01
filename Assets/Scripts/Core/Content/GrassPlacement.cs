using System;
using System.Runtime.InteropServices;
using Unity.Collections;
using Unity.Mathematics;
using Sonoma.Core.Generation;
using Sonoma.Core.Surface;

namespace Sonoma.Core.Content
{
    // One vertex of the ground a chunk draws, as SonomaGrassPlace.compute reads it: 32 bytes, its struct of
    // the same name. The compute shader stands tufts on the triangles between them.
    [StructLayout(LayoutKind.Sequential)]
    public struct GrassGround
    {
        public float3 Position;      // chunk-local, the chunk's own vertex
        public float  Elevation;     // the morph factor flattens by it (LodVertical)
        public float  Rise;          // along the up, to the ground the chunk's parent draws there
        public uint   Normal;        // the vertex's (ScatterPlacement.PackNormal)
        public uint   Climate;       // Biomes.PackClimate
        public uint   Cover;         // CoverFields.Pack: forest, then wetness

        public const int Stride = 32;
    }

    // What the job that copies a chunk's ground made of it (ScatterPlaceJob).
    public struct GrassCopied
    {
        public bool Grows;
        public long Ticks;           // the job's own time in it (ProfilerUnsafeUtility.Timestamp)
    }

    // What a biome grows (GrassSettings). The colours are the plants' own, seen from overhead, linear.
    public struct GrassBiome
    {
        public float3 Grass, Under;
        public float  UnderDensity;              // 0..1; the grass's own is the biome's (CoverFields)
        public float  GrassSize, UnderSize;      // times the meshes' own
    }

    public struct GrassConfig
    {
        public double CellWidth;                 // at most this wide, metres
        public float  TuftsPerMetre;             // to a square metre of full grass
        public float  Reach, FadeStart;          // metres
        public float  SizeVary;                  // a tuft is 1 +- this of its biome's size
        public float  UnderOpen, UnderWet;       // the share of undergrowth on open dry ground, and what the wettest adds
        public float  CliffStart, CliffBlend;    // the terrain material's slope threshold and blend: nothing grows on what is drawn as rock
        public uint   Seed;
    }

    // The same, resolved once. Blittable, and default is no grass.
    public struct GrassParams
    {
        public bool   Enabled;
        public int    MinDepth, MaxDepth;        // of chunks that carry it
        public int    CellDepth;
        public float  TuftsPerMetre, Reach, FadeStart, SizeVary, UnderOpen, UnderWet;
        public uint   Seed;
        public float4x2 Grass, Under;            // densities by biome slot, as MacroParams' tables are
        public float  SlopeStart, SlopeEnd;      // CoverParams' rock slope, over which plants give way
        public float  ShoreClear, ShoreFull;     // elevations
        public float  CliffStart, CliffEnd;      // 1 less the slope's cosine
        public float  ForestShade;

        public const int Blocks = 4;             // to a chunk's side, culled one by one
        public const int Group  = 8;             // cells to the side of a compute shader's group
        public const int MaxDown = 7;            // cells to a chunk's side, as a power of two
        public const float MostSize = 1.4f;      // of a biome's plants: GrassCover's table ends at its square
        public const float Least = 0.01f;        // a density under this is none, so that bare ground is bare

        // splitDistance is LodMath's. The finest depth carries grass and so does the next, which is drawn
        // inside the reach where the finest are split off nearer, and stands in for a child still waiting.
        public static GrassParams Create(in GrassConfig c, in SurfaceDef surface, in RootQuad root, in HeightParams hp, int maxDepth,
                                         Func<int, double> splitDistance, in MacroParams macro, GrassBiome[] biomes)
        {
            if (!macro.Cover.Enabled) throw new ArgumentOutOfRangeException(nameof(macro), "GrassParams: grass needs biomes and CoverSettings to grow by.");
            if (!(c.CellWidth > 0.0) || !math.isfinite(c.CellWidth))
                throw new ArgumentOutOfRangeException(nameof(c), "GrassParams: the cell width must be finite and positive.");
            if (!(c.FadeStart > 0f && c.FadeStart < c.Reach) || !math.isfinite(c.Reach))
                throw new ArgumentOutOfRangeException(nameof(c), "GrassParams: the fade must start above 0 and before the reach.");
            if (!(c.TuftsPerMetre > 0f) || !(c.SizeVary >= 0f && c.SizeVary < 1f) || !(c.UnderOpen >= 0f) || !(c.UnderWet >= 0f))
                throw new ArgumentOutOfRangeException(nameof(c), "GrassParams: the tufts to a metre must be positive, the variation in 0..1 and the undergrowth's shares not negative.");
            if (!(c.CliffStart >= 0f) || !(c.CliffBlend > 0f))
                throw new ArgumentOutOfRangeException(nameof(c), "GrassParams: the cliffs' threshold must not be negative, nor their blend 0.");
            if (biomes == null || biomes.Length < 1 || biomes.Length > Biomes.MaxBiomes)
                throw new ArgumentOutOfRangeException(nameof(biomes), "GrassParams: one to eight biomes.");

            // By a node's real width at a quad's middle, as the trees' cells are: S0 is a root quad's diagonal.
            double area = QuadArea(surface, root, 0.5, 0.5), width = math.sqrt(area);
            int cell = 0;
            while (cell < NodeId.MaxAddressableDepth && width / (1L << cell) > c.CellWidth) cell++;
            int min = math.max(maxDepth - 1, 0), side = cell - maxDepth;
            if (side < 5 || cell - min > MaxDown)
                throw new ArgumentOutOfRangeException(nameof(c), $"GrassParams: a cell of {width / (1L << cell):F2} m is 2^{side} to the side of a finest chunk, which has to have 2^5 or 2^6.");
            if (min > 0 && splitDistance(min - 1) < c.Reach)
                throw new ArgumentOutOfRangeException(nameof(c), $"GrassParams: the reach is past the ground that depth {min} draws ({splitDistance(min - 1):F0} m).");
            // A cell holds one plant. Past that the ground would be coloured for more than stand on it.
            double most = c.TuftsPerMetre * area / (1L << cell) / (1L << cell);
            if (most > 1.0) throw new ArgumentOutOfRangeException(nameof(c), $"GrassParams: {most:F2} tufts to a cell, which holds one: fewer tufts, or narrower cells.");

            var p = new GrassParams
            {
                Enabled = true, MinDepth = min, MaxDepth = maxDepth, CellDepth = cell, TuftsPerMetre = c.TuftsPerMetre, Reach = c.Reach,
                FadeStart = c.FadeStart, SizeVary = c.SizeVary, UnderOpen = c.UnderOpen, UnderWet = c.UnderWet,
                Seed = ScatterPlacement.Mix(c.Seed + ScatterPlacement.Mix(hp.Seed ^ 0x6A55u)),
                Grass = macro.Cover.Grass, SlopeStart = macro.Cover.RockSlopeStart, SlopeEnd = macro.Cover.RockSlopeEnd,
                ShoreClear = (float)(macro.Cover.SeaLevel + macro.Cover.ShoreClear), ShoreFull = (float)(macro.Cover.SeaLevel + macro.Cover.ShoreFull),
                CliffStart = c.CliffStart, CliffEnd = c.CliffStart + c.CliffBlend, ForestShade = macro.Cover.ForestShade,
            };
            for (int b = 0; b < biomes.Length; b++)
            {
                var g = biomes[b];
                if (!(g.UnderDensity >= 0f && g.UnderDensity <= 1f) || !(g.GrassSize > 0f && g.GrassSize <= MostSize) || !(g.UnderSize > 0f && g.UnderSize <= MostSize) ||
                    !math.all(g.Grass >= 0f & g.Grass <= 1f) || !math.all(g.Under >= 0f & g.Under <= 1f))
                    throw new ArgumentOutOfRangeException(nameof(biomes), $"GrassParams: a biome's undergrowth and colours must be in 0..1, and its sizes above 0 and at most {MostSize}.");
                p.Under[b >> 2][b & 3] = g.UnderDensity;
            }
            return p;
        }

        // Square metres to a whole quad, by its tangents at a point.
        internal static double QuadArea(in SurfaceDef surface, in RootQuad root, double u, double v)
        {
            SurfaceMath.SurfaceTangents(surface, root.Index, SurfaceMath.SurfacePoint(surface, root, u, v), out double3 du, out double3 dv);
            return math.length(math.cross(du, dv));
        }
    }

    // A tuft as it stands, for the tests: what SonomaGrassPlace.compute makes of a cell.
    public struct GrassTuft
    {
        public float3 Foot;          // chunk-local, on the chunk's own ground
        public float  Rise;          // from there to its parent's
        public float  Elevation;
        public int    Kind;          // 0 grass, 1 undergrowth
        public float  Size;          // 1 +- SizeVary: its biome's size is left out
        public float  Turn, Own;     // 0..1
        public float  Spare;         // how far inside the chance it is: near 0, another chunk's ground could tip it
    }

    // Where tufts stand (Docs/M7_Content_Plan.md, M7g, H1), as the compute shader has it, and what the tests hold
    // it to. As with rocks and trees, everything about one is hashed from its own cell, so it is the same tuft
    // whichever chunk carries it. SonomaGrassPlace.compute and SonomaGrass.hlsl repeat all of this in HLSL:
    // change them together.
    public static class GrassPlacement
    {
        public static float Draw(uint hash, uint k) => ScatterPlacement.Mix(hash + k * 0x9E3779B9u) * (1f / 4294967296f);

        // (grass, undergrowth), 0..1 and at most 1 together. Grass is the cover's (CoverFields.Evaluate) at the
        // drawn ground's slope, whose cosine this is, less what is drawn as cliff. Undergrowth takes what room it
        // leaves, most of all under trees and on wet ground.
        public static float2 Density(in BiomeWeights w, float forest, float wetness, float elevation, float cosine, in GrassParams p)
        {
            float c      = math.clamp(cosine, 1e-3f, 1f), slope = math.sqrt(1f - c * c) / c;
            float ground = Ramp(p.ShoreClear, p.ShoreFull, elevation) * (1f - Ramp(p.SlopeStart, p.SlopeEnd, slope)) * (1f - Ramp(p.CliffStart, p.CliffEnd, 1f - c));
            float grass  = Some((float)w.Blend(p.Grass) * ground * (1f - p.ForestShade * forest));
            float under  = Some((float)w.Blend(p.Under) * ground * math.saturate(p.UnderOpen + forest + p.UnderWet * wetness));
            return new float2(grass, math.min(under, 1f - grass));
        }

        static float Some(float density) => math.saturate((density - GrassParams.Least) / (1f - GrassParams.Least));

        static float Ramp(float a, float b, float x) { float t = math.saturate((x - a) / (b - a)); return t * t * (3f - 2f * t); }

        // Square metres to a cell under this node: by the node of the shallowest depth that carries grass, so that a
        // chunk and its parent agree about a cell they share. A cube face packs its cells closer at its corners.
        public static float CellArea(in SurfaceDef surface, in RootQuad root, NodeId node, in GrassParams p)
        {
            while (node.Depth > p.MinDepth) node = node.Parent;
            double span = 1L << p.CellDepth;
            return (float)(GrassParams.QuadArea(surface, root, 0.5 * (node.UMin + node.UMax), 0.5 * (node.VMin + node.VMax)) / span / span);
        }

        // The tuft of the chunk's cell (x, y), if one stands there. ground is the chunk's R x R vertices, up the
        // surface's there.
        public static bool Tuft(NativeArray<GrassGround> ground, int resolution, in NodeId node, int x, int y, float cellArea,
                                in MacroParams macro, in GrassParams p, float3 up, out GrassTuft t)
        {
            t = default;
            int    down = p.CellDepth - node.Depth;
            uint   h    = ScatterPlacement.Hash(new NodeId(node.Quad, p.CellDepth, (node.X << down) + x, (node.Y << down) + y), p.Seed);
            float  threshold = Draw(h, 0u), most = p.TuftsPerMetre * cellArea;
            float2 at = (new float2(x, y) + 0.02f + 0.96f * new float2(Draw(h, 1u), Draw(h, 2u))) * ((resolution - 1f) / (1 << down));
            int2   q  = math.min((int2)at, resolution - 2);
            float2 f  = at - q;
            // The mesh's own diagonal (ScatterPlacement.Ground).
            bool   east = f.x >= f.y;
            int    s0 = q.y * resolution + q.x, s1 = east ? s0 + 1 : s0 + resolution, s2 = s0 + resolution + 1;
            float  hi = east ? f.x : f.y, lo = east ? f.y : f.x;
            float3 w  = new float3(1f - hi, hi - lo, lo);
            GrassGround a = ground[s0], b = ground[s1], c = ground[s2];

            float2 climate = w.x * Biomes.UnpackClimate(a.Climate) + w.y * Biomes.UnpackClimate(b.Climate) + w.z * Biomes.UnpackClimate(c.Climate);
            float2 cover   = w.x * CoverFields.Unpack(a.Cover) + w.y * CoverFields.Unpack(b.Cover) + w.z * CoverFields.Unpack(c.Cover);
            float3 normal  = math.normalize(w.x * ScatterPlacement.UnpackNormal(a.Normal) + w.y * ScatterPlacement.UnpackNormal(b.Normal) +
                                            w.z * ScatterPlacement.UnpackNormal(c.Normal));
            t.Elevation    = w.x * a.Elevation + w.y * b.Elevation + w.z * c.Elevation;
            float2 density = most * Density(Biomes.Classify(climate.x, climate.y, macro), cover.x, cover.y, t.Elevation, math.dot(normal, up), p);
            t.Spare = density.x + density.y - threshold;
            if (t.Spare <= 0f) return false;

            t.Kind = threshold < density.x ? 0 : 1;
            t.Foot = w.x * a.Position + w.y * b.Position + w.z * c.Position;
            t.Rise = w.x * a.Rise + w.y * b.Rise + w.z * c.Rise;
            t.Turn = Draw(h, 3u);
            t.Own  = Draw(h, 4u);
            t.Size = 1f + p.SizeVary * (2f * Draw(h, 5u) - 1f);
            return true;
        }

        // -- Distance (H3) -------------------------------------------------------

        // Past ThinFrom metres blades grow wider and fewer, so that none is much under a pixel and a half and together they
        // hide the same ground. Which go is by each blade's own number, a little at a time.
        public const float ThinBand = 0.25f, FadeBand = 0.35f;
        public const int   Blades = 16;            // to a tuft, of both kinds

        public static float Share(float distance, float thinFrom) => math.min(1f, thinFrom / math.max(distance, 1e-3f));

        // What is left of a blade's width when this share of them is to stay. own is 0..1, the blade's.
        public static float Keep(float share, float own) => math.saturate((share * (1f + ThinBand) - own) / (share * ThinBand));

        // The mean of that over the blades, which the rest are widened by.
        public static float Kept(float share)
        {
            float most = share * (1f + ThinBand), over = math.max(most - 1f, 0f);
            return share + 0.5f * (share * ThinBand - over * over / (share * ThinBand));
        }

        // What is left of a tuft's height a share t of the way through the fade at the end of the reach, and the mean
        // of that over the tufts.
        public static float Standing(float own, float t) => math.saturate(((1f - FadeBand) * own + FadeBand - t) / FadeBand);

        public static float Left(float t)
        {
            float gone = Gone(t) - Gone(t - (1f - FadeBand));
            return math.saturate(1f - gone / (1f - FadeBand));
        }

        static float Gone(float x) { x = math.max(x, 0f); float most = math.min(x, FadeBand); return most * most / (2f * FadeBand) + x - most; }

        // -- The ground copies (H2) ---------------------------------------------

        // The chunk's own vertices out of its samples, and the sphere round each of its 4 x 4 blocks, whose radius
        // is 0 where nothing grows. False where nothing does on the whole chunk.
        public static bool Copy(NativeArray<double3> points, NativeArray<float3> normals, NativeArray<float> heights, NativeArray<uint> climates, NativeArray<ushort> covers,
                                NativeArray<double3> coarsePoints, NativeArray<float3> coarseNormals, NativeArray<float> coarseHeights,
                                in double3 anchor, int resolution, in MacroParams macro, in GrassParams p,
                                NativeArray<GrassGround> ground, NativeArray<float4> blocks)
        {
            int R = resolution, stride = R + 2, coarse = ChunkMeshLayout.CoarseGridSize(R), size = (R - 1) / GrassParams.Blocks;
            var grows = new NativeArray<bool>(R * R, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            for (int j = 0; j < R; j++)
            for (int i = 0; i < R; i++)
            {
                int    s = (j + 1) * stride + i + 1;
                float3 up = normals[s], at = ScatterPlacement.Local(points, normals, heights, anchor, s), n = VertexNormal(points, normals, heights, anchor, stride, s);
                ScatterPlacement.Ground(coarsePoints, coarseNormals, coarseHeights, anchor, coarse, 0.5 * i, 0.5 * j, out float3 parent, out _, out _);
                ground[j * R + i] = new GrassGround
                {
                    Position = at, Elevation = heights[s], Rise = math.dot(parent - at, up), Normal = ScatterPlacement.PackNormal(n),
                    Climate = climates[s], Cover = covers[s],
                };
                float2 climate = Biomes.UnpackClimate(climates[s]), cover = CoverFields.Unpack(covers[s]);
                grows[j * R + i] = math.any(Density(Biomes.Classify(climate.x, climate.y, macro), cover.x, cover.y, heights[s], math.dot(n, up), p) > 0f);
            }

            bool any = false;
            for (int by = 0; by < GrassParams.Blocks; by++)
            for (int bx = 0; bx < GrassParams.Blocks; bx++)
            {
                bool   some = false;
                float3 min = float.MaxValue, max = float.MinValue;
                for (int j = by * size; j <= (by + 1) * size; j++)
                for (int i = bx * size; i <= (bx + 1) * size; i++)
                {
                    var    g  = ground[j * R + i];
                    float3 to = g.Position + normals[(j + 1) * stride + i + 1] * g.Rise;
                    min   = math.min(min, math.min(g.Position, to));
                    max   = math.max(max, math.max(g.Position, to));
                    some |= grows[j * R + i];
                }
                blocks[by * GrassParams.Blocks + bx] = new float4(0.5f * (min + max), some ? 0.5f * math.distance(min, max) : 0f);
                any |= some;
            }
            grows.Dispose();
            return any;
        }

        // The mesh's own vertex normal (ChunkMeshJob.WriteTerrain).
        static float3 VertexNormal(NativeArray<double3> points, NativeArray<float3> normals, NativeArray<float> heights, in double3 anchor, int stride, int s)
        {
            float3 du = ScatterPlacement.Local(points, normals, heights, anchor, s + 1)      - ScatterPlacement.Local(points, normals, heights, anchor, s - 1);
            float3 dv = ScatterPlacement.Local(points, normals, heights, anchor, s + stride) - ScatterPlacement.Local(points, normals, heights, anchor, s - stride);
            float3 n  = math.cross(dv, du);
            if (math.dot(n, normals[s]) < 0f) n = -n;
            return math.normalizesafe(n, normals[s]);
        }
    }
}
