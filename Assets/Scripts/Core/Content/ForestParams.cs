using System;
using Unity.Mathematics;
using Sonoma.Core.Generation;
using Sonoma.Core.Surface;

namespace Sonoma.Core.Content
{
    // How trees are placed, as configured: what a ForestSettings holds, as a plain struct so pure code and
    // the tests can build one (Docs/M7_Content_Plan.md, M7e).
    public struct ForestConfig
    {
        public double TileWidth;             // metres; the nearest depth of node is the tile
        public int    DepthsUp;              // chunks this many depths above the tile's still carry trees
        public float  SizeMin, SizeMax;      // times the biome's own
        public float  Vary;                  // of a tree's brightness, either way
        public double StandWavelength;       // metres, the widest stands; 0 for none
        public int    StandOctaves;
        public float  StandStrength;
        public float  ClearOf;               // no tree in a rock of a layer that has larger ones than this, metres
        public uint   Seed;
    }

    // What a biome makes of its trees.
    public struct ForestBiome
    {
        public float3 Tint;                  // times the tile's own colours, 0..2, linear
        public float  Size;
    }

    // The same, resolved for one world. Blittable, and default is no forest.
    public struct ForestParams
    {
        public const int CellsDown = 3;      // a tile is 8 cells across

        public bool   Enabled;
        public int    TileDepth, CellDepth;
        public float  Canopy;                // cells to one of the canopy table's: its density is the forest's times this
        public int    MinDepth;              // the shallowest chunk that carries trees
        public int    MaxDepth;              // the world's deepest: a tree by the sea reads the ground at it
        public double QuadArea;              // of a root quad by its scale at its middle, square metres
        public float  Range;                 // metres: nearer than this the ground is always a chunk with trees
        // The trees shrink away one by one from this share of the range to all of it, and the ground takes
        // their place, drawn with crowns of its own (SonomaForest.hlsl).
        public const float FarBand = 0.5f;
        // Each tree changes level at its own distance, over the last this share of the way to where the level
        // ends (SonomaForest.hlsl has it too).
        public const float SwapBand = 0.2f;
        public float  SizeMin, SizeMax, Vary, StandStrength, ClearOf;
        public double StandFrequency;
        public int    StandOctaves;          // 0 for none
        public uint   Seed, StandSeed;
        public float  ShoreBand;             // metres past the forest's shore range within which a tree looks for itself
        public float  Reach, Top;            // the mesh's furthest from a tree's base, along the ground and up it
        public float4x2 TintR, TintG, TintB, Size;     // by biome slot, laid out as MacroParams' tables

        // A cell's ground at a quad's middle, where it is largest, in square metres.
        public double CellArea => QuadArea / ((double)(1L << CellDepth) * (1L << CellDepth));

        // What the canopy table is read at: the trees to one of its cells, a tree that is half as large
        // counting for a quarter. size is the biome's, since the table was baked over the spread of the rest.
        public float CanopyDensity(float density, float size) => density * Canopy * size * size;

        // Tiles inside a chunk, which is how many it can carry at most.
        public int Tiles(int depth) => !Enabled || depth < MinDepth ? 0 : TileDepth <= depth ? 1 : 1 << (2 * (TileDepth - depth));

        // splitDistance is a depth's (LodMath), lattice the scatter's, and meshReach and meshTop the tile's.
        //
        // The tile's depth goes by a node's real width at a quad's middle, and not by S0, which is a root
        // quad's diagonal: on the rings that is 1.4 widths.
        public static ForestParams Create(in ForestConfig c, in SurfaceDef surface, in RootQuad root, in HeightParams hp, in ScatterLattice lattice,
                                          int maxDepth, Func<int, double> splitDistance, ForestBiome[] biomes, float meshReach, float meshTop)
        {
            if (!(c.TileWidth > 0.0) || !math.isfinite(c.TileWidth))
                throw new ArgumentOutOfRangeException(nameof(c), "ForestParams: the tile width must be finite and positive.");
            if (c.DepthsUp < 0 || c.DepthsUp > 3)
                throw new ArgumentOutOfRangeException(nameof(c), "ForestParams: the depths above the tile's must be in 0..3.");
            if (!(c.SizeMin > 0f) || !(c.SizeMax >= c.SizeMin) || !(c.SizeMax <= 2f) || !(c.Vary >= 0f && c.Vary <= 1f))
                throw new ArgumentOutOfRangeException(nameof(c), "ForestParams: the sizes must be positive, in order and at most 2, and the variation in 0..1.");
            if (!(c.StandWavelength >= 0.0) || !math.isfinite(c.StandWavelength) || c.StandOctaves < 0 || c.StandOctaves > 4 ||
                !(c.StandStrength >= 0f && c.StandStrength <= 1f))
                throw new ArgumentOutOfRangeException(nameof(c),
                    "ForestParams: the stands' wavelength must be finite and not negative, their octaves in 0..4 and their strength in 0..1.");
            if (!(c.ClearOf >= 0f)) throw new ArgumentOutOfRangeException(nameof(c), "ForestParams: ClearOf must not be negative.");
            if (biomes == null || biomes.Length < 1 || biomes.Length > Biomes.MaxBiomes)
                throw new ArgumentOutOfRangeException(nameof(biomes), "ForestParams: trees need one to eight biomes to take their tint and size from.");

            SurfaceMath.SurfaceTangents(surface, root.Index, SurfaceMath.SurfacePoint(surface, root, 0.5, 0.5), out double3 du, out double3 dv);
            double area = math.length(math.cross(du, dv)), width = math.sqrt(area);
            int tile = 0;
            while (width / (1L << tile) > c.TileWidth * math.SQRT2_DBL) tile++;
            if (tile + CellsDown > NodeId.MaxAddressableDepth)
                throw new ArgumentOutOfRangeException(nameof(c), "ForestParams: the tile's cells are deeper than a node can be addressed.");

            var p = new ForestParams
            {
                Enabled = true, TileDepth = tile, CellDepth = tile + CellsDown, MinDepth = math.clamp(tile - c.DepthsUp, 0, maxDepth), MaxDepth = maxDepth,
                QuadArea = area, SizeMin = c.SizeMin, SizeMax = c.SizeMax, Vary = c.Vary, ClearOf = c.ClearOf,
                Seed = ScatterPlacement.Mix(c.Seed + ScatterPlacement.Mix(hp.Seed ^ 0x7EE5u)), StandSeed = ScatterPlacement.Mix(hp.Seed ^ 0x57A2D5u),
                // The ground strays from the straight line between two lattice points by a share of the way.
                ShoreBand = (float)(0.25 * hp.S0 / (1L << lattice.Depth)), Reach = meshReach, Top = meshTop,
            };
            p.Canopy = (float)(ForestCanopy.Cell * ForestCanopy.Cell / p.CellArea);
            // A chunk of the depth above is drawn only beyond its own split distance.
            p.Range = p.MinDepth > 0 ? (float)splitDistance(p.MinDepth - 1) : 1e9f;
            if (c.StandWavelength > 0.0 && c.StandOctaves > 0 && c.StandStrength > 0f)
            {
                p.StandFrequency = 1.0 / c.StandWavelength;
                p.StandOctaves   = c.StandOctaves;
                p.StandStrength  = c.StandStrength;
            }
            for (int b = 0; b < biomes.Length; b++)
            {
                var t = biomes[b];
                if (!math.all(t.Tint >= 0f) || !math.all(t.Tint <= 2f) || !(t.Size > 0f && t.Size <= 2f))
                    throw new ArgumentOutOfRangeException(nameof(biomes), "ForestParams: a biome's tree tint must be in 0..2 and its tree size above 0 and at most 2.");
                p.TintR[b >> 2][b & 3] = t.Tint.x; p.TintG[b >> 2][b & 3] = t.Tint.y; p.TintB[b >> 2][b & 3] = t.Tint.z;
                p.Size[b >> 2][b & 3]  = t.Size;
            }
            return p;
        }

        // (tint, size) by the biomes at a place.
        public float4 Look(in BiomeWeights w) =>
            (float4)new double4(w.Blend(TintR), w.Blend(TintG), w.Blend(TintB), w.Blend(Size));
    }
}
