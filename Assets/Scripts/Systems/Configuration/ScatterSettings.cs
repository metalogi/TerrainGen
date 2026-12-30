using UnityEngine;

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

        [Tooltip("At most eight.")]
        public ScatterLayerSettings[] Layers = new ScatterLayerSettings[0];

        [Tooltip("Room for this many things on the resident chunks, about 90 bytes each. Rounded up to a power " +
                 "of two. Past it, chunks come up bare and a warning says so; the peak is logged when the " +
                 "terrain shuts down.")]
        [Range(1024, 1048576)]
        public int Capacity = 262144;

        [Tooltip("Things this near are drawn into the shadow maps, whichever way the camera faces, in metres. " +
                 "The render pipeline asset's shadow distance.")]
        [Min(0f)]
        public float ShadowDistance = 50f;
    }
}
