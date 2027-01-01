using System;
using System.Linq;
using NUnit.Framework;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using Sonoma.Core.Content;
using Sonoma.Core.CoordinateSpace;
using Sonoma.Core.Quadtree;
using Sonoma.Systems.Configuration;

namespace Sonoma.Tests
{
    // The wind (Docs/M7_Content_Plan.md, M7g, H5): that it stays where it is through rebases, that the shader has it as the
    // C# does, what it may and may not move, and that still air is the picture there was without it. Editor-only: it
    // draws on the GPU.
    public class WindTests
    {
        static WindSettings Shipped => AssetDatabase.LoadAssetAtPath<WindSettings>("Assets/Settings/Wind.asset");

        [TearDown]
        public void TearDown()
        {
            TerrainWind.PushNone();
            ChunkJobRunner.DisposeIndices();
        }

        // -- The gusts -------------------------------------------------------

        // Every gust of any seed is 30 to 230 m long, fits a whole number of times into the textures' modulus, travels downwind and
        // is nothing in the mean.
        [Test]
        public void GustsTravelDownwindAndRepeat()
        {
            Assert.AreEqual(WorldOriginSystem.TextureModulus, WindField.Period);
            var rng = new Unity.Mathematics.Random(0x91D5u);
            double shortest = 1e9, longest = 0.0;
            for (uint seed = 0; seed < 200; seed++)
            {
                var w = WindField.Create(new WindConfig { Direction = rng.NextFloat3Direction() * rng.NextFloat(0.1f, 9f), Speed = 8f, Gustiness = 1f, Seed = seed });
                Assert.AreEqual(1f, math.length(w.Direction), 1e-6f); Assert.AreEqual(1f, math.csum(w.Amplitude), 1e-6f);
                for (int i = 0; i < WindField.Gusts; i++)
                {
                    double length = WindField.Period / math.length((double3)w.Cycles[i]);
                    shortest = math.min(shortest, length); longest = math.max(longest, length);
                    Assert.Greater(w.Frequency[i], 0.0);
                    Assert.Greater(math.dot((double3)w.Cycles[i], w.Direction), 0.0, "a gust travels upwind");
                }
                double3 p = rng.NextDouble3(-1e4, 1e4);
                double here = w.Gust(p, 12.0);
                Assert.AreEqual(here, w.Gust(p + WindField.Period * (double3)rng.NextInt3(-5, 6), 12.0), 1e-8);
                Assert.LessOrEqual(math.abs(here), 1.0);
            }
            TestContext.WriteLine($"gusts {shortest:F0} to {longest:F0} m long");
            Assert.Greater(shortest, 29.0); Assert.Less(longest, 230.0);

            var f = WindField.Create(Shipped.ToConfig());
            double sum = 0.0, most = 0.0;
            for (int k = 0; k < 40000; k++) { double g = f.Gust(rng.NextDouble3(0.0, 1024.0), 3.0); sum += g / 40000.0; most = math.max(most, math.abs(g)); }
            TestContext.WriteLine($"shipped: mean {sum:F4}, hardest {most:F2}");
            Assert.AreEqual(0.0, sum, 0.01); Assert.Greater(most, 0.5 * Shipped.Gustiness);
        }

        [Test]
        public void WhatCannotBlowIsRefused()
        {
            var good = Shipped.ToConfig();
            void Refused(Func<WindConfig, WindConfig> change) => Assert.Throws<ArgumentOutOfRangeException>(() => WindField.Create(change(good)));
            Refused(c => { c.Direction = 0f; return c; });           Refused(c => { c.Direction = float.NaN; return c; });
            Refused(c => { c.Direction = float.PositiveInfinity; return c; });
            Refused(c => { c.Speed = -1f; return c; });              Refused(c => { c.Speed = float.NaN; return c; });
            Refused(c => { c.Gustiness = 1.1f; return c; });

            ScatterJobTests.LogAssertMatch(LogType.Error, "No wind.*come to rest");
            using var w = new ScatterJobTests.World(null, null, null, s => s.TreeFade = new Vector2(400f, 200f));
            w.Root.RunFrame();
            Assert.AreEqual(Vector4.zero, Shader.GetGlobalVector("_SonomaWindGrass")); Assert.AreEqual(Vector4.zero, Shader.GetGlobalVector("_SonomaWindTrees"));
        }

        // At one place on an Earth, through a thousand rebases, by the shader's own float sum. With the float origin in
        // place of the textures' it would be another wind after each.
        [Test]
        public void TheWindStaysThroughRebases()
        {
            var f   = WindField.Create(Shipped.ToConfig());
            var rng = new Unity.Mathematics.Random(0x2EBA5Eu);
            double3 place = math.normalize(new double3(0.3, 0.8, -0.5)) * 6371000.0, origin = place - new double3(300.0, -200.0, 90.0);
            const double Time = 7283.4;
            double truth = f.Gust(place, Time);
            float4 phase = f.PhaseAt(Time);
            double worst = 0.0, asFloat = 0.0;
            for (int k = 0; k < 1000; k++)
            {
                origin += rng.NextDouble3Direction() * rng.NextDouble(0.0, 1000.0);
                if (math.distance(origin, place) > 2000.0) origin = place + rng.NextDouble3Direction() * 1000.0;
                float3 at = (float3)(place - origin);
                worst   = math.max(worst,   math.abs(f.Gust(at, (float3)WorldOriginSystem.TextureOrigin(origin), phase) - truth));
                asFloat = math.max(asFloat, math.abs(f.Gust(at, (float3)origin, phase) - truth));
            }
            TestContext.WriteLine($"off by {worst:E1} at most, and by {asFloat:F3} from the float origin");
            Assert.Less(worst, 1e-4); Assert.Greater(asFloat, 0.005);
        }

        // -- The shader ------------------------------------------------------

        sealed class Probe : IDisposable
        {
            public const int Count = 256;
            public readonly Vector4[] P = new Vector4[Count], U = new Vector4[Count], V = new Vector4[Count], N = new Vector4[Count];
            readonly Material      _material = new Material(AssetDatabase.LoadAssetAtPath<Shader>("Assets/Tests/EditMode/SonomaWindProbe.shader"));
            readonly RenderTexture _target   = new RenderTexture(5 * Count, 1, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
            readonly Texture2D     _read     = new Texture2D(5 * Count, 1, TextureFormat.RGBAFloat, false, true);

            public float4 this[int k, int o] => (Vector4)_read.GetPixel(5 * k + o, 0);

            public void Draw()
            {
                Assert.IsFalse(ShaderUtil.ShaderHasError(_material.shader), "the probe shader has an error");
                _material.SetVectorArray("_ProbeP", P); _material.SetVectorArray("_ProbeU", U); _material.SetVectorArray("_ProbeV", V); _material.SetVectorArray("_ProbeN", N);
                using (var commands = new UnityEngine.Rendering.CommandBuffer())
                {
                    commands.SetRenderTarget(_target);
                    commands.DrawProcedural(Matrix4x4.identity, _material, 0, MeshTopology.Triangles, 3);
                    Graphics.ExecuteCommandBuffer(commands);
                }
                var before = RenderTexture.active;
                RenderTexture.active = _target;
                _read.ReadPixels(new Rect(0, 0, 5 * Count, 1), 0, 0);
                RenderTexture.active = before;
            }

            public void Dispose() { foreach (var o in new UnityEngine.Object[] { _material, _target, _read }) UnityEngine.Object.DestroyImmediate(o); }
        }

        static Vector4 With(float3 v, float w) => new Vector4(v.x, v.y, v.z, w);

        // The shader's gust is the C#'s and the truth; blades keep their length, their feet and their facing's, and stay out of
        // the ground; and a tree's foot is still, and no part of it goes further than its culling allows for.
        [Test]
        public void TheShaderBlowsAsTheJobsDo()
        {
            const int Blade = 16;
            const double Time = 51234.5;
            var s    = Shipped;
            var wind = new TerrainWind(s);
            var rng  = new Unity.Mathematics.Random(0xB10Bu);
            double3 origin = math.normalize(new double3(1, 2, 3)) * 1592750.0;
            var textureOrigin = (float3)WorldOriginSystem.TextureOrigin(origin);
            var kept = Shader.GetGlobalVector(WorldOriginSystem.TextureOriginGlobal);
            using var probe = new Probe();
            try
            {
                Shader.SetGlobalVector(WorldOriginSystem.TextureOriginGlobal, With(textureOrigin, 0f));
                for (int k = 0; k < Probe.Count; k++)
                {
                    // Blades of sixteen points: every other stands straight up, and the rest lean any way.
                    bool   first = k % Blade == 0;
                    float3 up    = first ? rng.NextFloat3Direction() : ((float4)probe.U[k - 1]).xyz;
                    float  size  = first ? rng.NextFloat(0.5f, 2f) : probe.U[k - 1].w;
                    probe.P[k] = first ? With(rng.NextFloat3(-400f, 400f), rng.NextFloat()) : probe.P[k - 1];
                    probe.U[k] = With(up, size);
                    float  along = k % Blade / (Blade - 1f);
                    float3 side  = math.normalize(math.cross(up, rng.NextFloat3Direction()));
                    float3 tip   = first ? up * 0.44f * size + (k / Blade % 2 == 0 ? 0f : side * 0.4f * size) : default;
                    probe.V[k] = With(first ? 0f : ((float4)probe.N[k - k % Blade]).xyz * along, along);
                    probe.N[k] = first ? With(tip, rng.NextFloat(0f, 150f)) : With(side, probe.N[k - k % Blade].w);
                }
                for (int k = 0; k < Probe.Count; k += Blade) probe.N[k] = With(rng.NextFloat3Direction(), probe.N[k].w);
                wind.Push(Time);
                probe.Draw();
                ref readonly var f = ref wind.Field;
                var phase = f.PhaseAt(Time);
                float worst = 0f, reach = 0f, moved = 0f, downwind = 0f, over = 0f;
                double off = 0.0;
                for (int b = 0; b < Probe.Count; b += Blade)
                {
                    float straight = 0f, bent = 0f;
                    for (int i = 0; i < Blade; i++)
                    {
                        int    k  = b + i;
                        float3 p  = ((float4)probe.P[k]).xyz, up = ((float4)probe.U[k]).xyz, v = ((float4)probe.V[k]).xyz;
                        float  g  = probe[k, 0].x, size = probe.U[k].w;
                        worst = math.max(worst, math.abs(g - f.Gust(p, textureOrigin, phase)));
                        off   = math.max(off, math.abs(g - f.Gust(origin + p, Time)));
                        Assert.Less(math.distance(f.Along(up), probe[k, 0].yzw), 1e-5f);

                        float3 to = probe[k, 2].xyz, lean = probe[k, 1].xyz;
                        over = math.max(over, math.degrees(math.length(lean)));
                        Assert.Less(math.abs(math.dot(lean, up)), 1e-4f, "a blade is pushed up or down");
                        Assert.AreEqual(1f, math.length(probe[k, 3].xyz), 1e-3f, "a facing is stretched");
                        float3 tree = probe[k, 4].xyz;
                        moved = math.max(moved, math.length(tree) / size); downwind += math.dot(tree, f.Direction);
                        if (i == 0)
                        {
                            Assert.AreEqual(float3.zero, to, "a root moves"); Assert.AreEqual(float3.zero, tree, "a tree's foot moves");
                            continue;
                        }
                        Assert.Greater(math.dot(to, up), 0f, "a blade goes into the ground");
                        reach = math.max(reach, math.length(to) / math.length(v));
                        straight += math.distance(v, ((float4)probe.V[k - 1]).xyz); bent += math.distance(to, probe[k - 1, 2].xyz);
                    }
                    if (b / Blade % 2 == 0) Assert.AreEqual(straight, bent, 0.01f * straight, "a blade is stretched");
                }
                TestContext.WriteLine($"gusts within {worst:E1} of the C# and {off:E1} of the truth; blades over by up to {over:F0} degrees, {reach:F2} of their reach; trees moved up to {moved:F3} m of {wind.MostLean:F3}");
                Assert.Less(worst, 2e-4f); Assert.Less(off, 1e-3);
                Assert.Less(reach, GrassMesh.BendRoom); Assert.Greater(over, 20f);
                Assert.Less(moved, wind.MostLean); Assert.Greater(moved, 0.25f * wind.MostLean); Assert.Greater(downwind, 0f);

                // Grass of the sizes the shader takes it for.
                var g0 = AssetDatabase.LoadAssetAtPath<GrassSettings>("Assets/Settings/Grass.asset");
                Assert.AreEqual(g0.Grass[0].bounds.max.y, probe[0, 2].w, 0.01f); Assert.AreEqual(g0.Undergrowth[0].bounds.max.y, probe[0, 3].w, 0.01f);

                // Trees further than the fade, and everything in still air, to the bit.
                for (int k = 0; k < Probe.Count; k++) probe.N[k].w = s.TreeFade.y + k;
                probe.Draw();
                for (int k = 0; k < Probe.Count; k++) Assert.AreEqual(float3.zero, probe[k, 4].xyz);
                var still = UnityEngine.Object.Instantiate(s);
                try
                {
                    still.Strength = 0f;
                    var none = new TerrainWind(still);
                    Assert.AreEqual(0f, none.MostLean);
                    for (int k = 0; k < Probe.Count; k++) probe.N[k].w = 10f;
                    foreach (var calm in new Action[] { () => none.Push(Time), TerrainWind.PushNone })
                    {
                        calm();
                        probe.Draw();
                        for (int k = 0; k < Probe.Count; k++)
                        {
                            Assert.AreEqual(0f, probe[k, 1].w); Assert.AreEqual(0f, probe[k, 4].w);
                            Assert.AreEqual(((float4)probe.V[k]).xyz, probe[k, 2].xyz); Assert.AreEqual(((float4)probe.N[k]).xyz, probe[k, 3].xyz); Assert.AreEqual(float3.zero, probe[k, 4].xyz);
                        }
                    }
                }
                finally { UnityEngine.Object.DestroyImmediate(still); }
            }
            finally { Shader.SetGlobalVector(WorldOriginSystem.TextureOriginGlobal, kept); }
        }

        // What moves by itself goes on through the clock's wrap: a second either side of it is no further apart than elsewhere.
        [Test]
        public void TheClockWrapsUnseen()
        {
            Assert.AreEqual(0f, WindField.ClockAt(WindField.Clock * 1000.0)); Assert.AreEqual(0.5f, WindField.ClockAt(WindField.Clock * 20.5), 1e-6f);
            var wind = new TerrainWind(Shipped);
            using var probe = new Probe();
            var rng = new Unity.Mathematics.Random(0xC10Cu);
            for (int k = 0; k < Probe.Count; k++)
            {
                float3 up = rng.NextFloat3Direction();
                probe.P[k] = With(rng.NextFloat3(-300f, 300f), rng.NextFloat()); probe.U[k] = With(up, 1f); probe.V[k] = With(up * 10f + rng.NextFloat3(-2f, 2f), 1f); probe.N[k] = With(up, 10f);
            }
            float Step(double from)
            {
                var was = new float3[2 * Probe.Count];
                wind.Push(from); probe.Draw();
                for (int k = 0; k < Probe.Count; k++) { was[2 * k] = probe[k, 1].xyz; was[2 * k + 1] = probe[k, 4].xyz; }
                wind.Push(from + 0.01); probe.Draw();
                float most = 0f;
                for (int k = 0; k < Probe.Count; k++) most = math.max(most, math.max(math.distance(was[2 * k], probe[k, 1].xyz), math.distance(was[2 * k + 1], probe[k, 4].xyz)));
                return most;
            }
            float across = Step(WindField.Clock * 50.0 - 0.005), elsewhere = Step(WindField.Clock * 50.0 + 11.3);
            TestContext.WriteLine($"a hundredth of a second moves things {across:F4} across the wrap and {elsewhere:F4} elsewhere");
            Assert.Greater(elsewhere, 0f); Assert.Less(across, 2f * elsewhere);
        }

        // -- In a terrain ----------------------------------------------------

        // A strength of 0 draws to the bit what was drawn with no wind at all; the wind moves grass and trees; one moment is
        // always the same picture, so WaveTimeOverride stops it; and a frame of it allocates nothing.
        [Test]
        public void StillAirIsTheOldPicture()
        {
            WindSettings wind = null;
            using var w = new ScatterJobTests.World(null, _ => { }, _ => { }, s => wind = s);
            w.Stand(w.Woodland(), 2.0, 0.1);
            w.Settle();
            Assert.Greater(w.Root.Scatter.Forest.Trees, 100); Assert.Greater(w.Root.Scatter.Grass.Drawn().Sum(), 100);
            Color32[] At(double time)
            {
                w.Root.WaveTimeOverride = time;
                w.Root.RunFrame();
                return ScatterJobTests.Picture(w, 100f);
            }
            int Changed(Color32[] a, Color32[] b) => Enumerable.Range(0, a.Length).Count(i => ScatterJobTests.Distance(a[i], b[i]) > 6);

            wind.Strength = 0f;
            var still = At(10.0);
            CollectionAssert.AreEqual(still, At(99.0), "still air moves");
            TerrainWind.PushNone();
            CollectionAssert.AreEqual(ScatterJobTests.Picture(w, 100f), still, "a strength of 0 is not the old picture");
            Assert.AreEqual(0f, w.Root.Scatter.Forest.Sway);

            wind.Strength = 1f;
            var blown = At(10.0);
            Assert.Greater(w.Root.Scatter.Forest.Sway, 0.2f);
            CollectionAssert.AreEqual(blown, At(10.0), "one moment is two pictures");
            var later = At(12.0);
            float grass = wind.GrassBend, under = wind.UndergrowthBend, sheen = wind.Sheen;
            wind.GrassBend = wind.UndergrowthBend = wind.Sheen = 0f;
            var trees = At(10.0);
            wind.GrassBend = grass; wind.UndergrowthBend = under; wind.Sheen = sheen; wind.TreeLean = wind.BranchStir = 0f;
            var blades = At(10.0);
            TestContext.WriteLine($"of {still.Length} pixels the wind changes {Changed(still, blown)}, two seconds {Changed(blown, later)}, the trees alone {Changed(still, trees)}, the grass alone {Changed(still, blades)}");
            Assert.Greater(Changed(blown, later), still.Length / 100); Assert.Greater(Changed(still, trees), still.Length / 500); Assert.Greater(Changed(still, blades), still.Length / 100);

            w.Root.WaveTimeOverride = null;
            Action frame = () => { w.Root.RunFrame(); w.Root.DrawContent(); };
            for (int i = 0; i < 30; i++) frame();
            Assert.AreEqual(0, GcAllocations.Count(frame), "a warm frame with wind allocates");
        }

        // Every stress scene has the one wind, and it blows the way of the waves; the reference scene has none.
        [Test]
        public void TheStressScenesShareTheirWind()
        {
            var s = Shipped;
            Assert.IsNotNull(s);
            foreach (string scene in new[] { "Earth", "SmallPlanet", "Ringworld", "NarrowRing", "Terrarium", "Sandbox" })
                Assert.AreSame(s, AssetDatabase.LoadAssetAtPath<MacroLayerSettings>($"Assets/Settings/{scene}Macro.asset").Wind, scene);
            var waves = AssetDatabase.LoadAssetAtPath<OceanWaveSettings>("Assets/Settings/OceanWaves.asset").WindDirection;
            Assert.Less(Vector3.Distance(waves.normalized, s.Direction.normalized), 1e-4f, "the grass leans one way and the sea runs another");
            Assert.IsNull(AssetDatabase.LoadAssetAtPath<TerrainSettings>("Assets/Settings/TerrainSettings.asset").Macro);
            var wind = new TerrainWind(s);
            Assert.Greater(s.Strength, 0f); Assert.Less(wind.MostLean, 1f);
        }
    }
}
