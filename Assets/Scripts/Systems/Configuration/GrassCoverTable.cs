using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using Sonoma.Core.Content;

namespace Sonoma.Systems.Configuration
{
    // How much ground the grass hides (GrassCover), beside the tufts it was baked from. Tools > Sonoma > Make Grass
    // writes it, never a hand.
    public class GrassCoverTable : ScriptableObject
    {
        [Tooltip("What it was baked from (GrassCover.Hash). A test compares it with the tufts and the settings as they are now.")]
        public uint Baked;
        [Tooltip("The share of the ground hidden by grass, how far up its blades what is seen of them lies, and the same " +
                 "two for the undergrowth: a row for each elevation, by density along it.")]
        public Vector4[] Values = new Vector4[0];

        public bool IsWhole => Values != null && Values.Length == GrassCover.Densities * GrassCover.Elevations;

        public NativeArray<float4> ToNative(Allocator allocator)
        {
            var a = new NativeArray<float4>(Values.Length, allocator);
            for (int i = 0; i < a.Length; i++) a[i] = Values[i];
            return a;
        }
    }
}
