using System.Globalization;
using NUnit.Framework;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using Sonoma.Core.CoordinateSpace;
using Sonoma.Core.Generation;
using Sonoma.Systems.Configuration;

namespace Sonoma.Tests
{
    // The fly camera's flight, landing and take-off (Docs/M7_Content_Plan.md, M7g, step 5), driven a frame at a time through
    // TopologyFlyCamera.Drive, over a small world. What it does on foot is SolidTests'.
    //
    // Editor-only: it builds a TerrainRoot and casts against its colliders.
    public class FlyCameraTests
    {
        const float Dt = 0.02f;

        static TopologyFlyCamera Flying(ScatterJobTests.World w, double up)
        {
            var fly = w.Camera.gameObject.AddComponent<TopologyFlyCamera>();
            fly.Terrain = w.Root;
            w.Stand(0.0, up);
            w.Settle(false);
            Physics.SyncTransforms();
            return fly;
        }

        // The eyes' height over the ground, by the height function.
        static float Height(ScatterJobTests.World w)
        {
            double3 abs = WorldOriginSystem.WorldOrigin + (double3)(float3)w.Camera.transform.position;
            double  r   = math.length(abs);
            return (float)(r - w.Root.Radius - w.Root.HeightAt(abs * (w.Root.Radius / r)));
        }

        static TopologyFlyCamera.Controls Ask(float rise = 0f, bool jump = false, bool held = false, float ahead = 0f, bool sprint = false) =>
            new TopologyFlyCamera.Controls { Move = new Vector3(0f, rise, ahead), Jump = jump, JumpHeld = jump || held, Sprint = sprint };

        static void Drive(TopologyFlyCamera fly, float seconds, TopologyFlyCamera.Controls c)
        {
            for (float t = 0f; t < seconds; t += Dt) fly.Drive(c, Dt);
        }

        [Test]
        public void FlyingDownLandsAndHoldingJumpTakesOff()
        {
            using var w = new ScatterJobTests.World();
            var fly = Flying(w, 12.0);
            float least = float.MaxValue;
            for (int i = 0; i < 1000 && !fly.OnFoot; i++) { fly.Drive(Ask(rise: -1f), Dt); least = math.min(least, Height(w)); }
            Assert.IsTrue(fly.OnFoot, "it never landed");
            Assert.Greater(least, fly.EyeHeight - 0.3f, "it went through the ground first");
            Drive(fly, 1f, Ask());
            Assert.IsTrue(fly.OnFoot);
            Assert.AreEqual(fly.EyeHeight, Height(w), 0.3f);

            // A tap is a jump, and nothing more.
            fly.Drive(Ask(jump: true), Dt);
            Drive(fly, 0.2f, Ask(held: true));
            Assert.Greater(Height(w), fly.EyeHeight + 0.3f, "it did not jump");
            Drive(fly, 2f, Ask());
            Assert.IsTrue(fly.OnFoot, "a tap took off");

            // Held, it goes on into flight, and up for as long as it is held.
            fly.Drive(Ask(jump: true), Dt);
            Drive(fly, fly.HoldToFly + 0.1f, Ask(held: true));
            Assert.IsFalse(fly.OnFoot, "holding jump did not take off");
            Drive(fly, 1f, Ask(held: true));
            float high = Height(w);
            Assert.Greater(high, fly.EyeHeight + 3f);
            Drive(fly, 1f, Ask());
            Assert.IsFalse(fly.OnFoot, "it landed again by itself");
            Assert.AreEqual(high, Height(w), 0.2f, "it went on rising");

            // The same press does not take it off again: held all the way down, it stays down.
            for (int i = 0; i < 1000 && !fly.OnFoot; i++) fly.Drive(Ask(rise: -1f, held: true), Dt);
            Drive(fly, 1f, Ask(held: true));
            Assert.IsTrue(fly.OnFoot, "a press from the air counted as held");

            // F6 rises clear of the ground before it can land.
            fly.SetOnFoot(false);
            Drive(fly, 1f, Ask());
            Assert.IsFalse(fly.OnFoot);
            Assert.Greater(Height(w), fly.EyeHeight + 1f);
            Assert.Less(Height(w), fly.EyeHeight + 2.5f);

            // A frame too fast for it leaves it under the ground, and it stands up on top.
            w.Camera.transform.position -= (Vector3)(float3)w.Out * 40f;
            fly.Drive(Ask(), Dt);
            Assert.IsTrue(fly.OnFoot);
            Assert.AreEqual(fly.EyeHeight, Height(w), 0.6f);

            // Unless it is told to fly through.
            fly.SetOnFoot(false); fly.LandOnContact = false;
            Drive(fly, 1f, Ask());
            w.Camera.transform.position -= (Vector3)(float3)w.Out * 40f;
            fly.Drive(Ask(), Dt);
            Assert.IsFalse(fly.OnFoot);
            Assert.Less(Height(w), 0f);
        }

        // Over dry ground there is no sea to keep above, however low it lies, and over water it keeps above the waves that
        // depth can raise. It was held 16 m above the sea level everywhere.
        [Test]
        public void ItLandsOnTheShoreAndNotInTheSea([Values(-2f, 0.5f, 40f)] float depth)
        {
            using var w = new ScatterJobTests.World();
            w.Stand(0.0);
            double3 abs = WorldOriginSystem.WorldOrigin + (double3)(float3)w.Camera.transform.position;
            var settings = w.Root.Settings;      // the world's own copy
            settings.Ocean = true;
            settings.SeaLevel = w.Root.HeightAt(abs * (w.Root.Radius / math.length(abs))) + depth;
            settings.Waves = AssetDatabase.LoadAssetAtPath<OceanWaveSettings>("Assets/Settings/OceanWaves.asset");
            settings.OceanTerrainOverlap = 14.8f;
            w.Root.OceanMaterial = AssetDatabase.LoadAssetAtPath<Material>("Assets/Materials/Ocean.mat");
            w.Root.Rebuild(true);
            var fly = Flying(w, depth + 40.0);
            for (int i = 0; i < 1500 && !fly.OnFoot; i++) fly.Drive(Ask(rise: -1f), Dt);
            Assert.AreEqual(depth <= TopologyFlyCamera.WadeDepth, fly.OnFoot, $"on foot with the sea {depth} m over the ground");
            if (fly.OnFoot) return;
            double wave = w.Root.WaveAmplitudeAt(depth);
            Assert.Less(wave, 0.9 * w.Root.WaveAmplitude, "the shallows damp nothing, and this tests nothing");
            Assert.AreEqual(depth + wave + TopologyFlyCamera.SeaClearance, Height(w), 0.05);
        }

        [Test]
        public void TheSpeedLimitHoldsNearTheGround()
        {
            const float low = 200f, top = TopologyFlyCamera.LowAltitude;
            Assert.AreEqual(float.PositiveInfinity, TopologyFlyCamera.SpeedLimit(0f, 2f, 0.1f), "0 is no limit");
            Assert.AreEqual(low, TopologyFlyCamera.SpeedLimit(low, 2f, 1f));
            Assert.AreEqual(low, TopologyFlyCamera.SpeedLimit(low, top, 1f), 0.01f);
            Assert.AreEqual(0.5f * low, TopologyFlyCamera.SpeedLimit(low, top, 0.5f), 0.01f, "it falls as the terrain is late");
            Assert.AreEqual(4f * low, TopologyFlyCamera.SpeedLimit(low, 2f * top, 0.1f), 0.1f, "and not where that no longer shows");
            for (float h = 1f; h < 1e6f; h *= 1.1f)
                Assert.GreaterOrEqual(TopologyFlyCamera.SpeedLimit(low, h * 1.1f, 0.3f), TopologyFlyCamera.SpeedLimit(low, h, 0.3f), $"at {h} m");

            // Neither sprint nor a diagonal passes it.
            using var w = new ScatterJobTests.World();
            var fly = Flying(w, 100.0);
            fly.LowSpeedLimit = 20f;
            Vector3 from = w.Camera.transform.position;
            fly.Drive(Ask(rise: 1f, ahead: 1f, sprint: true), Dt);
            Assert.AreEqual(20f * Dt, Vector3.Distance(from, w.Camera.transform.position), 1e-3f);
            fly.LowSpeedLimit = 0f;
            from = w.Camera.transform.position;
            fly.Drive(Ask(ahead: 1f, sprint: true), Dt);
            Assert.Greater(Vector3.Distance(from, w.Camera.transform.position), 60f * Dt);

            // Terrain that has yet to come in slows it at once, and it picks up again.
            fly.LowSpeedLimit = 20f;
            w.Stand(1500.0, 20.0);
            w.Root.RunFrame();
            Assert.Less(w.Root.Reach, TopologyFlyCamera.ReachLost);
            Drive(fly, 1f, Ask());
            from = w.Camera.transform.position;
            fly.Drive(Ask(ahead: 1f, sprint: true), Dt);
            Assert.Less(Vector3.Distance(from, w.Camera.transform.position), 4f * Dt);
            w.Settle(false);
            Assert.AreEqual(1.0, w.Root.Reach);
            Drive(fly, 8f, Ask());
            from = w.Camera.transform.position;
            fly.Drive(Ask(ahead: 1f, sprint: true), Dt);
            Assert.Greater(Vector3.Distance(from, w.Camera.transform.position), 19f * Dt);
        }

        [Test]
        public void TheStressScenesLimitTheirSpeed()
        {
            foreach (var (scene, limit) in new[] { ("EarthStress", 200f), ("SmallPlanetStress", 200f), ("RingworldStress", 200f),
                                                   ("NarrowRingStress", 150f), ("TerrariumStress", 200f), ("ContinentSandbox", 200f) })
            {
                string fly = SceneConfig.Script(scene, "Assets/Scripts/Tools/TopologyFlyCamera.cs");
                Assert.AreEqual(limit, float.Parse(SceneConfig.Field(fly, "LowSpeedLimit", @"(\S+)"), CultureInfo.InvariantCulture), scene);
            }
        }

        [Test]
        public void TheShallowsLowerTheHighestCrest()
        {
            var waves = OceanWaves.Build(AssetDatabase.LoadAssetAtPath<OceanWaveSettings>("Assets/Settings/OceanWaves.asset").ToConfig());
            Assert.AreEqual(0.0, OceanWaves.MaxAmplitude(waves, 0.0));
            Assert.AreEqual(0.0, OceanWaves.MaxAmplitude(waves, -5.0), "on dry land");
            Assert.AreEqual(OceanWaves.MaxAmplitude(waves), OceanWaves.MaxAmplitude(waves, 1e4), 1e-12);
            double last = 0.0;
            for (double d = 0.5; d < 400.0; d *= 1.3)
            {
                double a = OceanWaves.MaxAmplitude(waves, d);
                Assert.GreaterOrEqual(a, last); last = a;
            }
            Assert.Less(OceanWaves.MaxAmplitude(waves, TopologyFlyCamera.WadeDepth), 1.0, "one wading in would be under the crests");
        }
    }
}
