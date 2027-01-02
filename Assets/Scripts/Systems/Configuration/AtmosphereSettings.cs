using UnityEngine;
using Unity.Mathematics;
using Sonoma.Core.Rendering;

namespace Sonoma.Systems.Configuration
{
    // A world's air (Docs/Atmosphere_Plan.md, A8): the one home of its sky's settings, one asset per
    // world, referenced from TerrainSettings.Atmosphere. None there is no air: a black sky and no haze.
    //
    // AtmosphereModel reads it, through ToScattering, and AtmosphereLuts bakes its tables from that;
    // the skybox, the terrain and the sea all draw the one model, so the sky's colour, the sunlight,
    // the ambient and the haze come from these fields alone. Validated by AtmosphereModel.Create when
    // the terrain starts and whenever the inspector changes them; a value it refuses keeps the last
    // good tables. Defaults are AtmosphereScattering.EarthLike, with colours in sRGB.
    [CreateAssetMenu(fileName = "Atmosphere", menuName = "Sonoma/Atmosphere Settings")]
    public class AtmosphereSettings : ScriptableObject
    {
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

        [Header("Ozone")]
        [Tooltip("Ozone's absorption at the layer's peak, in millionths per metre, for red, green and blue. It " +
                 "absorbs orange and does not scatter, so the zenith stays blue at twilight. Earth's is 0.65, " +
                 "1.881, 0.085; 0 turns it off.")]
        public Vector3 OzoneAbsorption = new Vector3(0.65f, 1.881f, 0.085f);
        [Tooltip("Metres above the base surface of the ozone layer's peak. Earth's is 25 km.")]
        public float OzoneCentre = 25000f;
        [Tooltip("The ozone layer's full width in metres: a tent falling to 0 half of it either side of the " +
                 "peak. Earth's is 30 km, from 10 to 40 km.")]
        [Min(1f)]
        public float OzoneWidth = 30000f;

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
        [Tooltip("The colour of the light a ring's sunlit side sheds on its dark side, which has it overhead like a moon.")]
        public Color ReflectedColour = new Color(0.7f, 0.84f, 1f, 1f);
        [Tooltip("The strength of that light, as a share of the sun's. By the ground's reflectance and the size of the lit " +
                 "side in the sky it would be about 0.05 on the wide ring and 0.01 on the narrow one. 0 is none. It does " +
                 "nothing on a planet or under an axial light.")]
        [Range(0f, 1f)]
        public float ReflectedStrength = 0f;
        [Tooltip("Raises what the air scatters along a ray entering it from outside at a grazing angle: the " +
                 "limb's rim seen from orbit. 0 leaves the rim to the path length.")]
        [Min(0f)]
        public float RimStrength = 0f;

        [Header("Sun")]
        [Tooltip("The sun disc's angular radius in degrees. The real sun's is 0.27. Inside a cylinder it is also the " +
                 "width of the penumbra the world's own shadow has.")]
        [Range(0.05f, 5f)]
        public float SunAngularRadius = 0.5f;
        [Tooltip("The disc's brightness over the scene's light: above 1, bloom picks it up.")]
        [Min(0f)]
        public float SunDiscIntensity = 20f;
        [Tooltip("The glow round the sun seen from above the air, where there is no haze to make one.")]
        [Min(0f)]
        public float SunGlowStrength = 0.5f;
        [Tooltip("Light a cylinder by a line along its axis, a sun tube, in place of the scene's directional light: every " +
                 "point has it straight overhead and nothing inside casts its shadow. The light's colour and intensity " +
                 "stay the scene's; its direction is not used. Turn the directional light's shadows off with it.")]
        public bool AxialLight = false;
        [Tooltip("The sun tube's radius in metres, the glowing line the sky draws along the axis; its brightness is " +
                 "SunDiscIntensity.")]
        [Min(1f)]
        public float AxialLightRadius = 100f;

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
                ReflectedLight      = Rgb(ReflectedColour, linear) * ReflectedStrength,
                RimStrength         = RimStrength,
                OzoneAbsorption     = new double3(OzoneAbsorption.x, OzoneAbsorption.y, OzoneAbsorption.z) * Micro,
                OzoneCentre         = OzoneCentre,
                OzoneWidth          = OzoneWidth,
                SunAngularRadius    = SunAngularRadius * math.PI_DBL / 180.0,
                AxialLight          = AxialLight,
                AxialLightRadius    = AxialLightRadius,
            };
        }

        // _SonomaSunDisc: (cos of the angular radius, the disc's intensity, the glow's strength, the sun tube's radius
        // under an axial light or 0).
        public Vector4 SunDiscParams =>
            new Vector4(Mathf.Cos(SunAngularRadius * Mathf.Deg2Rad), SunDiscIntensity, SunGlowStrength, AxialLight ? AxialLightRadius : 0f);

        static double3 Rgb(Color c, bool linear)
        {
            Color l = linear ? c.linear : c;
            return new double3(l.r, l.g, l.b);
        }
    }
}
