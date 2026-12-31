using UnityEngine;
using Sonoma.Core.Generation;

namespace Sonoma.Systems.Configuration
{
    // What shapes where forest, rock and grass grow (Docs/M7_Content_Plan.md, M7b). Each biome has
    // its own densities (BiomeDefinition), and these cut them back by slope, treeline and shore and
    // break the forest into stands. One asset shared by the scenes, on MacroLayerSettings; none
    // means no cover, and no height changes either way.
    //
    // Validated once, by CoverParams.Create, when the terrain starts. The macro map export draws
    // each field, so they are tuned without play mode.
    [CreateAssetMenu(fileName = "CoverSettings", menuName = "Sonoma/Cover Settings")]
    public class CoverSettings : ScriptableObject
    {
        [Header("Slope, in metres per metre: 0.36 is 20 degrees, 0.58 is 30, 0.84 is 40")]
        [Tooltip("The shortest detail octave the slope counts, in metres. Shorter follows smaller " +
                 "bumps, but every depth too coarse to carry it sees a gentler slope, so cover would " +
                 "change with the LOD nearer the camera. The macro base height, eroded channels " +
                 "included, is always counted.")]
        public double SlopeWavelength = 150.0;
        [Tooltip("Forest starts to thin at this slope.")]
        public float ForestSlopeStart = 0.45f;
        [Tooltip("No tree stands at this slope or steeper.")]
        public float ForestSlopeEnd = 0.8f;
        [Tooltip("Bare rock starts to show at this slope, whatever the biome.")]
        public float RockSlopeStart = 0.35f;
        [Tooltip("All rock, and no grass, at this slope or steeper.")]
        public float RockSlopeEnd = 0.75f;

        [Header("Treeline, by the temperature at the ground")]
        [Tooltip("No tree stands at this temperature or colder, in degrees C.")]
        public float TreelineCold = -4f;
        [Tooltip("Cold no longer thins the forest at this temperature or warmer, in degrees C.")]
        public float TreelineWarm = 0f;

        [Header("Shore, by height above the sea")]
        [Tooltip("Nothing grows at this height above sea level or lower, in metres.")]
        public float ShoreClear = 2f;
        [Tooltip("The shore no longer thins anything at this height, in metres.")]
        public float ShoreFull = 12f;
        [Tooltip("No tree stands at this height above sea level or lower, in metres. The beach ends at 6 " +
                 "(GroundSettings).")]
        public float ForestShoreClear = 6f;
        [Tooltip("The shore no longer thins the forest at this height, in metres.")]
        public float ForestShoreFull = 14f;

        [Header("Water")]
        [Tooltip("Forest on the wettest ground is 1 + this times as dense. It multiplies, so it " +
                 "puts no trees where the biome has none.")]
        [Min(0f)]
        public float WetForest = 0.5f;

        [Header("Clearings")]
        [Tooltip("The longest wavelength of the noise that breaks the forest into stands and " +
                 "clearings, in metres. 0 for none. The first detail octave no longer than this is used.")]
        public double ClearingWavelength = 2500.0;
        [Tooltip("Octaves of it. Each is a noise sample at every vertex in mixed forest.")]
        [Min(0)]
        public int ClearingOctaves = 3;
        [Tooltip("How strongly it moves the density. Strongest at half density; solid forest and " +
                 "bare ground stay as they are.")]
        [Min(0f)]
        public float ClearingStrength = 1.5f;
        public uint ClearingSeed = 4242;

        [Header("Grass")]
        [Tooltip("The share of the grass a full forest shades out.")]
        [Range(0f, 1f)]
        public float ForestShade = 0.7f;

        // seaLevel is the scene's, TerrainSettings.SeaLevel: a property of the world, so not here.
        public CoverConfig ToConfig(double seaLevel) => new CoverConfig
        {
            SeaLevel           = seaLevel,
            SlopeWavelength    = SlopeWavelength,
            ForestSlopeStart   = ForestSlopeStart,
            ForestSlopeEnd     = ForestSlopeEnd,
            RockSlopeStart     = RockSlopeStart,
            RockSlopeEnd       = RockSlopeEnd,
            TreelineCold       = TreelineCold,
            TreelineWarm       = TreelineWarm,
            ShoreClear         = ShoreClear,
            ShoreFull          = ShoreFull,
            ForestShoreClear   = ForestShoreClear,
            ForestShoreFull    = ForestShoreFull,
            WetForest          = WetForest,
            ClearingWavelength = ClearingWavelength,
            ClearingOctaves    = ClearingOctaves,
            ClearingStrength   = ClearingStrength,
            ForestShade        = ForestShade,
            Seed               = ClearingSeed,
        };
    }
}
