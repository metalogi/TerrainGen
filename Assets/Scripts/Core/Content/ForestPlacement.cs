using System.Runtime.InteropServices;
using Unity.Mathematics;
using Sonoma.Core.Generation;
using Sonoma.Core.Surface;

namespace Sonoma.Core.Content
{
    // One tree as SonomaForest.shader reads it, 16 bytes. Its place is from its tile's origin along the tile's
    // axes, on the ground its own chunk draws; Rise is from there up to the ground the chunk's parent draws,
    // and the shader goes from one to the other as the ground does (ScatterInstance).
    [StructLayout(LayoutKind.Sequential)]
    public struct ForestTree
    {
        public uint Place;      // along east, then north, 16 bits each
        public uint Height;     // along up, then the rise
        public uint Look;       // turn 8, size 8 (0 for no tree), density round it 8 (ForestParams.CanopyDensity), region of the chunk 4
        public uint Ground;     // tint 7, 7 and 6, then the ground's slope along east and north, 6 each

        public const int   Stride = 16;
        public const float Step = 0.002f;                   // metres
        public const float Furthest = 32767f * Step;        // 65.5 m either way
        public const float MostSize = 255f / 100f, MostTint = 2f, MostSlope = 1.5f;

        public static ForestTree Pack(float3 at, float rise, float turn01, float size, float density, int region, float3 tint, float2 slope)
        {
            uint3 t = (uint3)math.round(math.saturate(tint / MostTint) * new float3(127f, 127f, 63f));
            uint2 s = (uint2)math.round(math.saturate(slope / (2f * MostSlope) + 0.5f) * 62f);     // 31 is level
            return new ForestTree
            {
                Place  = Signed(at.x) | Signed(at.y) << 16,
                Height = Signed(at.z) | Signed(rise) << 16,
                Look   = (uint)(turn01 * 256f) & 255u | (uint)math.clamp(math.round(size * 100f), 1f, 255f) << 8 |
                         (uint)math.round(math.saturate(density / ForestCanopy.MostDensity) * 255f) << 16 | (uint)region << 24,
                Ground = t.x | t.y << 7 | t.z << 14 | s.x << 20 | s.y << 26,
            };
        }

        static uint Signed(float metres) => (uint)((int)math.round(math.clamp(metres, -Furthest, Furthest) / Step) + 32768) & 0xFFFFu;
        static float Metres(uint packed) => ((int)(packed & 0xFFFFu) - 32768) * Step;

        public bool   Stands  => (Look & 0xFF00u) != 0;
        public float3 At      => new float3(Metres(Place), Metres(Place >> 16), Metres(Height));      // east, north, up
        public float  Rise    => Metres(Height >> 16);
        public float  Turn    => (Look & 255u) / 256f;
        public float  Size    => (Look >> 8 & 255u) / 100f;
        public float  Density => (Look >> 16 & 255u) / 255f * ForestCanopy.MostDensity;
        public int    Region  => (int)(Look >> 24 & 15u);
        public float3 Tint    => new float3(Ground & 127u, Ground >> 7 & 127u, Ground >> 14 & 63u) / new float3(127f, 127f, 63f) * MostTint;
        public float2 Slope   => (new float2(Ground >> 20 & 63u, Ground >> 26 & 63u) / 62f - 0.5f) * (2f * MostSlope);
    }

    // A tile of 64 trees as the shader reads it, 48 bytes: tree k of the mesh is record k of the tile's 64.
    [StructLayout(LayoutKind.Sequential)]
    public struct ForestTile
    {
        public float3 Origin;        // chunk-local
        public float  Elevation;     // there, above the base surface: the morph factor flattens by it
        public float3 Up;
        public uint   Slot;          // the chunk's
        public float3 East;          // north is east x up, so a tree is turned and never mirrored
        public float  Spare;

        public const int Stride = 48, Trees = 64;

        public float3 North => math.cross(East, Up);
        public float3 Local(float3 at) => Origin + East * at.x + North * at.y + Up * at.z;
    }

    // The same tile as the culling job reads it.
    public struct ForestCullTile
    {
        public float3 Centre;        // chunk-local, of a sphere round all its trees at any morph
        public float  Radius;
        public uint   Regions;       // the regions of the chunk its trees stand in, a bit each
    }

    // What a placement job made of its chunk's trees.
    public struct ForestPlaced
    {
        public int    Tiles, Trees;
        public float3 Centre;        // of a chunk-local sphere round every tile's
        public float  Radius;
        public long   Ticks;         // of the job's time, the trees' share
    }

    // A tree the world may have, before the ground has said whether it stands.
    public struct ForestCandidate
    {
        public double U, V;          // on the cell's quad
        public double Threshold;     // it stands where the chance is above this
        public float  Size;          // times the biome's
        public float  Turn, Shade;   // 0..1
    }

    // Where trees stand (Docs/M7_Content_Plan.md, M7e). As with the rocks, everything about a tree is a pure
    // function of its own cell and the world, never of the chunk that carries it (ScatterPlacement).
    public static class ForestPlacement
    {
        // How much of its cell, each way, a tree may stand in. Enough that the cells do not show: what is left
        // of the grid is (sin(pi x 0.9) / (pi x 0.9)) squared, a hundredth. And no two trunks in one place.
        public const double Spread = 0.9;

        // A chunk's trees are told apart by which sixteenth of it they stand in, so that a hidden parent can
        // go on drawing those of a child, or of a child's child, whose own are not there yet.
        public const int  RegionsAcross = 4;
        public const uint AllRegions = 0xFFFFu;

        public static ForestCandidate Candidate(in NodeId cell, in ForestParams p)
        {
            uint h = ScatterPlacement.Hash(cell, p.Seed);
            const double Edge = 0.5 * (1.0 - Spread);
            return new ForestCandidate
            {
                Threshold = ScatterPlacement.Draw(h, 0u),
                U = math.lerp(cell.UMin, cell.UMax, Edge + Spread * ScatterPlacement.Draw(h, 1u)),
                V = math.lerp(cell.VMin, cell.VMax, Edge + Spread * ScatterPlacement.Draw(h, 2u)),
                Size  = math.lerp(p.SizeMin, p.SizeMax, (float)ScatterPlacement.Draw(h, 3u)),
                Turn  = (float)ScatterPlacement.Draw(h, 4u),
                Shade = (float)ScatterPlacement.Draw(h, 5u),
            };
        }

        // Which of the mesh's 64 trees stands in this cell of the tile: each of them in one, and in another
        // order in every tile.
        public static int MeshTree(in NodeId tile, int x, int y, in ForestParams p) =>
            ((x & 7) | (y & 7) << 3) ^ (int)(ScatterPlacement.Hash(tile, p.Seed) >> 26);

        // The chance that a cell of a tile has a tree. Stands gather half-open forest and leave the full and
        // the bare alone, and their noise is zero-mean, so the mean stays the density. area is TileArea: a
        // tile with less ground than its fellows has fewer trees on it.
        public static double Chance(double density, double noise, double area, in ForestParams p) =>
            area * math.saturate(density + p.StandStrength * 4.0 * density * (1.0 - density) * noise);

        // The most it could be, whatever the noise.
        public static double MostChance(double density, double area, in ForestParams p) => Chance(density, 1.0, area, p);

        // The tile's ground against that of one in the middle of a quad, where a cube's face packs its nodes
        // least. 0.71 at the middle of the face's edge.
        public static double TileArea(in SurfaceDef surface, in RootQuad root, in NodeId tile, in ForestParams p)
        {
            double3 middle = SurfaceMath.SurfacePoint(surface, root, 0.5 * (tile.UMin + tile.UMax), 0.5 * (tile.VMin + tile.VMax));
            SurfaceMath.SurfaceTangents(surface, tile.Quad, middle, out double3 du, out double3 dv);
            return math.min(math.length(math.cross(du, dv)) / p.QuadArea, 1.0);
        }

        // Up to about +-1, zero-mean. Read at the corners of blocks of 4 x 4 cells, two depths above them, and
        // between those.
        public static double Stands(in double3 surfacePoint, in ForestParams p)
        {
            double sum = 0.0, power = 0.0, amplitude = 1.0, frequency = p.StandFrequency;
            for (int k = 0; k < p.StandOctaves; k++)
            {
                sum       += amplitude * LatticeNoise.Gradient3D(surfacePoint * frequency, p.StandSeed + (uint)k);
                power     += amplitude * amplitude;
                amplitude *= 0.7;
                frequency *= 2.0;
            }
            return p.StandOctaves > 0 ? sum / math.sqrt(power) : 0.0;
        }

        // Which sixteenth of the node a point of it is in.
        public static int Region(in NodeId node, double u, double v)
        {
            int2 at = math.clamp((int2)math.floor((new double2(u, v) * node.Span - new double2(node.X, node.Y)) * RegionsAcross), 0, RegionsAcross - 1);
            return at.x + RegionsAcross * at.y;
        }

        // Which of an ancestor's sixteenths a node covers; none where it is not its child or its child's.
        public static uint RegionsUnder(in NodeId node, in NodeId ancestor)
        {
            int up = node.Depth - ancestor.Depth;
            if (node.Quad != ancestor.Quad || up < 0 || up > 2 || node.X >> up != ancestor.X || node.Y >> up != ancestor.Y) return 0u;
            int  side = RegionsAcross >> up, x0 = (node.X - (ancestor.X << up)) * side, y0 = (node.Y - (ancestor.Y << up)) * side;
            uint bits = 0u;
            for (int y = y0; y < y0 + side; y++)
            for (int x = x0; x < x0 + side; x++) bits |= 1u << (x + RegionsAcross * y);
            return bits;
        }
    }
}
