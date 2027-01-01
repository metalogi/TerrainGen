using UnityEngine;
using Sonoma.Core.Content;

namespace Sonoma.Systems.Configuration
{
    // What is scattered over the ground (Docs/M7_Content_Plan.md, M7d). One asset shared by the scenes, on
    // MacroLayerSettings, since what it grows by is the biomes' cover; none means bare ground. It changes
    // no height.
    [CreateAssetMenu(fileName = "ScatterSettings", menuName = "Sonoma/Scatter Settings")]
    public class ScatterSettings : ScriptableObject
    {
        [Tooltip("SonomaScatter's.")]
        public Material Material;

        [Tooltip("At most eight. One that gathers round another comes after it.")]
        public ScatterLayerSettings[] Layers = new ScatterLayerSettings[0];

        [Header("Patches: where things have gathered, the same for every layer")]
        [Tooltip("The widest patches, in metres. 0 for none.")]
        [Min(0f)]
        public float PatchWavelength = 200f;
        [Tooltip("How many sizes of patch, each half the last.")]
        [Range(0, 8)]
        public int PatchOctaves = 4;
        [Tooltip("How much of the ground lies in a patch.")]
        [Range(0f, 1f)]
        public float PatchShare = 0.35f;
        [Tooltip("How gently a patch thins out. 0 is a hard edge.")]
        [Range(0f, 3f)]
        public float PatchEdge = 0.6f;

        [Header("Valleys: which the layers can favour")]
        [Tooltip("Hills and valleys narrower than this count, in metres. 0 for none.")]
        [Min(0f)]
        public float ValleyWavelength = 3000f;
        [Tooltip("How far below the ground round it a deep valley's floor lies, in metres. A top is as far above.")]
        [Min(0f)]
        public float ValleyDepth = 60f;

        [Tooltip("Room for this many things on the resident chunks, about 90 bytes each. Rounded up to a power " +
                 "of two. Past it, chunks come up bare and a warning says so; the peak is logged when the " +
                 "terrain shuts down.")]
        [Range(1024, 1048576)]
        public int Capacity = 262144;

        [Tooltip("Things this near are drawn into the shadow maps, whichever way the camera faces, in metres. " +
                 "The render pipeline asset's shadow distance.")]
        [Min(0f)]
        public float ShadowDistance = 50f;

        [Header("What can be walked into")]
        [Tooltip("Trunks and rocks this near the camera are solid, in metres, where the terrain is (TerrainSettings' " +
                 "ColliderDepths). 0 for none. A NavMesh needs it to reach as far as the NavMesh does.")]
        [Min(0f)]
        public float SolidRange = 96f;
        [Tooltip("Rocks smaller than this are not, in metres across.")]
        [Min(0f)]
        public float SolidFrom = 0.6f;

        public ScatterGroundConfig ToConfig() => new ScatterGroundConfig
        {
            PatchWavelength = PatchWavelength, PatchOctaves = PatchOctaves, PatchShare = PatchShare, PatchEdge = PatchEdge,
            ValleyWavelength = ValleyWavelength, ValleyDepth = ValleyDepth,
        };

        // Which layer this one gathers round: one before it, or -1 for none.
        public int AroundOf(int layer)
        {
            var around = Layers[layer].Around;
            for (int i = 0; around != null && i < layer; i++)
                if (Layers[i] == around) return i;
            return -1;
        }
    }
}
