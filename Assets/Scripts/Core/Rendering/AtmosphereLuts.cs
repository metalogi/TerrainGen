using System;
using System.Diagnostics;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using Sonoma.Core.Surface;

namespace Sonoma.Core.Rendering
{
    // The atmosphere's two tables as textures (Docs/Atmosphere_Plan.md, A3), and the shader globals the
    // sky reads them and the model by.
    //
    // Bake runs AtmosphereTransmittanceJob over every transmittance texel on the workers, then
    // AtmosphereAmbientJob over the ambient, which reads the transmittance, and waits: a few tens of
    // milliseconds, which is what lets TerrainRoot bake again whenever the settings change, during play
    // and in edit mode. The arrays live only for the bake; the textures are kept and refilled.
    //
    // Textures, not a persistent NativeArray, because an edit-mode owner that the domain reload forgets
    // must not leak native memory: a texture with HideAndDontSave is only a texture. The CPU reads the
    // tables from managed copies, SunTable and AmbientTable, the texels the textures hold to their
    // half precision, so the scene's ambient probe (A7) reads the numbers the shader reads.
    public sealed class AtmosphereLuts : IDisposable
    {
        public const string TransmittanceGlobal = "_SonomaTransmittanceLut";
        public const string AmbientGlobal       = "_SonomaAmbientLut";

        static readonly int TransmittanceId = Shader.PropertyToID(TransmittanceGlobal);
        static readonly int AmbientId       = Shader.PropertyToID(AmbientGlobal);
        static readonly int RayleighId      = Shader.PropertyToID("_SonomaAirRayleigh");
        static readonly int MieId           = Shader.PropertyToID("_SonomaAirMie");
        static readonly int ShapeId         = Shader.PropertyToID("_SonomaAirShape");
        static readonly int NightId         = Shader.PropertyToID("_SonomaAirNight");
        static readonly int NightAmbientId  = Shader.PropertyToID("_SonomaAirNightAmbient");
        static readonly int ReflectedId     = Shader.PropertyToID("_SonomaAirReflected");
        static readonly int GroundId        = Shader.PropertyToID("_SonomaAirGround");
        static readonly int SunAboveId      = Shader.PropertyToID("_SonomaSunAbove");
        static readonly int SunDiscId       = Shader.PropertyToID("_SonomaSunDisc");
        static readonly int OzoneId         = Shader.PropertyToID("_SonomaAirOzone");
        static readonly int OzoneLayerId    = Shader.PropertyToID("_SonomaAirOzoneLayer");

        public Texture2D Transmittance { get; private set; }
        public Texture2D Ambient       { get; private set; }

        // The last bake's tables on the CPU, as the textures hold them. Filled in place by every bake,
        // so a reader made once stays current and nothing allocates after the first.
        public ArrayTable TransmittanceTable { get; }
        public ArrayTable AmbientTable       { get; }

        // The sun's light read from the last bake, as SonomaSunTable reads it.
        public TableSun<ArrayTable> SunTable(double top) => new TableSun<ArrayTable> { Table = TransmittanceTable, Top = top };

        // The last bake's time on the main thread, from scheduling to the textures' upload.
        public double LastBakeMs { get; private set; }

        public AtmosphereLuts()
        {
            Transmittance = Make("Sonoma Atmosphere Transmittance", AtmosphereTables.TransmittanceWidth, AtmosphereTables.TransmittanceHeight);
            Ambient       = Make("Sonoma Atmosphere Ambient",       AtmosphereTables.AmbientWidth,       AtmosphereTables.AmbientHeight);
            TransmittanceTable = new ArrayTable
            {
                Data  = new double3[AtmosphereTables.TransmittanceWidth * AtmosphereTables.TransmittanceHeight],
                Width = AtmosphereTables.TransmittanceWidth,
            };
            AmbientTable = new ArrayTable
            {
                Data  = new double3[AtmosphereTables.AmbientWidth * AtmosphereTables.AmbientHeight],
                Width = AtmosphereTables.AmbientWidth,
            };
        }

        static void Copy(NativeArray<half4> from, double3[] to)
        {
            for (int i = 0; i < to.Length; i++)
                to[i] = new double3(from[i].x, from[i].y, from[i].z);
        }

        static Texture2D Make(string name, int width, int height) =>
            new Texture2D(width, height, TextureFormat.RGBAHalf, mipChain: false, linear: true)
            {
                name       = name,
                wrapMode   = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                hideFlags  = HideFlags.HideAndDontSave,
            };

        public void Bake(in AtmosphereModel model)
        {
            var clock = Stopwatch.StartNew();
            var transmittance = new NativeArray<half4>(AtmosphereTables.TransmittanceWidth * AtmosphereTables.TransmittanceHeight,
                                                       Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
            var ambient       = new NativeArray<half4>(AtmosphereTables.AmbientWidth * AtmosphereTables.AmbientHeight,
                                                       Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
            try
            {
                JobHandle t = new AtmosphereTransmittanceJob { Model = model, Transmittance = transmittance }
                    .Schedule(transmittance.Length, 64);
                new AtmosphereAmbientJob { Model = model, Transmittance = transmittance, Ambient = ambient }
                    .Schedule(ambient.Length, 1, t).Complete();

                Transmittance.SetPixelData(transmittance, 0);
                Transmittance.Apply(updateMipmaps: false, makeNoLongerReadable: false);
                Ambient.SetPixelData(ambient, 0);
                Ambient.Apply(updateMipmaps: false, makeNoLongerReadable: false);
                Copy(transmittance, TransmittanceTable.Data);
                Copy(ambient, AmbientTable.Data);
            }
            finally
            {
                transmittance.Dispose();
                ambient.Dispose();
            }
            LastBakeMs = clock.Elapsed.TotalMilliseconds;
        }

        public void Push()
        {
            Shader.SetGlobalTexture(TransmittanceId, Transmittance);
            Shader.SetGlobalTexture(AmbientId, Ambient);
        }

        // The model's numbers, as the shader reads them (SonomaSky.hlsl):
        //   _SonomaAirRayleigh     (Rayleigh scattering per metre, rgb; 1 / its scale height)
        //   _SonomaAirMie          (Mie scattering, Mie extinction, per metre; 1 / its scale height; g)
        //   _SonomaAirShape        (the top of the air, metres; sky intensity; multiple scattering; rim)
        //   _SonomaAirNight        (the night sky, rgb)
        //   _SonomaAirNightAmbient (the night ambient, rgb)
        //   _SonomaAirReflected    (the light a ring's day side sheds on its night side, rgb; 0 elsewhere)
        //   _SonomaAirGround       (the ground albedo, rgb)
        //   _SonomaAirOzone        (ozone absorption at the layer's peak, rgb)
        //   _SonomaAirOzoneLayer   (the layer's centre and half width, metres)
        //   _SonomaSunAbove        (the sun's light above the air, rgb, 1 / T(0, 1); 1 with air, 0 without)
        //   _SonomaSunDisc         (cos of the disc's angular radius; its intensity; the glow's strength; the sun tube's
        //                          radius under an axial light, 0 without)
        public static void PushModel(in AtmosphereModel m, Vector4 sunDisc)
        {
            var a = m.Air;
            Shader.SetGlobalVector(RayleighId, new Vector4((float)a.RayleighScatter.x, (float)a.RayleighScatter.y,
                                                           (float)a.RayleighScatter.z, (float)(1.0 / a.RayleighScaleHeight)));
            Shader.SetGlobalVector(MieId, new Vector4((float)a.MieScatter, (float)m.MieExtinction,
                                                      (float)(1.0 / a.MieScaleHeight), (float)a.MieAnisotropy));
            Shader.SetGlobalVector(ShapeId, new Vector4((float)a.Height, (float)a.SkyIntensity,
                                                        (float)a.MultiScatter, (float)a.RimStrength));
            Shader.SetGlobalVector(NightId,        Rgb(a.NightSky));
            Shader.SetGlobalVector(NightAmbientId, Rgb(a.NightAmbient));
            Shader.SetGlobalVector(ReflectedId,    m.Surface.Type == SurfaceType.Cylinder && !m.Axial ? Rgb(a.ReflectedLight) : Vector4.zero);
            Shader.SetGlobalVector(GroundId,       Rgb(a.GroundAlbedo));
            double3 above = 1.0 / m.ZenithTransmittance;
            Shader.SetGlobalVector(SunAboveId, new Vector4((float)above.x, (float)above.y, (float)above.z, 1f));
            Shader.SetGlobalVector(SunDiscId, sunDisc);
            Shader.SetGlobalVector(OzoneId, Rgb(a.OzoneAbsorption));
            Shader.SetGlobalVector(OzoneLayerId, new Vector4((float)a.OzoneCentre, (float)(0.5 * a.OzoneWidth), 0f, 0f));
        }

        // No air: black tables and a w of 0, which the shader reads as no atmosphere. Every scene pushes
        // one or the other, so none draws another's sky.
        public static void PushNone()
        {
            Shader.SetGlobalTexture(TransmittanceId, Texture2D.blackTexture);
            Shader.SetGlobalTexture(AmbientId, Texture2D.blackTexture);
            Shader.SetGlobalVector(RayleighId, Vector4.zero);
            Shader.SetGlobalVector(MieId, Vector4.zero);
            Shader.SetGlobalVector(ShapeId, Vector4.zero);
            Shader.SetGlobalVector(NightId, Vector4.zero);
            Shader.SetGlobalVector(NightAmbientId, Vector4.zero);
            Shader.SetGlobalVector(ReflectedId, Vector4.zero);
            Shader.SetGlobalVector(GroundId, Vector4.zero);
            Shader.SetGlobalVector(SunAboveId, Vector4.zero);
            Shader.SetGlobalVector(SunDiscId, Vector4.zero);
            Shader.SetGlobalVector(OzoneId, Vector4.zero);
            // A half width of 1, not 0, so the tent never divides by zero.
            Shader.SetGlobalVector(OzoneLayerId, new Vector4(0f, 1f, 0f, 0f));
        }

        static Vector4 Rgb(double3 c) => new Vector4((float)c.x, (float)c.y, (float)c.z, 0f);

        // The scene's ambient probe at the absolute point p (A7): the ambient the terrain's shader gives a
        // surface there, for a surface of any normal, from the last bake's tables, times the main light's
        // colour as the shader multiplies by it. AtmosphereTables.ProbeCoefficients has the convention.
        // A struct; nothing allocates.
        public SphericalHarmonicsL2 AmbientProbe(in AtmosphereModel model, double3 p, double3 toSun, Color light)
        {
            AtmosphereTables.AmbientAt(model, SunTable(model.Air.Height), AmbientTable, p, toSun,
                                       out double3 sky, out double3 ground, out double3 up);
            // Inside a cylinder's own shadow the day part goes, as SonomaAmbient scales it.
            double shadow = model.SunVisibility(p, toSun);
            AtmosphereTables.ProbeCoefficients(sky * shadow, ground * shadow, model.Air.NightAmbient, out double3 l0, out double3 l1);
            var sh = new SphericalHarmonicsL2();
            for (int c = 0; c < 3; c++)
            {
                double k = light[c];
                sh[c, 0] = (float)(l0[c] * k);
                sh[c, 1] = (float)(l1[c] * up.y * k);
                sh[c, 2] = (float)(l1[c] * up.z * k);
                sh[c, 3] = (float)(l1[c] * up.x * k);
            }
            AddReflected(ref sh, model.ReflectedLight(up, toSun, out double3 toGlow), toGlow, light);
            return sh;
        }

        // A ring's reflected light in the probe: a light from one direction, whose clamped cosine no nine
        // coefficients hold exactly. These are its first three bands, 1/4, 1/2 cos and 5/32 (3 cos^2 - 1), in
        // the convention above, with Unity's L2 order of xy, yz, 3z^2 - 1, xz and x^2 - y^2: within a tenth
        // of the light of the clamped cosine everywhere.
        static void AddReflected(ref SphericalHarmonicsL2 sh, double3 glow, double3 d, Color light)
        {
            const double k2 = 5.0 / 32.0;
            for (int c = 0; c < 3; c++)
            {
                double k = glow[c] * light[c];
                sh[c, 0] += (float)(k * 0.25);
                sh[c, 1] += (float)(k * 0.5 * d.y);
                sh[c, 2] += (float)(k * 0.5 * d.z);
                sh[c, 3] += (float)(k * 0.5 * d.x);
                sh[c, 4] += (float)(k * k2 * 6.0 * d.x * d.y);
                sh[c, 5] += (float)(k * k2 * 6.0 * d.y * d.z);
                sh[c, 6] += (float)(k * k2 * (1.5 * d.z * d.z - 0.5));
                sh[c, 7] += (float)(k * k2 * 6.0 * d.x * d.z);
                sh[c, 8] += (float)(k * k2 * 1.5 * (d.x * d.x - d.y * d.y));
            }
        }

        // The main light's colour as the shader's ml.color has it: linear and times its intensity in a
        // linear project, with its colour temperature where the pipeline uses one.
        public static Color LightColour(Light light, bool linear)
        {
            Color c = (linear ? light.color.linear : light.color) * light.intensity;
            if (GraphicsSettings.lightsUseColorTemperature && light.useColorTemperature)
                c *= Mathf.CorrelatedColorTemperatureToRGB(light.colorTemperature);
            c.a = 1f;
            return c;
        }

        // Raised in edit mode when Dispose unbinds the tables the shaders were reading, so the
        // Editor can put its own sky back (TerrainRoot): a test or an edit-mode teardown would
        // otherwise leave the Scene and Game views black until the next OnValidate.
        public static event Action UnboundInEditMode;

        public void Dispose()
        {
            if (Transmittance != null && Shader.GetGlobalTexture(TransmittanceId) == Transmittance)
            {
                PushNone();
                if (!Application.isPlaying) UnboundInEditMode?.Invoke();
            }
            Destroy(Transmittance);
            Destroy(Ambient);
            Transmittance = null;
            Ambient       = null;
        }

        static void Destroy(UnityEngine.Object o)
        {
            if (o == null) return;
            if (Application.isPlaying) UnityEngine.Object.Destroy(o);
            else                       UnityEngine.Object.DestroyImmediate(o);
        }
    }
}
