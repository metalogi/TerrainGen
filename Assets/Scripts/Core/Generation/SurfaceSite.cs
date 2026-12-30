using Unity.Mathematics;
using Sonoma.Core.Surface;

namespace Sonoma.Core.Generation
{
    // Everything the terrain knows about one surface point at one band limit: the height drawn
    // there, and what shades and grows on it (Docs/M7_Content_Plan.md, M7b).
    //
    // One route for the two sample jobs, the map exporter and the fly camera's readout, so a cover
    // field tuned in an image is the one the chunks carry.
    public struct SurfaceSite
    {
        public float        Height;        // metres above the base surface, shore rule applied if asked
        public float        Slope;         // metres per metre, of the base height and the octaves CoverParams names; 0 without cover
        public float        Temperature;   // degrees C at the ground (Biomes.LocalTemperature)
        public float        Moisture;      // 0..1
        public float        Wetness;       // 0..1; 0 without cover or erosion
        public BiomeWeights Weights;       // of the local climate, which the shader shades by
        public float3       Cover;         // forest, rock, grass, 0..1 (CoverFields)

        // At a vertex's own (quad, u, v), which is how the maps are addressed. depth is the depth whose
        // band limit maxOctave is -- the coarse job's is its parent's -- and picks the macro level; shore
        // applies that depth's shore rule, which the sample jobs draw by and a tool measuring the
        // ground does not.
        //
        // Without a macro layer or biomes only the height is set, by the path it always took.
        public static SurfaceSite At<T>(T texels, in MacroParams macro, in HeightParams p, int quad, double u, double v,
                                        in double3 surfacePos, int depth, int maxOctave, bool shore)
            where T : struct, IMacroTexels
        {
            var site  = new SurfaceSite();
            var m     = TerrainHeightFunction.Macro(texels, macro, p, quad, macro.Layout.MacroLevel(depth), u, v, maxOctave);
            bool cover = macro.Cover.Enabled;

            float height;
            if (cover)
            {
                height     = TerrainHeightFunction.Height(surfacePos, maxOctave, m, p, macro.Cover.SlopeOctaves, out double3 gradient);
                site.Slope = Steepness(gradient + BaseGradient(texels, macro, quad, macro.Layout.MacroLevel(depth), u, v, surfacePos));
            }
            else
                height = TerrainHeightFunction.Height(surfacePos, maxOctave, m, p);
            site.Height = shore
                ? TerrainHeightFunction.ShoreHeight(texels, macro, p, quad, u, v, surfacePos, depth, maxOctave, height)
                : height;
            if (!macro.Enabled || macro.BiomeCount == 0) return site;

            // By the height drawn, so the coarse job's is its parent's and the morph target holds.
            site.Temperature = Biomes.LocalTemperature(m, site.Height, macro);
            site.Moisture    = m.Moisture;
            site.Weights     = Biomes.Classify(site.Temperature, site.Moisture, macro);
            if (!cover) return site;

            site.Wetness = m.Wetness;
            site.Cover   = CoverFields.Evaluate(surfacePos, maxOctave, site.Height, site.Slope, site.Wetness,
                                                site.Temperature, site.Weights, macro.Cover, p);
            return site;
        }

        // The macro base height's gradient on the tangent plane, in metres per metre (M7d): the slope of
        // the eroded channels' walls, which the detail does not have. With erosion the base height is
        // what the eroded terrain is less the coarse detail octaves, so the two have to be added as
        // vectors, never as slopes.
        static double3 BaseGradient<T>(T texels, in MacroParams macro, int quad, int level, double u, double v, in double3 surfacePos)
            where T : struct, IMacroTexels
        {
            SurfaceMath.SurfaceTangents(macro.Surface, quad, surfacePos, out double3 du, out double3 dv);
            return SurfaceMath.GradientFrom(du, dv, MacroSampler.ReadBaseGradient(texels, macro, quad, level, u, v));
        }

        static float Steepness(in double3 gradient) => (float)math.sqrt(math.dot(gradient, gradient));

        // At a base-surface point and full detail, for tools: TerrainHeightFunction.HeightAtPoint's
        // height, to the bit, and the rest with it. The same Locate, with the same rounding.
        public static SurfaceSite AtPoint<T>(in SurfaceDef s, double3 surfacePoint, int maxDepth,
                                             in HeightParams p, in MacroParams macro, T texels)
            where T : struct, IMacroTexels
        {
            int    quad = 0;
            double u = 0.0, v = 0.0;
            if (macro.Enabled) SurfaceMath.Locate(s, surfacePoint, out quad, out u, out v);
            return At(texels, macro, p, quad, u, v, surfacePoint, maxDepth, p.MaxOctave(maxDepth), false);
        }

        // As the vertex carries them: COLOR or TEXCOORD0, and half of TEXCOORD4. Both 0 where there is
        // nothing to shade by, so a terrain without biomes keeps the bytes it had.
        public static uint PackClimate(in SurfaceSite site, in MacroParams macro)
            => macro.Enabled && macro.BiomeCount > 0 ? Biomes.PackClimate(site.Temperature, site.Moisture) : 0u;

        public ushort PackedCover => CoverFields.Pack(Cover.x, Wetness);
    }
}
