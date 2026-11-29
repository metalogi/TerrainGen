using System;
using System.Diagnostics;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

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
    // Textures, not a persistent NativeArray, because nothing else reads them on the CPU, and because
    // an edit-mode owner that the domain reload forgets must not leak native memory: a texture with
    // HideAndDontSave is only a texture.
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
        static readonly int GroundId        = Shader.PropertyToID("_SonomaAirGround");
        static readonly int SunAboveId      = Shader.PropertyToID("_SonomaSunAbove");
        static readonly int SunDiscId       = Shader.PropertyToID("_SonomaSunDisc");

        public Texture2D Transmittance { get; private set; }
        public Texture2D Ambient       { get; private set; }

        // The last bake's time on the main thread, from scheduling to the textures' upload.
        public double LastBakeMs { get; private set; }

        public AtmosphereLuts()
        {
            Transmittance = Make("Sonoma Atmosphere Transmittance", AtmosphereTables.TransmittanceWidth, AtmosphereTables.TransmittanceHeight);
            Ambient       = Make("Sonoma Atmosphere Ambient",       AtmosphereTables.AmbientWidth,       AtmosphereTables.AmbientHeight);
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
        //   _SonomaAirGround       (the ground albedo, rgb)
        //   _SonomaSunAbove        (the sun's light above the air, rgb, 1 / T(0, 1); 1 with air, 0 without)
        //   _SonomaSunDisc         (cos of the disc's angular radius; its intensity; the glow's strength)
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
            Shader.SetGlobalVector(GroundId,       Rgb(a.GroundAlbedo));
            double3 above = 1.0 / m.ZenithTransmittance;
            Shader.SetGlobalVector(SunAboveId, new Vector4((float)above.x, (float)above.y, (float)above.z, 1f));
            Shader.SetGlobalVector(SunDiscId, sunDisc);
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
            Shader.SetGlobalVector(GroundId, Vector4.zero);
            Shader.SetGlobalVector(SunAboveId, Vector4.zero);
            Shader.SetGlobalVector(SunDiscId, Vector4.zero);
        }

        static Vector4 Rgb(double3 c) => new Vector4((float)c.x, (float)c.y, (float)c.z, 0f);

        public void Dispose()
        {
            if (Shader.GetGlobalTexture(TransmittanceId) == Transmittance) PushNone();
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
