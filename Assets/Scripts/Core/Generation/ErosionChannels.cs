using System;
using Unity.Mathematics;

namespace Sonoma.Core.Generation
{
    // What the erosion pass leaves in the drainage maps (Docs/M5_MacroLayer_Plan.md, M5c, E4): per
    // node, the wetness and the correction D, written to the top level of every quad that stores
    // the node. MacroPyramid then derives the levels below (task 5).
    //
    // Managed in both builds, after the Burst pass: wetness takes a logarithm, and Burst's log is
    // not managed code's to the bit, which is the continent jobs' rule once more. It is one log a
    // node, a few milliseconds at half a million.
    public static class ErosionChannels
    {
        // The finest detail octave the erosion pass erodes, Oe (E1): one below the top level's own,
        // since MaxOctave(d) puts depth d's finest octave at about two vertex spacings, so Oe is the
        // finest at four or more top-level texels, C1's rule for the detail noise.
        public static int ErodedOctave(in HeightParams hp, in MacroParams p)
            => hp.MaxOctave(p.Layout.LevelCount - 1) - 1;

        // T at a top-level node (E1): what TerrainHeightFunction.Height sums at its point for the
        // octaves to Oe, base height and band gains included -- the function itself, not a copy, so
        // what the pass erodes is what the terrain draws in those octaves. The macro is read on the
        // node's own texel, exactly.
        public static double UnerodedHeight<T>(in HeightParams hp, in MacroParams p, T texels,
                                               double3 point, int quad, int i, int j)
            where T : struct, IMacroTexels
        {
            int    top   = p.Layout.LevelCount - 1;
            double cells = p.Layout.Cells(top);
            var    macro = Biomes.Modulate(MacroSampler.Read(texels, p, quad, top, i / cells, j / cells), p);
            return TerrainHeightFunction.Height(point, ErodedOctave(hp, p), macro, hp);
        }

        // UnerodedHeight with its intermediates: the macro sample as modulated, band gains folded in,
        // and the biome weights. Tools > Sonoma > Compare Erosion Builds reads them, managed and in
        // its ErosionHeightPartsJob, to find where Burst and the managed reference part.
        public static void UnerodedHeightParts<T>(in HeightParams hp, in MacroParams p, T texels,
                                                  double3 point, int quad, int i, int j,
                                                  out MacroSample macro, out BiomeWeights weights, out float height)
            where T : struct, IMacroTexels
        {
            int    top   = p.Layout.LevelCount - 1;
            double cells = p.Layout.Cells(top);
            macro   = Biomes.Modulate(MacroSampler.Read(texels, p, quad, top, i / cells, j / cells), p);
            weights = Biomes.Classify(macro, p);
            height  = TerrainHeightFunction.Height(point, ErodedOctave(hp, p), macro, hp);
        }

        // log(A / a) / log(Q / a), saturated to 0..1, where A is the node's drainage area, a its own
        // area and Q a root quad's: 0 on a ridge, which drains only itself, and 1 on a river that
        // drains a quad. Logarithmic, because drainage area spans the whole range from a texel to a
        // continent, and every decade of it reads as a step in how wet the ground is.
        public static float Wetness(double drainage, double nodeArea, double quadArea)
        {
            // A graph so coarse a node is a quad or more has no scale between a ridge and a river.
            if (!(quadArea > nodeArea)) return drainage > nodeArea ? 1f : 0f;
            double w = math.log(drainage / nodeArea) / math.log(quadArea / nodeArea);
            return (float)math.saturate(w);
        }

        // Writes (wetness, D) for every node into every top-level texel in [0, n] that stores it,
        // copies included, so the shared edge rows hold the owner's bits on both sides; the border
        // past [0, n] is the pyramid's halo (MacroPyramidTop.Fill). D is the eroded height less the
        // uneroded: below zero where incision or diffusion cut, above it where diffusion filled or
        // the breach-and-fill step raised a basin it could not drain (ErosionPass.Condition).
        public static void WriteTop<TI, TD, TC>(in MacroLayout layout, int cells, int texelsInGraph, double quadArea,
                                                TI nodeOf, TD areas, TD drainage, TD before, TD after, TC channel)
            where TI : struct, IErosionArray<int>
            where TD : struct, IErosionArray<double>
            where TC : struct, IErosionArray<float2>
        {
            int top = layout.LevelCount - 1;
            if (layout.Cells(top) != cells)
                throw new ArgumentException("ErosionChannels: the graph was built for another layout.");

            for (int t = 0; t < texelsInGraph; t++)
            {
                int node = nodeOf.Get(t);
                ErosionGraph.Coords(cells, t, out int q, out int i, out int j);
                float wet = Wetness(drainage.Get(node), areas.Get(node), quadArea);
                float d   = (float)(after.Get(node) - before.Get(node));
                channel.Set(layout.Index(q, top, i, j), new float2(wet, d));
            }
        }

        // The managed form, over the graph and the pass's result.
        public static void WriteTop(in MacroLayout layout, ErosionGraph g, in ErosionParams p, double[] before,
                                    ErosionPass.Result r, float2[] channel)
        {
            if (channel == null || channel.Length != layout.TexelCount)
                throw new ArgumentException("ErosionChannels: one drainage texel per macro texel.", nameof(channel));
            WriteTop(layout, g.Cells, g.NodeOf.Length, p.QuadArea, new ErosionGraph.Ints(g.NodeOf),
                     new ErosionGraph.Doubles(g.Areas), new ErosionGraph.Doubles(r.Drainage),
                     new ErosionGraph.Doubles(before), new ErosionGraph.Doubles(r.Heights), new Float2s(channel));
        }

        public readonly struct Float2s : IErosionArray<float2>
        {
            readonly float2[] _a;
            public Float2s(float2[] a) { _a = a; }
            public float2 Get(int index)               => _a[index];
            public void   Set(int index, float2 value) => _a[index] = value;
        }
    }
}
