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
        [Tooltip("How many to a square metre where that cover is 1.")]
        [Min(0f)]
        public float Density = 0.01f;
        [Tooltip("Each cell of the world, at most this wide, holds one at most. A smaller cell can be denser, " +
                 "and costs more to place. Density x (1 + ClusterStrength) x CellSize squared must be at most 1.")]
        [Min(0.1f)]
        public float CellSize = 5f;
        [Tooltip("It thins from this slope, in metres per metre. The slope is the cover's, over 150 m or so.")]
        public float SlopeStart = 0.7f;
        [Tooltip("And there is none past this one.")]
        public float SlopeEnd = 1.4f;
        [Tooltip("The size of the patches it gathers in, in metres. 0 for none.")]
        [Min(0f)]
        public float ClusterWavelength = 60f;
        [Range(0f, 1f)]
        public float ClusterStrength = 0.8f;

        [Header("Its size")]
        public float SizeMin = 0.5f;
        public float SizeMax = 2f;
        [Tooltip("1 spreads the sizes evenly. More makes small ones commoner.")]
        [Min(0.1f)]
        public float SizeBias = 2f;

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
            ClusterWavelength = ClusterWavelength, ClusterStrength = ClusterStrength,
            Align = Align, Sink = Sink, DrawDistance = DrawDistance, Seed = Seed,
        };
    }
}
