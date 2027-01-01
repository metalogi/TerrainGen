using System;
using Unity.Mathematics;
using UnityEngine;
using Sonoma.Systems.Configuration;

namespace Sonoma.Core.Content
{
    // Hands the wind to the shaders that bend to it (SonomaWind.hlsl), every frame, as TerrainRoot's other globals are.
    // Settings changed during play are taken up the same frame, and ones that cannot be used leave the last that could.
    public sealed class TerrainWind
    {
        static readonly int GustsId = Shader.PropertyToID("_SonomaGusts");
        static readonly int PhaseId = Shader.PropertyToID("_SonomaGustPhase");
        static readonly int WindId  = Shader.PropertyToID("_SonomaWind");
        static readonly int GrassId = Shader.PropertyToID("_SonomaWindGrass");
        static readonly int TreesId = Shader.PropertyToID("_SonomaWindTrees");

        // The most a tree's own sway adds to its lean, downwind and across it: SONOMA_TREE_SWAY and SONOMA_TREE_ACROSS.
        public const float Sway = 0.6f, Across = 0.25f;

        readonly WindSettings _settings;
        readonly Vector4[]    _gusts = new Vector4[WindField.Gusts];
        WindConfig _config;
        WindField  _field;

        public ref readonly WindField Field => ref _field;

        // The furthest any part of a tree of size 1 is moved, in metres, which its culling has to allow for.
        public float MostLean => _settings.Strength * (_settings.TreeLean * (1f + _settings.Gustiness) * (1f + Sway + Across) + 2f * _settings.BranchStir);

        // Throws, naming the settings, what cannot blow.
        public TerrainWind(WindSettings settings)
        {
            _settings = settings;
            if (!(settings.TreeFade.x >= 0f && settings.TreeFade.y > settings.TreeFade.x))
                throw new ArgumentException($"WindSettings '{settings.name}': the trees must come to rest over some distance, from near to far.");
            try { Take(settings.ToConfig()); }
            catch (ArgumentOutOfRangeException e) { throw new ArgumentException($"WindSettings '{settings.name}': {e.Message}"); }
        }

        void Take(in WindConfig config)
        {
            _field  = WindField.Create(config);
            _config = config;
            for (int i = 0; i < WindField.Gusts; i++)
            {
                float3 k  = (float3)_field.Cycles[i] / (float)WindField.Period;
                _gusts[i] = new Vector4(k.x, k.y, k.z, _field.Amplitude[i]);
            }
        }

        // `time` in seconds: TerrainRoot's, which WaveTimeOverride stops for the waves and for this alike. Allocates nothing.
        public void Push(double time)
        {
            var c = _settings.ToConfig();
            if (math.any(c.Direction != _config.Direction) || c.Speed != _config.Speed || c.Gustiness != _config.Gustiness || c.Seed != _config.Seed)
                if (math.lengthsq(c.Direction) > 1e-6f) Take(c);

            float  s = _settings.Strength;
            float3 d = _field.Direction;
            Shader.SetGlobalVectorArray(GustsId, _gusts);
            Shader.SetGlobalVector(PhaseId, (Vector4)_field.PhaseAt(time));
            Shader.SetGlobalVector(WindId, new Vector4(d.x, d.y, d.z, WindField.ClockAt(time)));
            Shader.SetGlobalVector(GrassId, new Vector4(s * math.radians(_settings.GrassBend), s * math.radians(_settings.UndergrowthBend), _settings.Flutter, s * _settings.Sheen));
            Shader.SetGlobalVector(TreesId, new Vector4(s * _settings.TreeLean, s * _settings.BranchStir, _settings.TreeFade.x,
                                                        1f / math.max(_settings.TreeFade.y - _settings.TreeFade.x, 1e-3f)));
        }

        // Still air, which is what unset globals read as.
        public static void PushNone()
        {
            Shader.SetGlobalVector(GrassId, Vector4.zero);
            Shader.SetGlobalVector(TreesId, Vector4.zero);
        }
    }
}
