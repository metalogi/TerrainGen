using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using Sonoma.Core.Generation;
using Sonoma.Systems.Configuration;

namespace Sonoma.Core.Rendering
{
    // The ground's textures as the shader reads them (SonomaGround.hlsl; Docs/M7_Content_Plan.md, M7c):
    // two texture arrays with a slice for each GroundMaterial the scene's biomes, rock and beach use,
    // and the tables that say which biome draws which slice.
    //
    // The arrays are put together on the GPU when the terrain is built, by copying the textures as
    // imported, so there is no array asset to keep in step with them. Everything is pushed as globals,
    // for the reason the biome colours are. The numbers are read from the assets on every push, so they
    // can be tuned during play; a push allocates nothing.
    public sealed class GroundTextures : IDisposable
    {
        public const int   MaxSlices = 8;     // SONOMA_MAX_GROUND in SonomaGround.hlsl
        public const float WideScale = 16f;   // SONOMA_GROUND_WIDE

        public const string ParamsGlobal = "_SonomaGroundParams";

        static readonly int AlbedoId = Shader.PropertyToID("_SonomaGroundAlbedo");
        static readonly int DetailId = Shader.PropertyToID("_SonomaGroundDetail");
        static readonly int ParamsId = Shader.PropertyToID(ParamsGlobal);
        static readonly int SliceId  = Shader.PropertyToID("_SonomaGroundSlice");
        static readonly int LowId    = Shader.PropertyToID("_SonomaGroundLow");
        static readonly int HighId   = Shader.PropertyToID("_SonomaGroundHigh");
        static readonly int FadeId   = Shader.PropertyToID("_SonomaGroundFade");
        static readonly int ShoreId  = Shader.PropertyToID("_SonomaGroundShore");
        static readonly int BeachId  = Shader.PropertyToID("_SonomaGroundBeach");
        static readonly int MixId    = Shader.PropertyToID("_SonomaGroundMix");
        static readonly int BumpId   = Shader.PropertyToID("_SonomaGroundBump");
        static readonly int BumpsId  = Shader.PropertyToID("_SonomaGroundBumps");

        readonly GroundSettings       _settings;
        readonly List<GroundMaterial> _slices = new List<GroundMaterial>();
        readonly int                  _rock, _beach;
        readonly Vector4[]            _slice = new Vector4[MaxSlices];
        // Which biomes draw slice s: 1 at each of biomes 0..3 and 4..7 that does, 0 at the rest.
        readonly Vector4[]            _low = new Vector4[MaxSlices], _high = new Vector4[MaxSlices];
        Texture2DArray                _albedo, _detail;
        Texture3D                     _bumps;

        // What the shader reads with no ground textures: a sampler must have something bound even
        // where no fragment reaches it. One pair, made once and kept for the process.
        static Texture2DArray s_none;
        static Texture3D      s_noBumps;

        public int SliceCount => _slices.Count;
        public GroundMaterial SliceMaterial(int slice) => _slices[slice];

        // Refuses, naming the asset, what the shader could only draw wrongly: a biome with no ground,
        // textures that cannot share an array, more grounds than slices.
        public GroundTextures(GroundSettings settings, BiomeDefinition[] biomes)
        {
            _settings = settings;
            if (settings.Rock == null || settings.Beach == null)
                throw new ArgumentException($"GroundSettings '{settings.name}' needs both a Rock and a Beach material.");
            for (int b = 0; b < biomes.Length && b < Biomes.MaxBiomes; b++)
            {
                if (biomes[b] == null) continue;   // MacroLayerSettings.ToConfig refuses it by name
                if (biomes[b].Ground == null)
                    throw new ArgumentException($"Biome '{biomes[b].name}' has no Ground material, and the scene has GroundSettings.");
                int s = Slice(biomes[b].Ground);
                if (b < 4) _low[s][b] = 1f; else _high[s][b - 4] = 1f;
            }
            _rock  = Slice(settings.Rock);
            _beach = Slice(settings.Beach);

            // Both checked before either is made, so a refusal leaves nothing to dispose.
            Check("Albedo", m => m.Albedo);
            Check("Detail", m => m.Detail);
            _albedo = Pack("Albedo", m => m.Albedo);
            _detail = Pack("Detail", m => m.Detail);
            _bumps  = GroundBumpJob.Bake();
        }

        int Slice(GroundMaterial material)
        {
            int s = _slices.IndexOf(material);
            if (s >= 0) return s;
            if (_slices.Count == MaxSlices)
                throw new ArgumentException($"The biomes, rock and beach use more than {MaxSlices} ground materials.");
            _slices.Add(material);
            return _slices.Count - 1;
        }

        void Check(string map, Func<GroundMaterial, Texture2D> of)
        {
            Texture2D first = null;
            foreach (GroundMaterial m in _slices)
            {
                Texture2D t = of(m);
                if (t == null) throw new ArgumentException($"Ground material '{m.name}' has no {map} texture.");
                first ??= t;
                if (t.width != first.width || t.height != first.height || t.graphicsFormat != first.graphicsFormat ||
                    t.mipmapCount != first.mipmapCount)
                    throw new ArgumentException(
                        $"Ground material '{m.name}': its {map} is {t.width} x {t.height} {t.graphicsFormat} with " +
                        $"{t.mipmapCount} mips, and '{_slices[0].name}' has {first.width} x {first.height} " +
                        $"{first.graphicsFormat} with {first.mipmapCount}. One array holds them all, so they must match.");
            }
        }

        Texture2DArray Pack(string map, Func<GroundMaterial, Texture2D> of)
        {
            Texture2D first = of(_slices[0]);
            var array = new Texture2DArray(first.width, first.height, _slices.Count, first.graphicsFormat,
                                           TextureCreationFlags.MipChain, first.mipmapCount)
            {
                name       = "Sonoma ground " + map,
                wrapMode   = TextureWrapMode.Repeat,
                filterMode = FilterMode.Trilinear,
                anisoLevel = 8,
                hideFlags  = HideFlags.HideAndDontSave,
            };
            // Gives up the CPU copy before the slices are copied in, on the GPU alone.
            array.Apply(false, true);
            for (int s = 0; s < _slices.Count; s++) Graphics.CopyTexture(of(_slices[s]), 0, array, s);
            return array;
        }

        // Every frame, with TerrainRoot's other globals. ocean says whether the scene has a sea, and so
        // a beach; linear, whether colours are to be handed over linear.
        public void Push(bool ocean, float seaLevel, bool linear)
        {
            GroundSettings g = _settings;
            int broken = 0;
            for (int s = 0; s < _slices.Count; s++)
            {
                GroundMaterial m = _slices[s];
                _slice[s] = new Vector4(1f / GroundMaterial.SnapPeriod(m.Period), m.AlbedoStrength, m.NormalStrength, m.RoughnessScale);
                if (m.BreakTiling) broken |= 1 << s;
            }
            Color beach = linear ? g.BeachColor.linear : g.BeachColor;
            Shader.SetGlobalTexture(AlbedoId, _albedo);
            Shader.SetGlobalTexture(DetailId, _detail);
            Shader.SetGlobalVectorArray(SliceId, _slice);
            Shader.SetGlobalVectorArray(LowId, _low);
            Shader.SetGlobalVectorArray(HighId, _high);
            Shader.SetGlobalVector(FadeId, new Vector4(g.NearFadeStart, g.NearFadeEnd, g.WideFadeStart, g.WideFadeEnd));
            Shader.SetGlobalVector(ShoreId, new Vector4(seaLevel + g.BeachFull, seaLevel + g.BeachEnd, g.BeachCold, ocean ? 1f : 0f));
            Shader.SetGlobalVector(BeachId, new Vector4(beach.r, beach.g, beach.b, 0f));
            Shader.SetGlobalVector(MixId, new Vector4(g.HeightBlend, g.WideStrength, g.WetDarken, g.WetGloss));
            Shader.SetGlobalTexture(BumpsId, _bumps);
            Shader.SetGlobalVector(BumpId, new Vector4(1f / BumpRepeat(g.BumpSize), g.BumpStrength, 0f, 0f));
            Shader.SetGlobalVector(ParamsId, new Vector4(_slices.Count, _rock, _beach, broken));
        }

        // The metres the smallest bumps repeat in, by how wide they are to be. A power of two, as a texture's
        // period is, so that they stay put through a rebase, and at most a quarter of the origin's modulus,
        // because the largest are four times as wide.
        public static float BumpRepeat(float size) =>
            Mathf.Pow(2f, Mathf.Clamp(Mathf.Round(Mathf.Log(Mathf.Max(size, 1f) * GroundBumpJob.Cells, 2f)), 5f, 8f));

        // No ground textures: a count of 0, what an unset global reads as, is flat colours.
        public static void PushNone()
        {
            if (s_none == null)
            {
                s_none = new Texture2DArray(1, 1, 1, TextureFormat.RGBA32, false)
                    { name = "Sonoma no ground", hideFlags = HideFlags.HideAndDontSave };
                s_none.SetPixels32(new[] { new Color32(128, 128, 128, 128) }, 0);
                s_none.Apply(false, true);
                s_noBumps = new Texture3D(1, 1, 1, TextureFormat.RGBA32, false)
                    { name = "Sonoma no bumps", hideFlags = HideFlags.HideAndDontSave };
                s_noBumps.Apply(false, true);
            }
            Shader.SetGlobalTexture(BumpsId, s_noBumps);
            Shader.SetGlobalTexture(AlbedoId, s_none);
            Shader.SetGlobalTexture(DetailId, s_none);
            Shader.SetGlobalVector(ParamsId, Vector4.zero);
        }

        // Unbinds the arrays first, so nothing drawn after this reads a texture that is gone.
        public void Dispose()
        {
            if (_albedo == null && _detail == null) return;
            if (Shader.GetGlobalTexture(AlbedoId) == _albedo) PushNone();
            Release(ref _albedo);
            Release(ref _detail);
            Release(ref _bumps);
        }

        static void Release<T>(ref T texture) where T : Texture
        {
            if (texture == null) return;
            if (Application.isPlaying) UnityEngine.Object.Destroy(texture); else UnityEngine.Object.DestroyImmediate(texture);
            texture = null;
        }
    }
}
