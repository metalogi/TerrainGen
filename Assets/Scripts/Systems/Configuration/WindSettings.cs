using UnityEngine;
using Sonoma.Core.Content;

namespace Sonoma.Systems.Configuration
{
    // The wind that moves the grass and the trees (Docs/M7_Content_Plan.md, M7g, H5). One asset shared by the scenes, on
    // MacroLayerSettings; none means still air. All of it can be tuned during play.
    [CreateAssetMenu(fileName = "WindSettings", menuName = "Sonoma/Wind Settings")]
    public class WindSettings : ScriptableObject
    {
        [Tooltip("Times all that the wind moves. 0 is still air.")]
        [Range(0f, 2f)]
        public float Strength = 1f;
        [Tooltip("The way it blows, in the world. The waves' own (OceanWaveSettings), or the sea and the land disagree. It is laid flat on the " +
                 "ground, so on a planet it dies away at the two points it is square to.")]
        public Vector3 Direction = new Vector3(0f, 0f, 1f);

        [Header("Gusts")]
        [Tooltip("Metres a second they travel.")]
        [Range(0f, 30f)]
        public float Speed = 8f;
        [Tooltip("0 is a steady wind, and 1 one that drops to nothing between gusts and blows twice as hard in them.")]
        [Range(0f, 1f)]
        public float Gustiness = 0.75f;
        public uint Seed = 7u;

        [Header("Grass")]
        [Tooltip("Degrees the tip of the tallest blade of a tuft leans over in the mean wind. Lower ones lean less.")]
        [Range(0f, 45f)]
        public float GrassBend = 20f;
        [Range(0f, 45f)]
        public float UndergrowthBend = 8f;
        [Tooltip("How much of that each tuft shakes by, in its own time.")]
        [Range(0f, 1f)]
        public float Flutter = 0.25f;
        [Tooltip("How much lighter grass is in a gust and darker between: blades laid over show more of their sides. The mean stays.")]
        [Range(0f, 0.5f)]
        public float Sheen = 0.12f;

        [Header("Trees")]
        [Tooltip("Metres the top of a tree of the tile's own size leans by in the mean wind. It goes by the square of the height, so its foot is still.")]
        [Range(0f, 2f)]
        public float TreeLean = 0.15f;
        [Tooltip("Metres the ends of the branches stir by, on trees nearer than 60 m.")]
        [Range(0f, 0.3f)]
        public float BranchStir = 0.05f;
        [Tooltip("Metres from the camera over which the trees come to rest, where they move less than a pixel.")]
        public Vector2 TreeFade = new Vector2(200f, 400f);

        public WindConfig ToConfig() => new WindConfig { Direction = Direction, Speed = Speed, Gustiness = Gustiness, Seed = Seed };
    }
}
