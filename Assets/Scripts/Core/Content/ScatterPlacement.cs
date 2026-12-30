using System.Runtime.InteropServices;
using Unity.Collections;
using Unity.Mathematics;
using Sonoma.Core.Generation;
using Sonoma.Core.Surface;

namespace Sonoma.Core.Content
{
    // One placed thing as SonomaScatter.shader reads it: 48 bytes, its struct of the same name.
    //
    // It carries two ground points, the one the chunk that carries it draws and the one that chunk's
    // parent draws, and the shader blends them by the chunk's own morph factor there (M7a, C4). So it
    // stays on the ground through every morph, and a child fully morphed has it where its parent does.
    [StructLayout(LayoutKind.Sequential)]
    public struct ScatterInstance
    {
        public float3 Fine;          // chunk-local, like the chunk's vertices
        public float  Elevation;     // at Fine: the morph factor flattens by it (LodVertical)
        public float3 Coarse;
        public float  Size;          // metres across
        public uint   FineNormal, CoarseNormal;   // the ground's (ScatterPlacement.PackNormal)
        public uint   Climate;       // Biomes.PackClimate
        public uint   Bits;          // chunk slot, 14 bits; layer, 3; turn about the up, 15

        public const int Stride = 48;
        public const int SlotBits = 14, LayerBits = 3, TurnBits = 15;
        public const int MaxSlots = 1 << SlotBits, MaxLayers = 1 << LayerBits;

        public static uint Pack(int slot, int layer, float turn01) =>
            (uint)slot | ((uint)layer << SlotBits) | ((uint)(turn01 * ((1 << TurnBits) - 1)) << (SlotBits + LayerBits));

        public int   Slot  => (int)(Bits & (MaxSlots - 1));
        public int   Layer => (int)((Bits >> SlotBits) & (MaxLayers - 1));
        public float Turn  => (Bits >> (SlotBits + LayerBits)) / (float)((1 << TurnBits) - 1);
    }

    // The same thing as the culling job reads it.
    public struct ScatterCullInstance
    {
        public float3 Centre;        // chunk-local, half way between its two ground points
        public float  Reach;         // from there to its furthest point, at any morph
        public float  Size;
        public int    LayerVariant;  // layer * 256 + variant
    }

    // What there is to know at a lattice point, and between them.
    public struct ScatterSite
    {
        public float3 Cover;
        public float  Slope;
        public float2 Climate;       // degrees C at the ground, moisture

        public static ScatterSite Lerp(in ScatterSite a, in ScatterSite b, float t) => new ScatterSite
        {
            Cover = math.lerp(a.Cover, b.Cover, t), Slope = math.lerp(a.Slope, b.Slope, t), Climate = math.lerp(a.Climate, b.Climate, t),
        };
    }

    // A thing the world has, before any chunk carries it.
    public struct ScatterCandidate
    {
        public double U, V;          // on the cell's quad
        public double Threshold;     // it stands where the chance is above this
        public float  Size, Turn;
        public int    Variant;
    }

    // Where things stand (Docs/M7_Content_Plan.md, M7d). Everything about one -- whether it is there,
    // where, how large, which way round -- is a pure function of its own cell, the layer and the world,
    // never of the chunk that happens to carry it, so it is the same thing through every LOD, eviction
    // and visit. Only the ground under it comes from the chunk (Stand).
    public static class ScatterPlacement
    {
        // Murmur3's finaliser. A plain linear hash of X and Y draws lines across the world.
        public static uint Mix(uint h)
        {
            h ^= h >> 16; h *= 0x85EBCA6Bu;
            h ^= h >> 13; h *= 0xC2B2AE35u;
            return h ^ (h >> 16);
        }

        public static uint Hash(in NodeId cell, uint seed)
        {
            uint h = Mix(seed ^ ((uint)cell.Quad * 0x9E3779B9u) ^ ((uint)cell.Depth << 24));
            h = Mix(h + (uint)cell.X * 0x9E3779B1u);
            return Mix(h ^ ((uint)cell.Y * 0x85EBCA77u));
        }

        static double Draw(uint hash, uint k) => Mix(hash + k * 0x9E3779B9u) * (1.0 / 4294967296.0);

        // The cell's one candidate. It stays a fiftieth of the cell inside its edges, so its (u, v)
        // rounds into no other cell's, and exactly one of the chunks deeper than the cell has it.
        public static ScatterCandidate Candidate(in NodeId cell, in ScatterLayer layer)
        {
            uint h = Hash(cell, layer.Seed);
            return new ScatterCandidate
            {
                Threshold = Draw(h, 0u),
                U = math.lerp(cell.UMin, cell.UMax, 0.02 + 0.96 * Draw(h, 1u)),
                V = math.lerp(cell.VMin, cell.VMax, 0.02 + 0.96 * Draw(h, 2u)),
                Size = math.lerp(layer.SizeMin, layer.SizeMax, (float)math.pow(Draw(h, 3u), layer.SizeBias)),
                Turn = (float)Draw(h, 4u),
                Variant = math.min((int)(Draw(h, 5u) * layer.Variants), layer.Variants - 1),
            };
        }

        // The largest chance anywhere, which a candidate has to beat before anything is evaluated.
        public static double MostChance(in ScatterLayer layer) => layer.Chance * (1.0 + layer.ClusterStrength);

        // The chance that a candidate at this base point stands. The clusters are zero-mean, so they
        // gather things without adding any.
        public static double Chance(in ScatterLayer layer, in ScatterSite site, in double3 surfacePoint)
        {
            double chance = layer.Chance * math.saturate(site.Cover[layer.Field])
                          * (1.0 - math.smoothstep(layer.SlopeStart, layer.SlopeEnd, site.Slope));
            if (layer.ClusterStrength > 0f && chance > 0.0)
                chance *= 1.0 + layer.ClusterStrength * LatticeNoise.Gradient3D(surfacePoint * layer.ClusterFrequency, layer.Seed);
            return chance;
        }

        // The site at a lattice point. Its own depth and band limit, whatever chunk asks.
        public static ScatterSite SiteAt<T>(T texels, in MacroParams macro, in HeightParams p, in SurfaceDef surface, in RootQuad root,
                                            in ScatterLattice lattice, int quad, int x, int y)
            where T : struct, IMacroTexels
        {
            double  span = 1L << lattice.Depth, u = x / span, v = y / span;
            double3 at   = SurfaceMath.SurfacePoint(surface, root, u, v);
            var s = SurfaceSite.At(texels, macro, p, quad, u, v, at, lattice.Depth, lattice.MaxOctave, false);
            return new ScatterSite { Cover = s.Cover, Slope = s.Slope, Climate = new float2(s.Temperature, s.Moisture) };
        }

        // The ground a chunk draws at (x, y) of its grid of cells: a point, the elevation there and the
        // triangle's normal. The mesh's own positions (ChunkMeshJob.Local) and its own diagonal,
        // (i00, i11, i10) and (i00, i01, i11), so the point is on the drawn mesh and not near it.
        // stride is the sampled grid's width, which has a border of one all round, in both grids.
        public static void Ground(NativeArray<double3> points, NativeArray<float3> normals, NativeArray<float> heights,
                                  double3 anchor, int stride, double x, double y,
                                  out float3 position, out float elevation, out float3 normal)
        {
            int cells = stride - 3;
            int i = math.clamp((int)math.floor(x), 0, cells - 1), j = math.clamp((int)math.floor(y), 0, cells - 1);
            float fx = (float)(x - i), fy = (float)(y - j);
            int s00 = (j + 1) * stride + i + 1, s11 = s00 + stride + 1;
            bool east = fx >= fy;
            int  mid  = east ? s00 + 1 : s00 + stride;
            float a = east ? fx : fy, b = east ? fy : fx;   // along the first edge, then the second

            float3 p0 = Local(points, normals, heights, anchor, s00), p1 = Local(points, normals, heights, anchor, mid),
                   p2 = Local(points, normals, heights, anchor, s11);
            position  = p0 + a * (p1 - p0) + b * (p2 - p1);
            elevation = heights[s00] + a * (heights[mid] - heights[s00]) + b * (heights[s11] - heights[mid]);
            float3 n = math.cross(p1 - p0, p2 - p0);
            if (math.dot(n, normals[s00]) < 0f) n = -n;
            normal = math.normalizesafe(n, normals[s00]);
        }

        static float3 Local(NativeArray<double3> points, NativeArray<float3> normals, NativeArray<float> heights, double3 anchor, int s) =>
            (float3)(points[s] + (double3)(normals[s] * heights[s]) - anchor);

        // Ten bits a component, x lowest: a tenth of a degree, for a tilt.
        public static uint PackNormal(float3 n)
        {
            uint3 q = (uint3)math.round((math.clamp(n, -1f, 1f) * 0.5f + 0.5f) * 1023f);
            return q.x | (q.y << 10) | (q.z << 20);
        }

        public static float3 UnpackNormal(uint packed) =>
            math.normalize(new float3(packed & 1023u, (packed >> 10) & 1023u, (packed >> 20) & 1023u) / 1023f * 2f - 1f);
    }
}
