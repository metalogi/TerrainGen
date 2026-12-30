using System;
using UnityEngine;
using Sonoma.Core.Content;

namespace Sonoma.Systems.Configuration
{
    // One kind of thing scattered over the ground: boulders, stones (Docs/M7_Content_Plan.md, M7d).
    // Sizes and distances are in metres, so one asset serves every world. A change needs the overlay's
    // Rebuild chunks.
    [CreateAssetMenu(fileName = "ScatterLayer", menuName = "Sonoma/Scatter Layer")]
    public class ScatterLayerSettings : ScriptableObject
    {
        [Serializable]
        public class Variant
        {
            [Tooltip("The same shape, finest first, about a metre across with its base at the origin and +Y up. " +
                     "The vertex colour's red is its occlusion.")]
            public Mesh[] Lods = new Mesh[0];
        }

        [Header("Shapes: every variant needs as many levels")]
        public Variant[] Variants = new Variant[0];
        [Tooltip("Each level gives way to the next at this many times the thing's size away.")]
        public float[] LodAtSizes = { 12f, 40f };

        [Header("Where it lies")]
        [Tooltip("The biomes' cover it grows by.")]
        public CoverField Field = CoverField.Rock;
        [Tooltip("How many to a square metre in the thick of a patch, on level ground where that cover is 1.")]
        [Min(0f)]
        public float Density = 0.01f;
        [Tooltip("Each cell of the world, at most this wide, holds one at most. A smaller cell can be denser, " +
                 "and costs more to place. Density x CellSize squared must be at most 1.")]
        [Min(0.1f)]
        public float CellSize = 5f;
        [Tooltip("It thins from this slope, in metres per metre. The slope is the cover's, over 150 m or so.")]
        public float SlopeStart = 0.7f;
        [Tooltip("And there is none past this one.")]
        public float SlopeEnd = 1.4f;
        [Tooltip("How bare the ground is between the patches (ScatterSettings): 0 even, 1 with nothing there.")]
        [Range(0f, 1f)]
        public float PatchStrength = 0.9f;
        [Tooltip("2 to this times as dense on a deep valley's floor, and as sparse on a hill's top.")]
        [Range(-4f, 4f)]
        public float ValleyDensity = 1f;

        [Header("What it gathers round")]
        [Tooltip("Another layer, before this one in the ScatterSettings: small rocks round large ones. None for none.")]
        public ScatterLayerSettings Around;
        [Tooltip("Against one of those it is this many times Density, whatever the cover and patch.")]
        [Min(0f)]
        public float GroupDensity = 2f;
        [Tooltip("And thins to none at most this many of that one's sizes from its middle.")]
        [Range(0f, 16f)]
        public float GroupReach = 3f;

        [Header("Its size")]
        public float SizeMin = 0.5f;
        public float SizeMax = 2f;
        [Tooltip("1 spreads the sizes evenly. More makes small ones commoner.")]
        [Min(0.1f)]
        public float SizeBias = 2f;
        [Tooltip("How far the sizes lean: larger in valleys and beside what it gathers round, smaller on tops and " +
                 "slopes. 0 for the same everywhere.")]
        [Range(0f, 3f)]
        public float SizeByPlace = 1f;

        [Header("How it sits")]
        [Tooltip("0 stands along the local up, 1 square to the ground.")]
        [Range(0f, 1f)]
        public float Align = 0.6f;
        [Tooltip("How far its base goes into level ground, of its size. It goes further in on a slope.")]
        [Range(0f, 1f)]
        public float Sink = 0.12f;

        [Header("Distance")]
        [Tooltip("The largest are drawn to here and smaller ones less far, by size. It decides which chunks " +
                 "carry the layer, so it costs placement as well as drawing.")]
        [Min(1f)]
        public float DrawDistance = 600f;

        public uint Seed = 1;

        public ScatterLayerConfig ToConfig() => new ScatterLayerConfig
        {
            Field = Field, CellSize = CellSize, Density = Density,
            SizeMin = SizeMin, SizeMax = SizeMax, SizeBias = SizeBias,
            SlopeStart = SlopeStart, SlopeEnd = SlopeEnd,
            PatchStrength = PatchStrength, ValleyDensity = ValleyDensity, SizeByPlace = SizeByPlace,
            GroupDensity = GroupDensity, GroupReach = GroupReach,
            Align = Align, Sink = Sink, DrawDistance = DrawDistance, Seed = Seed,
        };
    }
}
