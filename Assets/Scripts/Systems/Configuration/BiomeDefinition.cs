using Unity.Mathematics;
using UnityEngine;
using Sonoma.Core.Content;
using Sonoma.Core.Generation;

namespace Sonoma.Systems.Configuration
{
    // One biome: where it sits in climate, how it scales the detail noise, its colour and texture, and
    // what grows on it. A MacroLayerSettings lists up to eight. Biomes are classified from temperature
    // and moisture (Biomes.Classify), never stored in the maps: the macro layer's for the terrain's
    // shape, and the temperature at the ground for its colour and cover, so a warm biome's
    // mountains are shaped by it and capped with snow (M7b).
    [CreateAssetMenu(fileName = "Biome", menuName = "Sonoma/Biome Definition")]
    public class BiomeDefinition : ScriptableObject
    {
        [Tooltip("Ground colour under the biome material (the _SONOMA_BIOMES keyword), pushed to " +
                 "the shader as _SonomaBiomeColors. Its Ground texture varies it close up and averages " +
                 "to it.")]
        public Color Color = new Color(0.35f, 0.5f, 0.25f, 1f);
        [Tooltip("The texture its ground has close up, in a scene with GroundSettings. Several biomes can " +
                 "share one: it takes this biome's colour.")]
        public GroundMaterial Ground;

        [Header("Climate Centre")]
        [Tooltip("The temperature this biome is centred on, in degrees C.")]
        public float Temperature = 15f;
        [Tooltip("The moisture this biome is centred on, 0..1.")]
        [Range(0f, 1f)]
        public float Moisture = 0.5f;

        [Header("Band Amplitudes")]
        [Tooltip("Amplitude of the detail noise's low band (wavelengths above the macro layer's " +
                 "LowBandEdge) here; 1 leaves it as configured. The largest amplitude each band " +
                 "can reach decides the LOD relief demand, so the relief tests measure each scene " +
                 "against it.")]
        [Min(0f)]
        public float LowAmplitude = 1f;
        [Tooltip("Amplitude of the mid band, between the two band edges; scaled again by ruggedness.")]
        [Min(0f)]
        public float MidAmplitude = 1f;
        [Tooltip("Amplitude of the high band, below MidBandEdge.")]
        [Min(0f)]
        public float HighAmplitude = 1f;

        [Header("Cover, before slope, treeline and shore (CoverSettings)")]
        [Tooltip("How much of the ground is forest here, 0..1.")]
        [Range(0f, 1f)]
        public float Forest = 0f;
        [Tooltip("How much of the open ground grows grass, 0..1.")]
        [Range(0f, 1f)]
        public float Grass = 0f;
        [Tooltip("How much of the flat ground is bare rock and stones, 0..1. Steep ground is rock in " +
                 "every biome.")]
        [Range(0f, 1f)]
        public float Rock = 0f;

        [Header("Trees, in a scene with ForestSettings")]
        [Tooltip("Multiplies the trees' own colours here. White leaves them, and each channel may go up to 2.")]
        [ColorUsage(false, true)]
        public Color TreeTint = Color.white;
        [Tooltip("How large they grow, times the tile's own size.")]
        [Range(0.1f, 2f)]
        public float TreeSize = 1f;

        public ForestBiome ToTrees() => new ForestBiome { Tint = new float3(TreeTint.r, TreeTint.g, TreeTint.b), Size = TreeSize };

        // Amplitudes are what an inspector should show; the runtime stores gains relative to one,
        // so that a default is the identity (C5).
        public BiomeConfig ToConfig() => new BiomeConfig
        {
            Temperature = Temperature,
            Moisture    = Moisture,
            Gain        = new float3(LowAmplitude - 1f, MidAmplitude - 1f, HighAmplitude - 1f),
            Cover       = new float3(Forest, Rock, Grass),
        };
    }
}
