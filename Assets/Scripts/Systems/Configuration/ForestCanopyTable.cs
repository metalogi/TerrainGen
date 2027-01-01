using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using Sonoma.Core.Content;

namespace Sonoma.Systems.Configuration
{
    // A forest tile's canopy table (ForestCanopy), beside the tile it was baked from. Tools > Sonoma > Bake
    // Forest Canopy writes it, never a hand.
    public class ForestCanopyTable : ScriptableObject
    {
        [Tooltip("What it was baked from (ForestCanopy.Hash). A test compares it with the tile and the sizes as they are now.")]
        public uint Baked;
        [Tooltip("The share of the ground hidden and the mean height of what is seen, by the coarsest level, and the share " +
                 "in shade for a sun there, by the finest: a row for each elevation, by density along it.")]
        public Vector3[] Values = new Vector3[0];

        [Tooltip("How much wider each level is drawn seen from overhead, so that it hides as much ground as the finest (ForestCanopy.Widening).")]
        public float[] Widen = new float[0];

        [Tooltip("Each tree's trunk, as something to walk into (ForestTrunk).")]
        public ForestTrunk[] Trunks = new ForestTrunk[0];

        public bool IsWhole => Values != null && Values.Length == ForestCanopy.Densities * ForestCanopy.Elevations && Widen != null &&
                               Trunks != null && Trunks.Length == ForestTile.Trees;

        public NativeArray<float3> ToNative(Allocator allocator)
        {
            var a = new NativeArray<float3>(Values.Length, allocator);
            for (int i = 0; i < a.Length; i++) a[i] = Values[i];
            return a;
        }
    }
}
