using System;
using Unity.Mathematics;
using UnityEngine;
using Sonoma.Core.Content;

namespace Sonoma.Systems.Configuration
{
    // Grass and the low plants that grow with it (Docs/M7_Content_Plan.md, M7g). One asset shared by the scenes, on
    // MacroLayerSettings beside the ScatterSettings whose jobs copy the ground for it; none means no grass. Where
    // grass grows is the cover's to say. It changes no height.
    [CreateAssetMenu(fileName = "GrassSettings", menuName = "Sonoma/Grass Settings")]
    public class GrassSettings : ScriptableObject
    {
        [Serializable]
        public class Plants
        {
            public BiomeDefinition Biome;
            [Tooltip("The grass's own colour, seen from overhead. The soil between the tufts is worked out from it, so " +
                     "that the two together are the biome's colour; the inspector shows it, and one that no soil can " +
                     "make up for is refused.")]
            public Color Grass = new Color(0.36f, 0.47f, 0.18f);
            [Tooltip("The undergrowth's.")]
            public Color Undergrowth = new Color(0.22f, 0.36f, 0.12f);
            [Tooltip("How thick the undergrowth can be, 0 to 1. The grass's own is the biome's.")]
            [Range(0f, 1f)]
            public float UndergrowthDensity = 0.3f;
            [Tooltip("Times the meshes' own.")]
            [Range(0.2f, GrassParams.MostSize)]
            public float GrassSize = 1f;
            [Range(0.2f, GrassParams.MostSize)]
            public float UndergrowthSize = 1f;
        }

        [Header("The tufts, sixteen blades each, finest first (Tools > Sonoma > Make Grass)")]
        public Mesh[] Grass = new Mesh[0];
        public Mesh[] Undergrowth = new Mesh[0];
        [Tooltip("How much ground they hide. Made with them; make it again after changing the tufts to a metre or how sizes vary.")]
        public GrassCoverTable Cover;
        [Tooltip("SonomaGrassPlace, which stands them.")]
        public ComputeShader Placer;
        [Tooltip("SonomaGrass's.")]
        public Material Material;

        [Header("What each biome grows")]
        public Plants[] Biomes = new Plants[0];

        [Header("Placing")]
        [Tooltip("Tufts to a square metre where grass is thickest.")]
        [Min(0.1f)]
        public float TuftsPerMetre = 7.5f;
        [Tooltip("The widest a cell may be, in metres. Each holds one tuft at most. The first depth of node under it is used.")]
        [Min(0.05f)]
        public float CellWidth = 0.36f;
        [Tooltip("How far a tuft's size strays from its biome's.")]
        [Range(0f, 0.6f)]
        public float SizeVary = 0.25f;
        [Tooltip("How far a tuft's brightness strays.")]
        [Range(0f, 0.5f)]
        public float Vary = 0.12f;
        [Tooltip("The share of its undergrowth a biome has in the open on dry ground. Forest brings all of it.")]
        [Range(0f, 1f)]
        public float UndergrowthInTheOpen = 0.25f;
        [Tooltip("And what the wettest ground adds.")]
        [Range(0f, 1f)]
        public float UndergrowthInTheWet = 0.5f;
        [Tooltip("The terrain material's Slope Threshold and Slope Blend: nothing grows on what is drawn as rock.")]
        [Range(0f, 1f)]
        public float SlopeThreshold = 0.04f;
        [Range(0.001f, 0.5f)]
        public float SlopeBlend = 0.08f;
        public uint Seed = 1u;

        [Header("Drawing")]
        [Tooltip("No grass is drawn past this, in metres. The ground is then drawn as the grass looks from there.")]
        [Min(5f)]
        public float Reach = 100f;
        [Tooltip("And it starts to go here, each tuft at its own distance.")]
        [Min(1f)]
        public float FadeStart = 60f;
        [Tooltip("Where the near and the middle level end, in metres.")]
        public Vector2 LodDistances = new Vector2(12f, 35f);
        [Tooltip("Past this distance blades grow wider and fewer, so that none is much under a pixel and a half: the grass's " +
                 "and the undergrowth's, whose leaves are wider.")]
        public Vector2 ThinFrom = new Vector2(7.5f, 26f);
        [Tooltip("How light a blade is at its foot, against 1 at its tip: the grass's and the undergrowth's.")]
        public Vector2 Roots = new Vector2(0.35f, 0.45f);
        [Tooltip("Room for the ground of this many chunks, 34 KB each. Past it chunks come up without grass and a " +
                 "warning says so; the peak is logged when the terrain shuts down.")]
        [Range(16, 4096)]
        public int Capacity = 1000;

        public GrassConfig ToConfig() => new GrassConfig
        {
            CellWidth = CellWidth, TuftsPerMetre = TuftsPerMetre, Reach = Reach, FadeStart = FadeStart, SizeVary = SizeVary,
            UnderOpen = UndergrowthInTheOpen, UnderWet = UndergrowthInTheWet, CliffStart = SlopeThreshold, CliffBlend = SlopeBlend, Seed = Seed,
        };

        // What grows in each of these biomes, in their order. Throws for one that has grass and is not listed.
        public GrassBiome[] ToBiomes(BiomeDefinition[] biomes)
        {
            var grown = new GrassBiome[biomes.Length];
            for (int b = 0; b < biomes.Length; b++)
            {
                var p = Array.Find(Biomes, x => x != null && x.Biome == biomes[b]);
                if (p == null && biomes[b].Grass > 0f)
                    throw new ArgumentException($"GrassSettings '{name}' does not say what grows in '{biomes[b].name}'.");
                grown[b] = p == null ? new GrassBiome { GrassSize = 1f, UnderSize = 1f } : ToBiome(p);
            }
            return grown;
        }

        public static GrassBiome ToBiome(Plants p) => new GrassBiome
        {
            Grass = Linear(p.Grass), Under = Linear(p.Undergrowth), UnderDensity = p.UndergrowthDensity, GrassSize = p.GrassSize, UnderSize = p.UndergrowthSize,
        };

        // The colour space the biomes' own colours are pushed in (TerrainRoot).
        public static float3 Linear(Color c)
        {
            if (QualitySettings.activeColorSpace == ColorSpace.Linear) c = c.linear;
            return new float3(c.r, c.g, c.b);
        }
    }
}
