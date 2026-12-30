using UnityEngine;

namespace Sonoma.Systems.Configuration
{
    // How the ground's textures are drawn, and the two grounds that belong to no biome, rock and beach
    // (Docs/M7_Content_Plan.md, M7c). One asset shared by the scenes, on MacroLayerSettings; none means
    // flat biome colours. It changes no height.
    //
    // The numbers are read every frame, so they can be tuned during play. Another texture, or another
    // GroundMaterial on a biome, needs the overlay's Rebuild chunks.
    [CreateAssetMenu(fileName = "GroundSettings", menuName = "Sonoma/Ground Settings")]
    public class GroundSettings : ScriptableObject
    {
        [Header("Steep ground, where the terrain material's cliff colour shows")]
        public GroundMaterial Rock;

        [Header("Beach, by height above the sea; only in a scene with an ocean")]
        public GroundMaterial Beach;
        public Color BeachColor = new Color(0.76f, 0.69f, 0.52f, 1f);
        [Tooltip("All sand at this height above the sea or lower, the sea floor included, in metres.")]
        public float BeachFull = 2f;
        [Tooltip("No sand at this height or higher, in metres.")]
        public float BeachEnd = 6f;
        [Tooltip("No sand where the ground is this cold or colder, in degrees C, and all of it six degrees " +
                 "warmer: a frozen shore keeps its own ground.")]
        public float BeachCold = -8f;

        [Header("Close up")]
        [Tooltip("The textures start to fade to the ground's flat colour at this distance, in metres.")]
        public float NearFadeStart = 60f;
        [Tooltip("And are gone at this one.")]
        public float NearFadeEnd = 300f;
        [Tooltip("How far the textures' heights decide which of two grounds shows where they meet. " +
                 "0 is an even blend.")]
        [Range(0f, 4f)]
        public float HeightBlend = 1.5f;

        [Header("Further out: the same textures sixteen times as large, against the tiling")]
        [Range(0f, 1f)]
        public float WideStrength = 0.5f;
        public float WideFadeStart = 1000f;
        [Tooltip("Beyond this distance the ground is its flat colour, exactly, and costs what it did " +
                 "without textures.")]
        public float WideFadeEnd = 5000f;

        [Header("Large soft bumps in the light, faded out with the wide textures")]
        [Tooltip("How steep they are, in metres a metre. They only turn the light: the ground stays where it " +
                 "is. 0 is none, and costs nothing.")]
        [Range(0f, 0.5f)]
        public float BumpStrength = 0.1f;
        [Tooltip("The smallest of three sizes, each twice the last, in metres; taken to the nearest of 2, 4, 9 and 17.")]
        [Range(2f, 17f)]
        public float BumpSize = 17f;

        [Header("Wet ground, faded out with the wide textures")]
        [Tooltip("How much darker the wettest ground is.")]
        [Range(0f, 1f)]
        public float WetDarken = 0.25f;
        [Tooltip("The share of its roughness the wettest ground loses.")]
        [Range(0f, 1f)]
        public float WetGloss = 0.4f;

        void OnValidate()
        {
            BeachEnd      = Mathf.Max(BeachEnd, BeachFull + 0.1f);
            NearFadeStart = Mathf.Max(NearFadeStart, 0f);
            NearFadeEnd   = Mathf.Max(NearFadeEnd, NearFadeStart + 1f);
            WideFadeStart = Mathf.Max(WideFadeStart, 0f);
            WideFadeEnd   = Mathf.Max(WideFadeEnd, Mathf.Max(WideFadeStart, NearFadeEnd) + 1f);
        }
    }
}
