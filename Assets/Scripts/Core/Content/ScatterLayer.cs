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
        public float      Density;              // to a square metre in the thick of a patch, on level ground where the cover is 1
        public float      SizeMin, SizeMax;     // metres across
        public float      SizeBias;             // 1 spreads the sizes evenly, more makes small ones commoner
        public float      SlopeStart, SlopeEnd; // thins from one and is gone at the other, metres per metre
        public float      PatchStrength;        // 0..1: how bare it is between the patches (ScatterLattice)
        public float      ValleyDensity;        // 2 to this as dense on a valley floor, and as sparse on a top
        public float      SizeByPlace;          // how far its sizes lean: larger in valleys and beside what it gathers round
        public float      GroupDensity;         // against that thing it is this many times Density
        public float      GroupReach;           // and thins to none this many of that thing's sizes from its middle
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
        public double Chance;                   // that a cell holds one, where Density is met
        public float  SizeMin, SizeMax, SizeBias, SlopeStart, SlopeEnd, Align, Sink;
        public float  PatchStrength, ValleyDensity, SizeByPlace, GroupDensity, GroupReach;
        public int    Around;                   // the layer it gathers round, which comes before it, or -1
        public float  DrawDistance;
        // Metres of distance to a metre of size, past which a thing is not drawn.
        public float  DrawPerSize => DrawDistance / SizeMax;
        public uint   Seed;
        public int    Variants;

        // s0 is a root quad's nominal size, splitDistance a depth's (LodMath), and worldSeed the terrain's.
        // around is the layer this one gathers round, or -1.
        //
        // MinDepth is the first depth whose chunks are drawn nearer than DrawDistance. A chunk at depth d is
        // drawn only beyond SplitDistance(d), inside which its children are, so one shallower would carry
        // rocks nobody sees. Where a depth would be carried for the last stretch alone, under a third of the
        // distance, the layer is drawn only as far as that depth's SplitDistance instead: on the narrow
        // ring, stones drawn to 150 m would have put hundreds more on every 46 m chunk for the last 13.
        public static ScatterLayer Create(in ScatterLayerConfig c, double s0, int maxDepth,
                                          Func<int, double> splitDistance, uint worldSeed, int variants, int around = -1)
        {
            if (!(c.CellSize > 0.0) || !math.isfinite(c.CellSize))
                throw new ArgumentOutOfRangeException(nameof(c), "ScatterLayer: the cell size must be finite and positive.");
            if (!(c.SizeMin > 0f) || !(c.SizeMax >= c.SizeMin) || !math.isfinite(c.SizeMax) || !(c.SizeBias > 0f))
                throw new ArgumentOutOfRangeException(nameof(c),
                    "ScatterLayer: the sizes must be positive and in order, and the size bias positive.");
            if (!(c.SlopeStart >= 0f) || !(c.SlopeEnd > c.SlopeStart))
                throw new ArgumentOutOfRangeException(nameof(c), "ScatterLayer: the slope range must not be negative and start below its end.");
            if (!(c.PatchStrength >= 0f && c.PatchStrength <= 1f))
                throw new ArgumentOutOfRangeException(nameof(c), "ScatterLayer: the patch strength must be in 0..1.");
            if (!(math.abs(c.ValleyDensity) <= 8f) || !(math.abs(c.SizeByPlace) <= 4f))
                throw new ArgumentOutOfRangeException(nameof(c),
                    "ScatterLayer: the valley density must be within 8 of 0, and the size by place within 4.");
            if (!(c.GroupDensity >= 0f) || !math.isfinite(c.GroupDensity) || !(c.GroupReach >= 0f && c.GroupReach <= 16f))
                throw new ArgumentOutOfRangeException(nameof(c),
                    "ScatterLayer: the group density must be finite and not negative, and its reach in 0..16 sizes.");
            if (!(c.Align >= 0f && c.Align <= 1f) || !(c.Sink >= 0f && c.Sink <= 1f))
                throw new ArgumentOutOfRangeException(nameof(c), "ScatterLayer: align and sink must be in 0..1.");
            if (!(c.DrawDistance > 0.0) || !math.isfinite(c.DrawDistance))
                throw new ArgumentOutOfRangeException(nameof(c), "ScatterLayer: the draw distance must be finite and positive.");
            if (variants < 1) throw new ArgumentOutOfRangeException(nameof(variants), "ScatterLayer: no meshes.");
            // A cell holds one at most, so a denser layer would come out thinner than it says. Valleys and
            // groups may go past it: there every cell is full.
            if (!(c.Density >= 0f) || c.Density * c.CellSize * c.CellSize > 1.0)
                throw new ArgumentOutOfRangeException(nameof(c),
                    "ScatterLayer: a cell holds one at most, so Density x CellSize squared must be at most 1.");

            int cell = 0;
            while (cell < NodeId.MaxAddressableDepth && s0 / (1L << cell) > c.CellSize) cell++;
            double width = s0 / (1L << cell);

            int min = maxDepth;
            while (min > 0 && splitDistance(min - 1) < 0.7 * c.DrawDistance) min--;
            double draw = min > 0 ? math.min(c.DrawDistance, splitDistance(min - 1)) : c.DrawDistance;

            bool groups = around >= 0 && c.GroupDensity > 0f && c.GroupReach > 0f;
            return new ScatterLayer
            {
                Field = (int)c.Field, CellDepth = cell, MinDepth = min,
                // Of the nominal width, never a measured one: where a cube face packs its nodes closer the
                // rocks are up to a third denser, which nobody will see, and the rule stays one of depth.
                Chance = c.Density * width * width,
                SizeMin = c.SizeMin, SizeMax = c.SizeMax, SizeBias = c.SizeBias,
                SlopeStart = c.SlopeStart, SlopeEnd = c.SlopeEnd, Align = c.Align, Sink = c.Sink,
                PatchStrength = c.PatchStrength, ValleyDensity = c.ValleyDensity, SizeByPlace = c.SizeByPlace,
                Around = groups ? around : -1, GroupDensity = groups ? c.GroupDensity : 0f, GroupReach = groups ? c.GroupReach : 0f,
                DrawDistance = (float)draw,
                Seed = ScatterPlacement.Mix(c.Seed + ScatterPlacement.Mix(worldSeed)),
                Variants = variants,
            };
        }

        // Cells of the layer inside a chunk, which is how many it can carry at most.
        public int Candidates(int depth) => depth < MinDepth ? 0 : CellDepth <= depth ? 1 : 1 << (2 * (CellDepth - depth));
    }

    // How the ground gathers what lies on it, whatever its size, as configured: what a ScatterSettings
    // holds. default is ground that gathers nothing.
    public struct ScatterGroundConfig
    {
        public double PatchWavelength;          // metres, the widest patches; 0 for none
        public int    PatchOctaves;             // and this many sizes in all, each half the last
        public float  PatchShare;               // 0..1, how much of the ground lies in one
        public float  PatchEdge;                // how gently a patch thins out; 0 is a hard edge
        public double ValleyWavelength;         // metres: hills and valleys narrower than this count; 0 for none
        public double ValleyDepth;              // metres below the ground round it that make a deep valley
    }

    // Where the ground is read for placement: a lattice of the world's own, one depth's node corners, and
    // not of the chunk's vertices, so that whichever chunk carries a rock agrees that it is there. As
    // coarse as the slope the cover reads allows, a quarter of its shortest octave: 38 m on Earth.
    public struct ScatterLattice
    {
        public int    Depth, MaxOctave;
        // The broad ground that a valley lies below: what a chunk of this depth draws.
        public int    BroadDepth, BroadOctave;
        public double ValleyScale;              // to a metre below it; 0 for no valleys
        public double PatchFrequency, PatchFrom, PatchTo;
        public int    PatchOctaves;             // 0 for no patches
        public uint   PatchSeed;

        // The patch noise's spread, measured (ScatterTests): it turns a share of the ground into a level.
        public const double PatchSpread = 0.27;

        public static ScatterLattice Create(in HeightParams p, in CoverParams cover, int maxDepth, in ScatterGroundConfig c = default)
        {
            if (!(c.PatchWavelength >= 0.0) || !math.isfinite(c.PatchWavelength) || c.PatchOctaves < 0 || c.PatchOctaves > 8 ||
                !(c.PatchShare >= 0f && c.PatchShare <= 1f) || !(c.PatchEdge >= 0f) || !math.isfinite(c.PatchEdge))
                throw new ArgumentOutOfRangeException(nameof(c),
                    "ScatterLattice: the patch wavelength and edge must be finite and not negative, the octaves in 0..8 and the share in 0..1.");
            if (!(c.ValleyWavelength >= 0.0) || !math.isfinite(c.ValleyWavelength) || !(c.ValleyDepth >= 0.0) || !math.isfinite(c.ValleyDepth))
                throw new ArgumentOutOfRangeException(nameof(c), "ScatterLattice: the valley wavelength and depth must be finite and not negative.");

            int octave = math.clamp(math.max(cover.SlopeOctaves, cover.ClearingEnd) - 1, 0, p.OctaveCount - 1);
            double spacing = p.OctaveWavelength0 / (1L << math.max(cover.SlopeOctaves - 1, 0)) / 4.0;
            int depth = 0;
            while (depth < maxDepth && p.S0 / (1L << depth) > spacing) depth++;

            var l = new ScatterLattice { Depth = depth, MaxOctave = octave, PatchSeed = ScatterPlacement.Mix(p.Seed ^ 0xC1A57E25u) };
            if (c.ValleyWavelength > 0.0 && c.ValleyDepth > 0.0)
            {
                l.BroadOctave = math.clamp(p.BandEnd(c.ValleyWavelength) - 1, 0, octave);
                l.BroadDepth  = math.clamp(l.BroadOctave - p.K0, 0, depth);
                l.ValleyScale = 1.0 / c.ValleyDepth;
            }
            if (c.PatchWavelength > 0.0 && c.PatchOctaves > 0)
            {
                l.PatchFrequency = 1.0 / c.PatchWavelength;
                l.PatchOctaves   = c.PatchOctaves;
                // The level with this share of a normal spread above it, near enough: 0.5513 is the
                // logistic's fit to it, and a soft edge widens the spread by its own.
                double share = math.clamp((double)c.PatchShare, 1e-4, 1.0 - 1e-4);
                double edge  = math.max(PatchSpread * c.PatchEdge, 1e-6);
                double level = -math.sqrt(PatchSpread * PatchSpread + edge * edge / 5.0) * 0.5513 * math.log(share / (1.0 - share));
                l.PatchFrom = level - edge;
                l.PatchTo   = level + edge;
            }
            return l;
        }
    }
}
