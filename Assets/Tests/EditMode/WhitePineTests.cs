using System.Linq;
using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using Sonoma.Core.CoordinateSpace;
using Sonoma.Core.Content;
using Sonoma.Core.Quadtree;
using Sonoma.Systems.Configuration;

namespace Sonoma.Tests
{
    // The boreal forest's tile, white pine, beside the first one (Docs/M7_Content_Plan.md, M7e). Editor-only.
    public class WhitePineTests
    {
        static ForestSettings Boreal => AssetDatabase.LoadAssetAtPath<ForestSettings>("Assets/Settings/ForestBoreal.asset");
        static ForestSettings Pine   => AssetDatabase.LoadAssetAtPath<ForestSettings>("Assets/Settings/Forest.asset");

        // It can be drawn, its table is its own, and the first tile is another.
        [Test]
        public void TheBorealForestIsReady()
        {
            var s = Boreal;
            Assert.DoesNotThrow(() => ForestMesh.Check(s));
            ForestMesh.Corners(s.Levels, out var corners, out var first);
            Assert.AreEqual(ForestCanopy.Hash(corners, first, s.SizeMin, s.SizeMax), s.Canopy.Baked,
                            "the tile, the sizes or the placing changed: run Tools > Sonoma > Bake Forest Canopy");
            Assert.AreNotSame(Pine.Canopy, s.Canopy);
            Assert.IsEmpty(s.Levels.Intersect(Pine.Levels));
        }

        // Detail where it is seen: far more than the first tile's close up, a level between that and what the first
        // tile has next, and from there on about as many vertices as it has a level earlier.
        [Test]
        public void OnlyTheFinestLevelsAreDearer()
        {
            int[] now = System.Array.ConvertAll(Boreal.Levels, m => m.vertexCount), was = System.Array.ConvertAll(Pine.Levels, m => m.vertexCount);
            TestContext.WriteLine($"{string.Join(", ", now)} vertices, against {string.Join(", ", was)}");
            Assert.AreEqual(5, now.Length);
            Assert.Greater(now[0], 8 * was[0]); Assert.Less(now[0], 250000);
            Assert.Less(now[1], 0.6f * now[0]);
            for (int l = 2; l < 5; l++) Assert.LessOrEqual(now[l], 1.6f * was[l - 1], $"level {l}");
            Assert.Less(Boreal.LodDistances[0], Pine.LodDistances[0], "so much detail so far off costs too much");
        }

        // The sun so high over the ground and so far round from straight ahead.
        internal static void Aim(ScatterJobTests.World w, float high, float round)
        {
            var eye   = w.Camera.transform;
            var up    = (Vector3)(float3)math.normalize((double3)(float3)eye.position + WorldOriginSystem.WorldOrigin);
            var level = Vector3.ProjectOnPlane(eye.forward, up).normalized;
            var to    = Quaternion.AngleAxis(round, up) * level * Mathf.Cos(high * Mathf.Deg2Rad) + up * Mathf.Sin(high * Mathf.Deg2Rad);
            RenderSettings.sun.transform.rotation = Quaternion.LookRotation(-to);
        }

        static float Light(Color32[] picture)
        {
            double sum = 0.0;
            foreach (var c in picture)
                sum += 0.2126 * Mathf.GammaToLinearSpace(c.r / 255f) + 0.7152 * Mathf.GammaToLinearSpace(c.g / 255f) + 0.0722 * Mathf.GammaToLinearSpace(c.b / 255f);
            return (float)(sum / picture.Length);
        }

        // Its plates shade the plates below, which the shade rule cannot know from the forest round it. So the light
        // the rule leaves is held to the shadow map's, or the forest is ringed where the shadows end. Without
        // OwnShade it leaves far too much.
        [Test]
        public void TheTreesShadeThemselves()
        {
            var from = Boreal;
            using var w = new ScatterJobTests.World(null, f =>
            {
                f.Levels = from.Levels; f.Canopy = from.Canopy; f.LodDistances = from.LodDistances; f.OwnShade = from.OwnShade; f.ShadowLevel = from.ShadowLevel;
                f.ShadowBlend = 0f;      // or the map would not be all of what the rule is held to
            });
            double wood = w.Woodland();
            w.Camera.fieldOfView = 26f;
            RenderSettings.sun.shadows = LightShadows.Soft;
            // By name: the tests do not reference the pipeline. Set in memory alone, and put back.
            var   pipeline = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline;
            var   property = pipeline.GetType().GetProperty("shadowDistance");
            float kept     = (float)property.GetValue(pipeline);
            int   shadeId  = Shader.PropertyToID("_SonomaForestShade");
            float signed = 0f, spread = 0f, worst = 0f, without = 0f; int n = 0;
            try
            {
                foreach (double down in new[] { 20.0, 40.0, 70.0 })
                {
                    ForestLightTests.Look(w, wood, 60.0, down, false);
                    w.Settle(draw: false);
                    w.Root.Scatter.Forest.CullsShadows = false;     // the sun turns below, after they are drawn
                    ScatterJobTests.Picture(w, 200f);     // draws the trees, all casting
                    foreach (float high in new[] { 20f, 40f, 65f })
                    foreach (float round in new[] { 0f, 60f, 120f, 180f })
                    {
                        Aim(w, high, round); w.Root.RunFrame();
                        property.SetValue(pipeline, 110f);
                        float map  = Light(ScatterJobTests.Picture(w, null));
                        property.SetValue(pipeline, 1f);
                        float rule = Light(ScatterJobTests.Picture(w, null)) / map - 1f;
                        Shader.SetGlobalVector(shadeId, Vector4.zero);
                        float bare = Light(ScatterJobTests.Picture(w, null)) / map - 1f;
                        TestContext.WriteLine($"{down} down, sun {high} high and {round} round: {100f * rule:F1}% more light by the rule, {100f * bare:F1}% without OwnShade");
                        signed += rule; spread += math.abs(rule); worst = math.max(worst, math.abs(rule)); without += bare; n++;
                    }
                }
            }
            finally { property.SetValue(pipeline, kept); Shader.SetGlobalVector(shadeId, Vector4.zero); }
            TestContext.WriteLine($"mean {100f * signed / n:F1}%, {100f * spread / n:F1}% either way, worst {100f * worst:F1}%; without OwnShade {100f * without / n:F1}%");
            Assert.Less(math.abs(signed / n), 0.05f); Assert.Less(spread / n, 0.08f); Assert.Greater(without / n, 0.2f);
        }

        // The nearest trees cast the shadow of the third level, a sixteenth of their own triangles, and it leaves
        // them about as light as their own does: up to 6.8% lighter, from above under a high sun, which the user accepted.
        [Test]
        public void TheSimplerShadowsLeaveTheSameLight()
        {
            var from = Boreal;
            Assert.AreEqual(2, from.ShadowLevel);
            using var w = new ScatterJobTests.World(null, f =>
            {
                f.Levels = from.Levels; f.Canopy = from.Canopy; f.LodDistances = from.LodDistances; f.OwnShade = from.OwnShade; f.ShadowBlend = from.ShadowBlend;
            });
            double wood = w.Woodland();
            RenderSettings.sun.shadows = LightShadows.Soft;
            foreach (var (up, down) in new[] { (2.0, -0.12), (20.0, 0.9) })
            foreach (float high in new[] { 25f, 60f })
            {
                w.Stand(wood, up, down);
                w.Settle(draw: false);
                Aim(w, high, 100f); w.Root.RunFrame();
                var forest = w.Root.Settings.Macro.Forest;
                forest.ShadowLevel = 0; float own = Light(ScatterJobTests.Picture(w, 100f));
                forest.ShadowLevel = from.ShadowLevel; float simpler = Light(ScatterJobTests.Picture(w, 100f));
                TestContext.WriteLine($"{up} m up, sun {high} high: {own:F4} by their own shadows, {simpler:F4} by the simpler, {100f * (simpler / own - 1f):F1}%");
                Assert.Less(math.abs(simpler / own - 1f), 0.08f);
            }
        }

        // Leaving out the trees whose shadows cannot show leaves the picture as it was, to the bit. And the picture
        // would tell: trees chosen for another sun do not make it.
        [Test]
        public void TheShadowsLeftOutDoNotShow()
        {
            var from = Boreal;
            using var w = new ScatterJobTests.World(null, f =>
            {
                f.Levels = from.Levels; f.Canopy = from.Canopy; f.LodDistances = from.LodDistances; f.OwnShade = from.OwnShade; f.ShadowBlend = from.ShadowBlend; f.ShadowLevel = from.ShadowLevel;
            });
            double wood = w.Woodland();
            RenderSettings.sun.shadows = LightShadows.Soft;
            var forest = w.Root.Scatter.Forest;
            var stats  = new TerrainStats();
            int told = 0; long all = 0, left = 0;
            int Drawn() { w.Root.GetStats(ref stats); return stats.ForestDrawn; }
            foreach (var (up, down) in new[] { (2.0, 0.1), (20.0, 0.5), (60.0, 0.3) })
            {
                w.Stand(wood, up, down);
                w.Settle(draw: false);
                foreach (var (high, round) in new[] { (12f, 0f), (12f, 180f), (30f, 90f), (45f, 250f), (75f, 180f) })
                {
                    Aim(w, high, round); w.Root.RunFrame();
                    forest.CullsShadows = false; var whole = ScatterJobTests.Picture(w, 100f); int a = Drawn();
                    forest.CullsShadows = true;  var some  = ScatterJobTests.Picture(w, 100f); int b = Drawn();
                    int off = whole.Zip(some, ScatterJobTests.Distance).Count(d => d > 0);
                    all += a; left += b;
                    // The trees now chosen, under the sun from the other side.
                    Aim(w, high, round + 180f); w.Root.RunFrame();
                    var stale = ScatterJobTests.Picture(w, null);
                    forest.CullsShadows = false; var right = ScatterJobTests.Picture(w, 100f); forest.CullsShadows = true;
                    int wrong = right.Zip(stale, ScatterJobTests.Distance).Count(d => d > 0);
                    if (wrong > 100) told++;
                    TestContext.WriteLine($"{up} m up, sun {high} high and {round} round: {a} tiles drawn, {b} without the shadows that cannot show, {off} pixels off; {wrong} by trees chosen for another sun");
                    Assert.AreEqual(0, off);
                }
            }
            // It tells where the sun is low and behind the camera, which is where trees out of view matter.
            Assert.Less(left, all); Assert.GreaterOrEqual(told, 3, "the picture does not tell whether a shadow is missing");
        }

        // Widened as the table says, each level hides about as much ground as the finest.
        [Test]
        public void TheLevelsHideTheSame()
        {
            var s = Boreal;
            ForestMesh.Corners(s.Levels, out var corners, out var first);
            Assert.Less(s.Canopy.Widen.Max(), 0.55f, "at the bake's own limit of 0.6 a level no longer hides what it should");
            float worst = 0f;
            foreach (int j in new[] { 2, 8, ForestCanopy.Elevations - 1 })
            {
                float  finest = ForestCanopy.Hidden(corners[0], first[0], s.SizeMin, s.SizeMax, 0f, ForestCanopy.WidenAt, j);
                string line   = $"sine {ForestCanopy.SineAt(j):F2}: {finest:F3}";
                for (int l = 1; l < corners.Length; l++)
                {
                    float wide = ForestCanopy.Hidden(corners[l], first[l], s.SizeMin, s.SizeMax, s.Canopy.Widen[l], ForestCanopy.WidenAt, j);
                    line += $", {wide:F3}"; worst = math.max(worst, math.abs(wide - finest));
                }
                TestContext.WriteLine(line);
            }
            TestContext.WriteLine($"widened by {string.Join(", ", s.Canopy.Widen)}: at most {worst:F3} from the finest");
            Assert.Less(worst, 0.06f);
        }
    }
}
