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
        public uint   Bits;          // chunk slot, 14 bits; layer, 3; turn about the up, 8; the forest's density, 7

        public const int Stride = 48;
        public const int SlotBits = 14, LayerBits = 3, TurnBits = 8, ForestBits = 7;
        public const int MaxSlots = 1 << SlotBits, MaxLayers = 1 << LayerBits;

        public static uint Pack(int slot, int layer, float turn01, float forest) =>
            (uint)slot | ((uint)layer << SlotBits) | ((uint)(turn01 * (1 << TurnBits)) & ((1u << TurnBits) - 1u)) << (SlotBits + LayerBits) |
            (uint)math.round(math.saturate(forest) * ((1 << ForestBits) - 1)) << (SlotBits + LayerBits + TurnBits);

        public int   Slot  => (int)(Bits & (MaxSlots - 1));
        public int   Layer => (int)((Bits >> SlotBits) & (MaxLayers - 1));
        public float Turn  => ((Bits >> (SlotBits + LayerBits)) & ((1u << TurnBits) - 1u)) / (float)(1 << TurnBits);
        public float Forest => (Bits >> (SlotBits + LayerBits + TurnBits)) / (float)((1 << ForestBits) - 1);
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
        public float  Height;        // above the base surface
        public float  Slope;
        public float  Valley;        // -1 on a top, 0 on even ground, 1 on a deep valley's floor
        public float2 Climate;       // degrees C at the ground, moisture

        public static ScatterSite Lerp(in ScatterSite a, in ScatterSite b, float t) => new ScatterSite
        {
            Cover = math.lerp(a.Cover, b.Cover, t), Slope = math.lerp(a.Slope, b.Slope, t), Valley = math.lerp(a.Valley, b.Valley, t),
            Climate = math.lerp(a.Climate, b.Climate, t), Height = math.lerp(a.Height, b.Height, t),
        };
    }

    // A thing the world may have, before the ground has said whether it stands and how large.
    public struct ScatterCandidate
    {
        public double U, V;          // on the cell's quad
        public double Threshold;     // it stands where the chance is above this
        public float  SizeDraw;      // 0..1: where among its layer's sizes it is
        public float  Turn;
        public float  Company;       // 0..1: how much gathers round it
        public int    Variant;
    }

    // A thing that others gather round, and what turns a step in its quad's (u, v) into metres.
    public struct ScatterCentre
    {
        public int     Quad;
        public double  U, V;
        public double3 Point, Du, Dv;   // on the base surface
        public float   Size, Company;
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

        public static double Draw(uint hash, uint k) => Mix(hash + k * 0x9E3779B9u) * (1.0 / 4294967296.0);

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
                SizeDraw = (float)Draw(h, 3u),
                Turn = (float)Draw(h, 4u),
                Variant = math.min((int)(Draw(h, 5u) * layer.Variants), layer.Variants - 1),
                Company = (float)Draw(h, 6u),
            };
        }

        // What Near gives for a place inside the thing itself, within this many of its sizes of its middle,
        // where nothing is to stand.
        public const float Buried = 2f, BuriedWithin = 0.35f;

        // The largest chance anywhere this near to what the layer gathers round, which a candidate has to
        // beat before the ground is read.
        public static double MostChance(in ScatterLayer layer, float near) =>
            layer.Chance * (math.exp2(math.abs((double)layer.ValleyDensity)) + layer.GroupDensity * near);

        // The chance that a candidate at this base point stands. Two terms: what lies there for the
        // ground's sake, by cover, valley and patch, and what came with the thing it gathers round (near,
        // 0..1), which is there because that is. A steep slope sheds both.
        public static double Chance(in ScatterLayer layer, in ScatterLattice lattice, in ScatterSite site, in double3 surfacePoint, float near)
        {
            if (!Terms(layer, site, near, out double holds, out double alone)) return 0.0;
            return ChanceIn(layer, holds, alone, near, Patched(layer, lattice) ? Patch(lattice, surfacePoint) : 1.0);
        }

        // Whether the candidate stands: Threshold < Chance to the bit, without the patch noise wherever
        // the thick of a patch would not carry it or the ground between patches already does. The noise is
        // most of a stone's cost. Each step from the patch to the chance only rises with it, rounding
        // included, so the two ends bound every value between.
        public static bool Stands(in ScatterLayer layer, in ScatterLattice lattice, in ScatterSite site, in double3 surfacePoint, float near, double threshold)
        {
            if (!Terms(layer, site, near, out double holds, out double alone)) return threshold < 0.0;
            if (threshold >= ChanceIn(layer, holds, alone, near, 1.0)) return false;
            if (!Patched(layer, lattice) || threshold < ChanceIn(layer, holds, alone, near, 0.0)) return true;
            return threshold < ChanceIn(layer, holds, alone, near, Patch(lattice, surfacePoint));
        }

        static bool Patched(in ScatterLayer layer, in ScatterLattice lattice) => layer.PatchStrength > 0f && lattice.PatchOctaves > 0;

        static bool Terms(in ScatterLayer layer, in ScatterSite site, float near, out double holds, out double alone)
        {
            double cover = math.saturate(site.Cover[layer.Field]);
            holds = 1.0 - math.smoothstep(layer.SlopeStart, layer.SlopeEnd, site.Slope);
            alone = 0.0;
            if (near >= Buried || !(cover * holds > 0.0)) return false;
            alone = cover * math.exp2((double)layer.ValleyDensity * site.Valley);
            return true;
        }

        static double ChanceIn(in ScatterLayer layer, double holds, double alone, float near, double patch) =>
            layer.Chance * holds * (alone * math.lerp(1.0 - layer.PatchStrength, 1.0, patch) + (double)layer.GroupDensity * near);

        // 1 in the thick of a patch and 0 between them: the same patches for every layer, so that where
        // one has gathered they all have.
        public static double Patch(in ScatterLattice lattice, in double3 surfacePoint) =>
            math.smoothstep(lattice.PatchFrom, lattice.PatchTo, PatchNoise(lattice, surfacePoint));

        // Several sizes of patch, because one alone shows the noise's own even spacing. Scaled to one
        // spread whatever their number.
        public static double PatchNoise(in ScatterLattice lattice, in double3 surfacePoint)
        {
            double sum = 0.0, power = 0.0, amplitude = 1.0, frequency = lattice.PatchFrequency;
            for (int k = 0; k < lattice.PatchOctaves; k++)
            {
                sum       += amplitude * LatticeNoise.Gradient3D(surfacePoint * frequency, lattice.PatchSeed + (uint)k);
                power     += amplitude * amplitude;
                amplitude *= 0.7;
                frequency *= 2.0;
            }
            return sum / math.sqrt(power);
        }

        // How large a candidate is where it stands. The spread of its layer's sizes leans to the large on a
        // valley's floor and beside what it gathers round, and to the small on a top and on a slope.
        public static float Size(in ScatterLayer layer, in ScatterCandidate c, in ScatterSite site, float near) =>
            SizeAt(layer, c, site.Valley + math.min(near, 1f) - math.smoothstep(layer.SlopeStart, layer.SlopeEnd, site.Slope));

        // The largest it could be anywhere.
        public static float MostSize(in ScatterLayer layer, in ScatterCandidate c) => SizeAt(layer, c, layer.SizeByPlace < 0f ? -2f : 2f);

        static float SizeAt(in ScatterLayer layer, in ScatterCandidate c, float place) =>
            math.lerp(layer.SizeMin, layer.SizeMax, (float)math.pow((double)c.SizeDraw, layer.SizeBias * math.exp2(-(double)layer.SizeByPlace * place)));

        // How far from a thing's middle what gathers round it reaches. Some have a wide company, and some
        // hardly any.
        public static double Reach(in ScatterLayer layer, float size, float company) => size * layer.GroupReach * (0.4 + 0.6 * company);

        // How near a point this far from a thing's middle is, for the layer that gathers round it: 1 against
        // its side, 0 where its company ends, and Buried inside it.
        public static float Near(in ScatterLayer layer, in ScatterCentre c, double distance)
        {
            if (distance < (double)BuriedWithin * c.Size) return Buried;
            double reach = Reach(layer, c.Size, c.Company), side = 0.5 * c.Size;
            if (distance >= reach) return 0f;
            double t = math.saturate((reach - distance) / math.max(reach - side, 1e-6));
            return (float)(t * t);
        }

        // Metres from the thing to a point, the same bits whichever chunk asks. On one quad by the quad's
        // own tangents, exact enough over tens of metres and far cheaper than a surface point; between two
        // quads by the points themselves.
        public static double Distance(in ScatterCentre c, int quad, double u, double v, in double3 surfacePoint) =>
            quad == c.Quad ? math.length(c.Du * (u - c.U) + c.Dv * (v - c.V)) : math.distance(surfacePoint, c.Point);

        public static ScatterCentre Centre(in SurfaceDef surface, int quad, in ScatterCandidate c, in double3 surfacePoint, float size)
        {
            SurfaceMath.SurfaceTangents(surface, quad, surfacePoint, out double3 du, out double3 dv);
            return new ScatterCentre { Quad = quad, U = c.U, V = c.V, Point = surfacePoint, Du = du, Dv = dv, Size = size, Company = c.Company };
        }

        // Half the box in (u, v) round a disc of this radius. A cube face's grid lines are not square.
        public static double2 Extent(in double3 du, in double3 dv, double radius)
        {
            double area = math.length(math.cross(du, dv));
            return new double2(math.length(dv), math.length(du)) * (radius / area);
        }

        // The site at a lattice point. Its own depth and band limit, whatever chunk asks.
        public static ScatterSite SiteAt<T>(T texels, in MacroParams macro, in HeightParams p, in SurfaceDef surface, in RootQuad root,
                                            in ScatterLattice lattice, int quad, int x, int y)
            where T : struct, IMacroTexels
        {
            double  span = 1L << lattice.Depth, u = x / span, v = y / span;
            double3 at   = SurfaceMath.SurfacePoint(surface, root, u, v);
            var s = SurfaceSite.At(texels, macro, p, quad, u, v, at, lattice.Depth, lattice.MaxOctave, false);
            // The cover's rock is bare cliff as much as loose stone, and grows with the slope. What lies on
            // a slope is the layer's own to say, so the rock here is level ground's.
            float3 cover = s.Cover;
            cover.y = CoverFields.Evaluate(at, -1, s.Height, 0f, s.Wetness, s.Temperature, s.Weights, macro.Cover, p).y;
            var site = new ScatterSite { Cover = cover, Height = s.Height, Slope = s.Slope, Climate = new float2(s.Temperature, s.Moisture) };
            if (lattice.ValleyScale > 0.0)
            {
                // Against the ground a coarser chunk draws here: what is left is the hills and valleys too
                // narrow for it, the gullies and the eroded channels among them.
                var    m     = TerrainHeightFunction.Macro(texels, macro, p, quad, macro.Layout.MacroLevel(lattice.BroadDepth), u, v, lattice.BroadOctave);
                double below = ((double)TerrainHeightFunction.Height(at, lattice.BroadOctave, m, p) - s.Height) * lattice.ValleyScale;
                site.Valley = (float)(below / math.sqrt(1.0 + below * below));
            }
            return site;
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

        internal static float3 Local(NativeArray<double3> points, NativeArray<float3> normals, NativeArray<float> heights, double3 anchor, int s) =>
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
