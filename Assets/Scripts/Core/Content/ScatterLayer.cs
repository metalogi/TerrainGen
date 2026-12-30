using System;
using Unity.Mathematics;
using Sonoma.Core.Generation;
using Sonoma.Core.Surface;

namespace Sonoma.Core.Content
{
    // The cover field a layer grows by (CoverFields), in its component order.
    public enum CoverField { Forest = 0, Rock = 1, Grass = 2 }

    // One kind of thing scattered over the ground, as configured: what a ScatterLayerSettings holds, as
    // a plain struct so pure code and the tests can build one (Docs/M7_Content_Plan.md, M7d).
    public struct ScatterLayerConfig
    {
        public CoverField Field;
        public double     CellSize;             // metres: one candidate to a cell at most this wide
        public float      Density;              // to a square metre where the cover is 1
        public float      SizeMin, SizeMax;     // metres across
        public float      SizeBias;             // 1 spreads the sizes evenly, more makes small ones commoner
        public float      SlopeStart, SlopeEnd; // thins from one and is gone at the other, metres per metre
        public double     ClusterWavelength;    // metres; 0 for none
        public float      ClusterStrength;      // 0..1, how far the clusters move the density
        public float      Align;                // 0 stands along the local up, 1 square to the ground
        public float      Sink;                 // of its size, how far its base goes into the ground
        public double     DrawDistance;         // metres, of the largest; smaller ones go sooner, by size
        public uint       Seed;
    }

    // The same, resolved for one world. Blittable.
    public struct ScatterLayer
    {
        public int    Field;
        public int    CellDepth;                // a candidate's cell is a node of this depth
        public int    MinDepth;                 // the shallowest chunk that carries the layer
        public double Chance;                   // that a cell holds one, where the cover is 1 and no cluster moves it
        public float  SizeMin, SizeMax, SizeBias, SlopeStart, SlopeEnd, Align, Sink;
        public double ClusterFrequency;
        public float  ClusterStrength;
        public float  DrawDistance;
        // Metres of distance to a metre of size, past which a thing is not drawn.
        public float  DrawPerSize => DrawDistance / SizeMax;
        public uint   Seed;
        public int    Variants;

        // s0 is a root quad's nominal size, splitDistance a depth's (LodMath), and worldSeed the terrain's.
        //
        // MinDepth is the first depth whose chunks are drawn nearer than DrawDistance. A chunk at depth d is
        // drawn only beyond SplitDistance(d), inside which its children are, so one shallower would carry
        // rocks nobody sees. Where a depth would be carried for the last stretch alone, under a third of the
        // distance, the layer is drawn only as far as that depth's SplitDistance instead: on the narrow
        // ring, stones drawn to 150 m would have put hundreds more on every 46 m chunk for the last 13.
        public static ScatterLayer Create(in ScatterLayerConfig c, double s0, int maxDepth,
                                          Func<int, double> splitDistance, uint worldSeed, int variants)
        {
            if (!(c.CellSize > 0.0) || !math.isfinite(c.CellSize))
                throw new ArgumentOutOfRangeException(nameof(c), "ScatterLayer: the cell size must be finite and positive.");
            if (!(c.SizeMin > 0f) || !(c.SizeMax >= c.SizeMin) || !math.isfinite(c.SizeMax) || !(c.SizeBias > 0f))
                throw new ArgumentOutOfRangeException(nameof(c),
                    "ScatterLayer: the sizes must be positive and in order, and the size bias positive.");
            if (!(c.SlopeStart >= 0f) || !(c.SlopeEnd > c.SlopeStart))
                throw new ArgumentOutOfRangeException(nameof(c), "ScatterLayer: the slope range must not be negative and start below its end.");
            if (!(c.ClusterWavelength >= 0.0) || !math.isfinite(c.ClusterWavelength) || !(c.ClusterStrength >= 0f && c.ClusterStrength <= 1f))
                throw new ArgumentOutOfRangeException(nameof(c),
                    "ScatterLayer: the cluster wavelength must be finite and not negative, and its strength in 0..1.");
            if (!(c.Align >= 0f && c.Align <= 1f) || !(c.Sink >= 0f && c.Sink <= 1f))
                throw new ArgumentOutOfRangeException(nameof(c), "ScatterLayer: align and sink must be in 0..1.");
            if (!(c.DrawDistance > 0.0) || !math.isfinite(c.DrawDistance))
                throw new ArgumentOutOfRangeException(nameof(c), "ScatterLayer: the draw distance must be finite and positive.");
            if (variants < 1) throw new ArgumentOutOfRangeException(nameof(variants), "ScatterLayer: no meshes.");
            // A cell holds one at most, so a denser layer would come out thinner than it says.
            float strength = c.ClusterWavelength > 0.0 ? c.ClusterStrength : 0f;
            if (!(c.Density >= 0f) || c.Density * (1.0 + strength) * c.CellSize * c.CellSize > 1.0)
                throw new ArgumentOutOfRangeException(nameof(c),
                    "ScatterLayer: a cell holds one at most, so Density x (1 + ClusterStrength) x CellSize squared must be at most 1.");

            int cell = 0;
            while (cell < NodeId.MaxAddressableDepth && s0 / (1L << cell) > c.CellSize) cell++;
            double width = s0 / (1L << cell);

            int min = maxDepth;
            while (min > 0 && splitDistance(min - 1) < 0.7 * c.DrawDistance) min--;
            double draw = min > 0 ? math.min(c.DrawDistance, splitDistance(min - 1)) : c.DrawDistance;

            return new ScatterLayer
            {
                Field = (int)c.Field, CellDepth = cell, MinDepth = min,
                // Of the nominal width, never a measured one: where a cube face packs its nodes closer the
                // rocks are up to a third denser, which nobody will see, and the rule stays one of depth.
                Chance = c.Density * width * width,
                SizeMin = c.SizeMin, SizeMax = c.SizeMax, SizeBias = c.SizeBias,
                SlopeStart = c.SlopeStart, SlopeEnd = c.SlopeEnd, Align = c.Align, Sink = c.Sink,
                ClusterFrequency = strength > 0f ? 1.0 / c.ClusterWavelength : 0.0, ClusterStrength = strength,
                DrawDistance = (float)draw,
                Seed = ScatterPlacement.Mix(c.Seed + ScatterPlacement.Mix(worldSeed)),
                Variants = variants,
            };
        }

        // Cells of the layer inside a chunk, which is how many it can carry at most.
        public int Candidates(int depth) => depth < MinDepth ? 0 : CellDepth <= depth ? 1 : 1 << (2 * (CellDepth - depth));
    }

    // Where the cover is read for placement: a lattice of the world's own, one depth's node corners, and
    // not of the chunk's vertices, so that whichever chunk carries a rock agrees that it is there. As
    // coarse as the slope the cover reads allows, a quarter of its shortest octave: 38 m on Earth.
    public struct ScatterLattice
    {
        public int Depth, MaxOctave;

        public static ScatterLattice Create(in HeightParams p, in CoverParams cover, int maxDepth)
        {
            int octave = math.clamp(math.max(cover.SlopeOctaves, cover.ClearingEnd) - 1, 0, p.OctaveCount - 1);
            double spacing = p.OctaveWavelength0 / (1L << math.max(cover.SlopeOctaves - 1, 0)) / 4.0;
            int depth = 0;
            while (depth < maxDepth && p.S0 / (1L << depth) > spacing) depth++;
            return new ScatterLattice { Depth = depth, MaxOctave = octave };
        }
    }
}
