using UnityEngine;
using Sonoma.Core.Content;

namespace Sonoma.Systems.Configuration
{
    // The forests' trees (Docs/M7_Content_Plan.md, M7e). One asset shared by the scenes, on
    // MacroLayerSettings beside the ScatterSettings whose jobs place them; none means no trees. Where they
    // grow is the cover's to say, and their tint and size the biomes'. It changes no height.
    [CreateAssetMenu(fileName = "ForestSettings", menuName = "Sonoma/Forest Settings")]
    public class ForestSettings : ScriptableObject
    {
        [Header("The tile: 64 trees drawn together, each put where its own cell says")]
        [Tooltip("Its levels, finest first. Each vertex holds its tree's base in the first UV, and its tree's number " +
                 "and its height up the tree in the second.")]
        public Mesh[] Levels = new Mesh[0];
        [Tooltip("How much ground the last level hides (Tools > Sonoma > Bake Forest Canopy). Bake again after changing " +
                 "the tile or the sizes.")]
        public ForestCanopyTable Canopy;
        [Tooltip("SonomaForest's.")]
        public Material Material;
        [Tooltip("Metres across. The nearest depth of node is used, and a tree's cell is an eighth of it.")]
        [Min(1f)]
        public float TileWidth = 39f;

        [Header("Placing")]
        [Tooltip("How many depths of chunk above the tile's carry trees. One more doubles how far they are seen and " +
                 "holds four times as many.")]
        [Range(0, 3)]
        public int DepthsUp = 2;
        [Tooltip("The spread of sizes, times the biome's own.")]
        [Range(0.2f, 2f)]
        public float SizeMin = 0.85f;
        [Range(0.2f, 2f)]
        public float SizeMax = 1.15f;
        [Tooltip("How far a tree's brightness strays from the next one's.")]
        [Range(0f, 0.5f)]
        public float Vary = 0.12f;
        [Tooltip("The widest of the stands that half-open forest gathers in, in metres. 0 for none.")]
        [Min(0f)]
        public float StandWavelength = 120f;
        [Tooltip("How many sizes of stand, each half the last.")]
        [Range(0, 4)]
        public int StandOctaves = 2;
        [Tooltip("How bare it is between the stands. The mean stays the cover's.")]
        [Range(0f, 1f)]
        public float StandStrength = 0.6f;
        [Tooltip("No tree stands in a rock of a layer whose rocks can be larger than this, in metres.")]
        [Min(0f)]
        public float ClearOf = 2f;
        public uint Seed = 1u;
        [Tooltip("Whether trunks near the camera can be walked into (ScatterSettings' SolidRange). Branches never can.")]
        public bool SolidTrunks = true;

        [Header("Drawing")]
        [Tooltip("How far off each level ends, in metres. Each tree changes at its own distance, over the last fifth before it.")]
        public float[] LodDistances = { 122f, 244f, 487f, 974f };
        [Tooltip("How far past the shadow distance (ScatterSettings) trees still cast shadows, in metres, for a low sun.")]
        [Min(0f)]
        public float ShadowMargin = 40f;
        [Tooltip("The finest level that casts shadows: a finer tree casts this one's. 0 for its own. Every cascade of the " +
                 "shadow map draws all the near trees, so the finest level is dear there and shows the least.")]
        [Range(0, 4)]
        public int ShadowLevel = 0;
        [Tooltip("The share of a tree's sunlight that its own branches take, for where there is no shadow map to say. " +
                 "0 for a tree that is one cone. The tile's own: WhitePineTests.TheTreesShadeThemselves measures it.")]
        [Range(0f, 1f)]
        public float OwnShade = 0f;
        [Tooltip("How dark the shadows on the trees are, near and far alike: 1 for the sun wholly blocked, 0 for none. " +
                 "The ground under them and everything else keep theirs.")]
        [Range(0f, 1f)]
        public float ShadowStrength = 1f;
        [Tooltip("The last share of the shadow distance over which a forest's shadows blend into its mean shade. " +
                 "0 for the pipeline's own fade.")]
        [Range(0f, 1f)]
        public float ShadowBlend = 0f;

        [Header("Needles close up, for a tile whose first two levels have their foliage in cushions")]
        [Tooltip("SonomaNeedles'. None for none.")]
        public Material NeedleMaterial;
        [Tooltip("How far off they are drawn, in metres. They thin out on the way, and over the last two fifths give way to the cushions.")]
        [Range(0f, 100f)]
        public float NeedleReach = 45f;

        [Header("Bark close up, for a tile whose first two levels have tubes for stems")]
        [Tooltip("Tools > Sonoma > Make Bark. None for none.")]
        public Texture2D Bark;
        [Tooltip("How far off it is drawn, in metres. It fades over the further half.")]
        [Range(0f, 100f)]
        public float BarkReach = 50f;
        [Tooltip("How deep its furrows look, as a share of how deep they are in the picture.")]
        [Range(0f, 3f)]
        public float BarkRelief = 1f;

        [Header("Room")]
        [Tooltip("Room for this many tiles on the resident chunks, 1.1 KB each. Rounded up to a power of two. Past it, " +
                 "chunks come up bare and a warning says so; the peak is logged when the terrain shuts down.")]
        [Range(64, 65536)]
        public int Capacity = 16384;

        public ForestConfig ToConfig() => new ForestConfig
        {
            TileWidth = TileWidth, DepthsUp = DepthsUp, SizeMin = SizeMin, SizeMax = SizeMax, Vary = Vary,
            StandWavelength = StandWavelength, StandOctaves = StandOctaves, StandStrength = StandStrength,
            ClearOf = ClearOf, Seed = Seed,
        };
    }
}
