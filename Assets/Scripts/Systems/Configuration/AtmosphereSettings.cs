using UnityEngine;
using Unity.Mathematics;
using Sonoma.Core.Rendering;

namespace Sonoma.Systems.Configuration
{
    // A world's atmosphere: how far it reaches, and the colour of its air. Referenced from
    // TerrainSettings.Atmosphere, one asset per world.
    //
    // The colour is the haze's, the one home it has: the terrain and the sea fade to it with
    // distance under _SONOMA_SKY, and the skybox (SonomaSkybox.shader) is that same colour, lit the
    // same way, at the horizon, rising to TerrainSettings.SkyAmbient overhead. So the far terrain
    // meets the sky with no seam, and the sea reflects the sky the camera sees.
    //
    // Above the atmosphere the skybox is black: on a sphere by the camera's altitude above the base
    // surface; inside a cylinder likewise, measured from the wall towards the axis; outside a
    // cylinder from the wall itself, since the air is held inside. See AtmosphereParams.
    //
    // Validated once, by AtmosphereParams.Create, when the terrain starts.
    [CreateAssetMenu(fileName = "Atmosphere", menuName = "Sonoma/Atmosphere Settings")]
    public class AtmosphereSettings : ScriptableObject
    {
        [Header("Extent")]
        [Tooltip("Metres above the base surface up to which the sky is at full colour. Inside a cylinder " +
                 "it is measured from the wall towards the axis; a camera outside one fades from the wall.")]
        [Min(0f)]
        public float Thickness = 15000f;
        [Tooltip("Metres past the Thickness, or past a cylinder's wall from outside, over which the sky " +
                 "fades to black.")]
        [Min(1f)]
        public float FadeDistance = 45000f;

        [Header("Colour")]
        [Tooltip("The colour of the air: the haze the terrain and sea fade to with distance, and the sky " +
                 "at the horizon. Lit by the sun on the day side and by TerrainSettings.SkyAmbient alone " +
                 "on the night side.")]
        public Color HazeColor = new Color(0.5f, 0.6f, 0.75f, 1f);
        [Tooltip("The sine of the elevation at which the sky has risen from the haze at the horizon to " +
                 "TerrainSettings.SkyAmbient overhead. The sea's reflection rises by the same gradient.")]
        [Range(0.01f, 1f)]
        public float SkyGradientHeight = (float)AtmosphereParams.DefaultSkyGradientHeight;

        public AtmosphereParams ToParams() => AtmosphereParams.Create(Thickness, FadeDistance, SkyGradientHeight);

        // ---- The scattering model (Docs/Atmosphere_Plan.md, A4 and A8) ---------------------------
        // Read by AtmosphereModel and baked into its tables. The fields above go when the shaders read
        // only these (Step 7). Defaults are AtmosphereScattering.EarthLike.

        [Header("Air")]
        [Tooltip("Metres above the base surface to the top of the air: where it stops scattering, and what a " +
                 "camera outside sees as the limb. Inside a cylinder, measured from the wall towards the axis; " +
                 "its radius or more fills the drum.")]
        [Min(1f)]
        public float Height = 80000f;
        [Tooltip("Rayleigh scattering at the base surface, in millionths per metre, for red, green and blue: the " +
                 "blue of the sky and the red of a sunset. Earth's is 5.8, 13.5, 33.1.")]
        public Vector3 RayleighScatter = new Vector3(5.8f, 13.5f, 33.1f);
        [Tooltip("Metres over which Rayleigh scattering falls by e. Earth's is 8 km.")]
        [Min(1f)]
        public float RayleighScaleHeight = 8000f;
        [Tooltip("Mie scattering at the base surface, in millionths per metre, the same in every channel: the " +
                 "haze, and the glow round the sun. 20 gives about 120 km of visibility with Earth's Rayleigh.")]
        [Min(0f)]
        public float MieScatter = 20f;
        [Tooltip("Mie absorption as a share of Mie scattering: extinction is the scattering times one plus this.")]
        [Min(0f)]
        public float MieAbsorption = 0.1f;
        [Tooltip("Metres over which Mie scattering falls by e: how high the haze reaches.")]
        [Min(1f)]
        public float MieScaleHeight = 1200f;
        [Tooltip("How forward Mie scattering is, the Henyey-Greenstein g: the size of the glow round the sun.")]
        [Range(0f, 0.99f)]
        public float MieAnisotropy = 0.76f;

        [Header("Light")]
        [Tooltip("Multiplies all the air scatters: the sky's brightness against the ground's.")]
        [Min(0f)]
        public float SkyIntensity = 1f;
        [Tooltip("The stand-in for light scattered more than once, an isotropic share lit by the same sun: it " +
                 "lifts the sky's darker parts and the shadowed side of the haze.")]
        [Min(0f)]
        public float MultiScatter = 0.5f;
        [Tooltip("The ground the sky's ambient bounces off, and the ground the skybox draws where no terrain " +
                 "was drawn.")]
        public Color GroundAlbedo = new Color(0.484f, 0.484f, 0.484f, 1f);
        [Tooltip("Added to every sky ray, so the night is dark, not black.")]
        public Color NightSky = new Color(0.0194f, 0.0258f, 0.0509f, 1f);
        [Tooltip("Added to the ground's ambient, so the night side's ground can be made out.")]
        public Color NightAmbient = new Color(0.0999f, 0.1120f, 0.1426f, 1f);
        [Tooltip("Raises what the air scatters along a ray entering it from outside at a grazing angle: the " +
                 "limb's rim seen from orbit. 0 leaves the rim to the path length.")]
        [Min(0f)]
        public float RimStrength = 0f;

        [Header("Sun")]
        [Tooltip("The sun disc's angular radius in degrees. The real sun's is 0.27.")]
        [Range(0.05f, 5f)]
        public float SunAngularRadius = 0.5f;
        [Tooltip("The disc's brightness over the scene's light: above 1, bloom picks it up.")]
        [Min(0f)]
        public float SunDiscIntensity = 20f;
        [Tooltip("The glow round the sun seen from above the air, where there is no haze to make one.")]
        [Min(0f)]
        public float SunGlowStrength = 0.5f;

        // Bumped by every change in the inspector, so a TerrainRoot in play bakes its tables again.
        [System.NonSerialized] int _version;
        public int Version => _version;

        // Raised by every change in the inspector, so a TerrainRoot in edit mode can draw the Scene
        // view's sky again.
        public static event System.Action<AtmosphereSettings> Validated;

        void OnValidate()
        {
            _version++;
            Validated?.Invoke(this);
        }

        // The model's description, in linear colours when the project renders in linear space.
        public AtmosphereScattering ToScattering(bool linear)
        {
            const double Micro = 1e-6;
            return new AtmosphereScattering
            {
                Height              = Height,
                RayleighScatter     = new double3(RayleighScatter.x, RayleighScatter.y, RayleighScatter.z) * Micro,
                RayleighScaleHeight = RayleighScaleHeight,
                MieScatter          = MieScatter * Micro,
                MieAbsorption       = MieAbsorption,
                MieScaleHeight      = MieScaleHeight,
                MieAnisotropy       = MieAnisotropy,
                SkyIntensity        = SkyIntensity,
                MultiScatter        = MultiScatter,
                GroundAlbedo        = Rgb(GroundAlbedo, linear),
                NightSky            = Rgb(NightSky, linear),
                NightAmbient        = Rgb(NightAmbient, linear),
                RimStrength         = RimStrength,
            };
        }

        // _SonomaSunDisc: (cos of the angular radius, the disc's intensity, the glow's strength, 0).
        public Vector4 SunDiscParams =>
            new Vector4(Mathf.Cos(SunAngularRadius * Mathf.Deg2Rad), SunDiscIntensity, SunGlowStrength, 0f);

        static double3 Rgb(Color c, bool linear)
        {
            Color l = linear ? c.linear : c;
            return new double3(l.r, l.g, l.b);
        }
    }
}
