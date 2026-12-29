using UnityEngine;

namespace Sonoma.Systems.Configuration
{
    // One ground texture set: grass, forest floor, sand, rock (Docs/M7_Content_Plan.md, M7c). It says
    // how the ground varies close up and holds no colour of its own: the packed albedo is the texture
    // divided by its mean, and the shader multiplies it by the biome's colour. So the texture fades to
    // exactly the colour the ground has from orbit, and several biomes can share one.
    //
    // Tools > Sonoma > Pack Ground Textures makes both textures and this asset. A texture packed any
    // other way would shift the ground's colour; GroundTextureTests holds the means to the files.
    [CreateAssetMenu(fileName = "GroundMaterial", menuName = "Sonoma/Ground Material")]
    public class GroundMaterial : ScriptableObject
    {
        // The packed albedo's mean, linear, in each channel: a quarter leaves room for four times the
        // mean. The shader multiplies it back out (SONOMA_GROUND_MEAN).
        public const float PackedMean = 0.25f;

        [Tooltip("RGB the albedo over its mean, sRGB, averaging a quarter grey; A the height, averaging " +
                 "a half, which decides which of two grounds shows through where they meet.")]
        public Texture2D Albedo;
        [Tooltip("R and G the normal's x and y (OpenGL's: y up), B the roughness, A the ambient occlusion " +
                 "over its mean, averaging a half. Linear.")]
        public Texture2D Detail;

        [Tooltip("Metres the texture spans. Snapped to a power of two: the shader's texture origin is " +
                 "reduced modulo 1,024 m (WorldOriginSystem.TextureModulus), so any other period would " +
                 "jump whenever the world's origin moves.")]
        public float Period = 2f;
        [Tooltip("Wander through the texture rather than repeat it. For one with features the eye picks " +
                 "out in rows, like a rock's cracks; it takes up to twice the samples close up.")]
        public bool BreakTiling;
        [Tooltip("How much of the texture's own light and dark shows. 0 is the biome's flat colour.")]
        [Range(0f, 1.5f)]
        public float AlbedoStrength = 1f;
        [Tooltip("Scales the slopes of the texture's normals.")]
        [Range(0f, 2f)]
        public float NormalStrength = 1f;
        [Tooltip("Scales the texture's roughness. Lower is shinier.")]
        [Range(0f, 2f)]
        public float RoughnessScale = 1f;

        [Tooltip("Where the textures came from, and their licence.")]
        [TextArea]
        public string Source;

        // The nearest power of two between 1/8 m and 64 m, whose sixteenfold wide sample
        // (GroundTextures.WideScale) is the whole modulus.
        public static float SnapPeriod(float metres) =>
            Mathf.Pow(2f, Mathf.Clamp(Mathf.Round(Mathf.Log(Mathf.Max(metres, 1e-3f), 2f)), -3f, 6f));

        void OnValidate() => Period = SnapPeriod(Period);
    }
}
