using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using Sonoma.Core.Content;
using Sonoma.Systems.Configuration;

namespace Sonoma.Tests
{
    // The white pines' needles close up (Docs/M7_Content_Plan.md, M7g). Editor-only.
    public class NeedleTests
    {
        static ForestSettings Boreal => AssetDatabase.LoadAssetAtPath<ForestSettings>("Assets/Settings/ForestBoreal.asset");

        // Every vertex of foliage is in one cushion of its own tree, and the cushion lies among its vertices. The second
        // level's are the first's made simpler, so that the needles fit both.
        [Test]
        public void TheCushionsAreFound()
        {
            var levels = Boreal.Levels;
            var near = new ForestTuft[ForestMesh.CushionLevels][];
            for (int l = 0; l < ForestMesh.CushionLevels; l++)
            {
                var tufts = near[l] = ForestNeedles.Measure(levels[l], out var first, out var tuftOf);
                Vector3[] v = levels[l].vertices; Vector2[] at = levels[l].uv, id = levels[l].uv2; int[] t = levels[l].triangles;
                Assert.AreEqual(v.Length, tuftOf.Length);
                Assert.Less(tufts.Length, 1 << 16, "a cushion's number has 16 bits");
                var low = new float3[tufts.Length]; var high = new float3[tufts.Length];
                for (int k = 0; k < tufts.Length; k++) { low[k] = float.MaxValue; high[k] = float.MinValue; }
                for (int i = 0; i < v.Length; i++)
                {
                    Assert.AreEqual(id[i].y > 0f, tuftOf[i] >= 0);
                    if (tuftOf[i] < 0) continue;
                    Assert.AreEqual((int)math.round(id[i].x), tufts[tuftOf[i]].Tree);
                    var about = new float3(v[i].x - at[i].x, v[i].y, v[i].z - at[i].y);
                    low[tuftOf[i]] = math.min(low[tuftOf[i]], about); high[tuftOf[i]] = math.max(high[tuftOf[i]], about);
                }
                for (int i = 0; i < t.Length; i += 3) Assert.IsTrue(tuftOf[t[i]] == tuftOf[t[i + 1]] && tuftOf[t[i]] == tuftOf[t[i + 2]], "a triangle in two cushions");
                for (int k = 0; k < ForestTile.Trees; k++)
                {
                    Assert.Greater(first[k + 1] - first[k], 5, $"tree {k} has hardly a cushion");
                    for (int f = first[k]; f < first[k + 1]; f++) Assert.AreEqual(k, tufts[f].Tree);
                }
                for (int k = 0; k < tufts.Length; k++)
                {
                    Assert.IsTrue(math.all(tufts[k].At >= low[k] - 1e-3f) && math.all(tufts[k].At <= high[k] + 1e-3f), $"cushion {k} is not where its vertices are");
                    Assert.That(tufts[k].Radius, Is.InRange(0.02f, 0.75f * math.length(high[k] - low[k])));
                    Assert.That(tufts[k].Thick, Is.InRange(0f, 1.1f * math.length(high[k] - low[k])));
                }
                TestContext.WriteLine($"level {l}: {tufts.Length} cushions, {tufts.Min(f => f.Radius):F2} to {tufts.Max(f => f.Radius):F2} m");
            }
            Assert.That(near[1].Length, Is.InRange(0.5f * near[0].Length, near[0].Length));
        }

        // Nothing shows where a nearer group of distances gives way to the next: the cards the next has not got are gone.
        [Test]
        public void TheCardsGoOneByOne()
        {
            float[] ends = { ForestNeedles.End0, ForestNeedles.End1 };
            for (int g = 0; g < ends.Length; g++)
            {
                for (int c = ForestNeedles.Cards[g + 1]; c < ForestNeedles.Cards[g]; c++) Assert.AreEqual(0f, ForestNeedles.Keep(c, ends[g]), $"card {c} at the end of group {g}");
                for (int c = 0; c < ForestNeedles.Cards[g + 1]; c++) Assert.AreEqual(1f, ForestNeedles.Keep(c, ends[g] - 1e-3f), 0.02f, $"card {c} is going before its own group");
            }
            for (int c = 0; c < ForestNeedles.Cards[0]; c++)
            {
                Assert.AreEqual(1f, ForestNeedles.Keep(c, 0f));
                for (float a = 0f; a < 1f; a += 0.005f)
                    Assert.LessOrEqual(math.abs(ForestNeedles.Keep(c, a + 0.005f) - ForestNeedles.Keep(c, a)), 0.15f, $"card {c} at {a}");
            }
            var wide = ForestNeedles.Wide();
            Assert.AreEqual(1f, wide[0]);
            for (int s = 1; s < wide.Length; s++) Assert.That(wide[s], Is.InRange(wide[s - 1], ForestNeedles.MostWide));
            StringAssert.Contains($"#define SONOMA_NEEDLE_STEPS {ForestNeedles.WideSteps} ", ShaderSource.Load("SonomaNeedles.shader"));
        }

        // Each group is a prefix of the one before it in cards, and no card leaves the ball the culling allows it.
        [Test]
        public void TheBunchIsWhatTheCullingTakesItFor()
        {
            var tufts = ForestNeedles.Measure(Boreal.Levels[0], out _, out _);
            float tall = tufts.Max(f => math.max(f.Thick / f.Radius, 0.5f));
            var mesh = ForestNeedles.Bunch(out var args);
            try
            {
                Vector3[] p = mesh.vertices; int[] order = mesh.triangles;
                var roots = new List<Vector3>(); mesh.GetUVs(1, roots);
                float most = 0f;
                for (int i = 0; i < p.Length; i++) most = math.max(most, math.length((float3)roots[i] * new float3(1f, tall, 1f) + (float3)p[i] * ForestNeedles.MostWide));
                TestContext.WriteLine($"{most:F2} radii at most of {ForestNeedles.Spread:F2}, cushions up to {tall:F2} thick, {string.Join(", ", args.Select(a => a.indexCountPerInstance / 3))} triangles");
                Assert.LessOrEqual(most, ForestNeedles.Spread);
                Assert.AreEqual(ForestNeedles.Groups, args.Length);
                for (int g = 0; g < args.Length; g++)
                {
                    Assert.AreEqual(6 * ForestNeedles.Cards[g] * ForestNeedles.Segments[g], args[g].indexCountPerInstance);
                    for (int c = 0; c < ForestNeedles.Cards[g]; c++)
                        Assert.AreEqual(roots[order[c * 6 * ForestNeedles.Segments[0]]], roots[order[args[g].startIndex + c * 6 * ForestNeedles.Segments[g]]]);
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(mesh); }
        }

        // The job against the plain rule: every cushion near enough and in view once, none far out of either, and never
        // with fewer cards than where it is asks for. With too little room, the nearest trees have it.
        [Test]
        public void TheNearestInViewArePicked()
        {
            const int Tiles = 6, Slots = 2; const float Reach = 45f, Sway = 0.5f;
            var tufts = ForestNeedles.Measure(Boreal.Levels[0], out var first, out _);
            var r = new Unity.Mathematics.Random(5);
            var camera = new float3(1000f, 50f, -700f);
            var positions = new NativeArray<float4>(Slots, Allocator.TempJob); var ranges = new NativeArray<ScatterRange>(Slots, Allocator.TempJob);
            var regions = new NativeArray<uint>(new[] { 0xFFFFu, 0x0F0Fu }, Allocator.TempJob); var drawn = new NativeArray<int>(new[] { 1, 0 }, Allocator.TempJob);
            var tiles = new NativeArray<ForestTile>(Tiles, Allocator.TempJob); var cull = new NativeArray<ForestCullTile>(Tiles, Allocator.TempJob);
            var trees = new NativeArray<ForestTree>(Tiles * ForestTile.Trees, Allocator.TempJob); var planes = new NativeArray<float4>(6, Allocator.TempJob);
            var tuftArray = new NativeArray<ForestTuft>(tufts, Allocator.TempJob); var firstArray = new NativeArray<int>(first, Allocator.TempJob);
            var balls = new NativeArray<float4>(ForestNeedles.Balls(tufts, first), Allocator.TempJob);
            var nearest = new NativeArray<ForestNeedleJob.Near>(TerrainNeedles.MostTrees, Allocator.TempJob);
            try
            {
                for (int s = 0; s < Slots; s++)
                {
                    positions[s] = new float4(camera + new float3(s * 30f - 15f, -8f, 10f), 0f);
                    ranges[s] = new ScatterRange { Start = s * 3, Count = 3, Radius = 200f };
                }
                for (int i = 0; i < Tiles; i++)
                {
                    float3 up = math.normalize(new float3(r.NextFloat(-0.3f, 0.3f), 1f, r.NextFloat(-0.3f, 0.3f))), east = math.normalize(math.cross(up, new float3(0f, 0f, 1f)));
                    tiles[i] = new ForestTile { Origin = new float3(r.NextFloat(-30f, 30f), 0f, r.NextFloat(-30f, 30f)), Up = up, East = east, Slot = (uint)(i / 3) };
                    cull[i]  = new ForestCullTile { Centre = tiles[i].Origin, Radius = 80f, Regions = 0xFFFFu };
                    for (int k = 0; k < ForestTile.Trees; k++)
                        trees[i * ForestTile.Trees + k] = k % 9 == 4 ? default : ForestTree.Pack(new float3(r.NextFloat(-20f, 20f), r.NextFloat(-20f, 20f), r.NextFloat(-1f, 1f)), 0f,
                                                                                                 r.NextFloat(), r.NextFloat(0.6f, 1.4f), 0f, r.NextInt(16), 1f, 0f);
                }
                var view = Matrix4x4.Perspective(60f, 1.6f, 0.2f, 1000f) * Matrix4x4.Scale(new Vector3(1f, 1f, -1f)) * Matrix4x4.TRS(camera, Quaternion.Euler(8f, 25f, 0f), Vector3.one).inverse;
                var six  = GeometryUtility.CalculateFrustumPlanes(view);
                for (int p = 0; p < 6; p++) planes[p] = new float4(six[p].normal, six[p].distance);

                foreach (int room in new[] { TerrainNeedles.Most, 500 })
                {
                    var args = new NativeArray<GraphicsBuffer.IndirectDrawIndexedArgs>(ForestNeedles.Groups, Allocator.TempJob); var total = new NativeArray<int>(1, Allocator.TempJob);
                    var picked = new NativeArray<uint>(room, Allocator.TempJob); var visible = new NativeArray<uint>(room, Allocator.TempJob); var group = new NativeArray<byte>(room, Allocator.TempJob);
                    new ForestNeedleJob
                    {
                        Camera = camera, Reach = Reach, Sway = Sway, Drawn = Slots, Planes = planes, DrawnSlots = drawn, Positions = positions, Ranges = ranges, Regions = regions, CullTiles = cull,
                        Tiles = tiles, Trees = trees, Tufts = tuftArray, First = firstArray, Balls = balls, Nearest = nearest, Picked = picked, PickedGroup = group, Visible = visible, Args = args, Total = total,
                    }.Run();
                    var groupOf = new Dictionary<uint, int>();
                    for (int g = 0; g < ForestNeedles.Groups; g++)
                        for (uint k = 0; k < args[g].instanceCount; k++) groupOf.Add(visible[(int)(args[g].startInstance + k)], g);     // throws for one twice
                    int count = total[0];
                    args.Dispose(); total.Dispose(); picked.Dispose(); visible.Dispose(); group.Dispose();
                    Assert.AreEqual(count, groupOf.Count);

                    int must = 0; float furthestIn = 0f, nearestOut = float.MaxValue;
                    for (int i = 0; i < Tiles; i++)
                        for (int t = 0; t < tufts.Length; t++)
                        {
                            var tree = trees[i * ForestTile.Trees + tufts[t].Tree]; var tile = tiles[i];
                            bool there = groupOf.TryGetValue((uint)i | (uint)t << 16, out int g);
                            if (!tree.Stands || (regions[i / 3] >> tree.Region & 1u) == 0u) { Assert.IsFalse(there, "of a tree that is not drawn"); continue; }
                            math.sincos(tree.Turn * 2f * math.PI, out float s, out float c);
                            float3 a  = tufts[t].At * tree.Size, foot = positions[i / 3].xyz + tile.Local(tree.At);
                            float3 at = foot + (tile.East * c + tile.North * s) * a.x + tile.Up * a.y + (tile.North * c - tile.East * s) * a.z;
                            float away = math.distance(at, camera), inside = float.MaxValue;
                            for (int p = 0; p < 4; p++) inside = math.min(inside, math.dot(planes[p].xyz, at) + planes[p].w);
                            if (room == 500)
                            {
                                if (there) furthestIn = math.max(furthestIn, away); else if (away < Reach && inside > 0f) nearestOut = math.min(nearestOut, away);
                                continue;
                            }
                            if (away < Reach && inside > 0f) { must++; Assert.IsTrue(there, $"{away} m off and {inside} m inside the view, and left out"); }
                            if (!there) continue;
                            float allowed = tufts[t].Radius * ForestNeedles.Spread * tree.Size + Sway + ForestNeedleJob.Slack;
                            Assert.Less(away, Reach + ForestNeedleJob.Slack + 1e-2f); Assert.Greater(inside, -allowed - 1e-2f);
                            Assert.LessOrEqual(g, away < Reach * ForestNeedles.End0 ? 0 : away < Reach * ForestNeedles.End1 ? 1 : 2, $"too few cards {away} m off");
                        }
                    TestContext.WriteLine($"room for {room}: {count} picked, {must} in view; the furthest picked {furthestIn:F1} m off, the nearest left out {nearestOut:F1}");
                    if (room == 500) { Assert.AreEqual(500, count); Assert.Less(furthestIn, 0.7f * Reach); } else Assert.Greater(must, 500);
                }
            }
            finally
            {
                positions.Dispose(); ranges.Dispose(); regions.Dispose(); drawn.Dispose(); tiles.Dispose(); cull.Dispose(); trees.Dispose(); planes.Dispose();
                tuftArray.Dispose(); firstArray.Dispose(); balls.Dispose(); nearest.Dispose();
            }
        }

        static ScatterJobTests.World Woods(bool needles) => new ScatterJobTests.World(null, f =>
        {
            var b = Boreal;
            f.Levels = b.Levels; f.Canopy = b.Canopy; f.LodDistances = b.LodDistances; f.OwnShade = b.OwnShade; f.ShadowLevel = b.ShadowLevel; f.ShadowBlend = b.ShadowBlend;
            f.NeedleMaterial = needles ? b.NeedleMaterial : null; f.NeedleReach = b.NeedleReach;
        });

        static float Light(Color32[] picture) => (float)picture.Average(c =>
            0.2126 * Mathf.GammaToLinearSpace(c.r / 255f) + 0.7152 * Mathf.GammaToLinearSpace(c.g / 255f) + 0.0722 * Mathf.GammaToLinearSpace(c.b / 255f));

        // The needles show, and leave the forest about as light as the cushions did, or a forest would be ringed where they
        // begin. Without any reach the trees are as they are without needles, to the bit, and so they are from further off.
        [Test]
        public void NeedlesStandInForTheCushions()
        {
            Color32[] bare;
            using (var plain = Woods(false))
            {
                plain.Stand(plain.Woodland(), 2.0, 0.1); plain.Settle(draw: false);
                bare = ScatterJobTests.Picture(plain, 100f);
                Assert.AreEqual(0, plain.Root.Scatter.Forest.Needled);
            }
            using var w = Woods(true);
            double wood = w.Woodland();
            var    f    = w.Root.Settings.Macro.Forest;
            float  reach = f.NeedleReach;
            float  signed = 0f; int n = 0;
            foreach (var (up, down) in new[] { (2.0, 0.1), (6.0, 0.0), (25.0, 0.6) })
            {
                w.Stand(wood, up, down); w.Settle(draw: false);
                f.NeedleReach = 0f;    var without = ScatterJobTests.Picture(w, 100f);
                Assert.AreEqual(0, w.Root.Scatter.Forest.Needled);
                if (n == 0) Assert.AreEqual(0, bare.Zip(without, ScatterJobTests.Distance).Count(d => d > 0), "the trees changed where there are no needles");
                f.NeedleReach = reach; var with = ScatterJobTests.Picture(w, 100f);
                float off = Light(with) / Light(without) - 1f, share = without.Zip(with, ScatterJobTests.Distance).Count(d => d > 4) / (float)with.Length;
                TestContext.WriteLine($"{up} m up: {w.Root.Scatter.Forest.Needled} cushions, {100f * off:F1}% lighter, {100f * share:F0}% of the picture changed");
                Assert.Greater(w.Root.Scatter.Forest.Needled, 200); Assert.Greater(share, 0.05f);      // of all of it, ground and sky too
                Assert.Less(math.abs(off), 0.2f);
                signed += off; n++;
            }
            Assert.Less(math.abs(signed / n), 0.12f);

            w.Stand(wood, 120.0, 1.0); w.Settle(draw: false);
            f.NeedleReach = 0f;    var far = ScatterJobTests.Picture(w, 100f);
            f.NeedleReach = reach; var same = ScatterJobTests.Picture(w, 100f);
            Assert.AreEqual(0, far.Zip(same, ScatterJobTests.Distance).Count(d => d > 0), "needles past their reach");
        }

        [Test]
        public void TheShaderCompiles()
        {
            var shader = AssetDatabase.LoadAssetAtPath<Shader>("Assets/Shaders/SonomaNeedles.shader");
            Assert.IsFalse(ShaderUtil.ShaderHasError(shader), "the needles' shader has an error");
            var sub = ShaderUtil.GetShaderData(shader).GetSerializedSubshader(0);
            Assert.AreEqual(1, sub.PassCount);
            foreach (string m in new[] { null, "_MAIN_LIGHT_SHADOWS", "_MAIN_LIGHT_SHADOWS_CASCADE" })
            foreach (var stage in new[] { UnityEditor.Rendering.ShaderType.Vertex, UnityEditor.Rendering.ShaderType.Fragment })
            {
                var info = sub.GetPass(0).CompileVariant(stage, m == null ? new string[0] : new[] { m }, UnityEditor.Rendering.ShaderCompilerPlatform.D3D, BuildTarget.StandaloneWindows64);
                foreach (var msg in info.Messages)
                    Assert.IsFalse(msg.severity == UnityEditor.Rendering.ShaderCompilerMessageSeverity.Error || msg.file != null && msg.file.Contains("Sonoma"), $"{stage} {m}: {msg.message} ({msg.file}:{msg.line})");
                Assert.IsTrue(info.Success, $"{stage} {m} did not compile");
            }
        }

        // The pines have their needles, drawn after the occlusion, which would outline each in black, and before the sea; the
        // picture averages to the cushions' own colour; and the finest level ends while its cushions are still drawn in.
        [Test]
        public void TheWhitePinesHaveTheirNeedles()
        {
            var s = Boreal;
            Assert.IsNotNull(s.NeedleMaterial); Assert.AreEqual("Sonoma/Needles", s.NeedleMaterial.shader.name);
            Assert.IsNull(AssetDatabase.LoadAssetAtPath<ForestSettings>("Assets/Settings/Forest.asset").NeedleMaterial, "the first tile's foliage is not in cushions");
            Assert.Greater(s.NeedleMaterial.renderQueue, (int)UnityEngine.Rendering.RenderQueue.GeometryLast);
            Assert.Less(s.NeedleMaterial.renderQueue, AssetDatabase.LoadAssetAtPath<Material>("Assets/Materials/Ocean.mat").renderQueue);
            Assert.LessOrEqual(s.LodDistances[0], (1f - ForestNeedles.Fade) * s.NeedleReach);

            var import = (TextureImporter)AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(s.NeedleMaterial.GetTexture("_MainTex")));
            Assert.IsFalse(import.sRGBTexture, "the picture is a share of the colour"); Assert.IsTrue(import.mipMapsPreserveCoverage, "far needles would thin out");
            var picture = new Texture2D(2, 2, TextureFormat.RGBA32, false, true);
            try
            {
                Assert.IsTrue(picture.LoadImage(System.IO.File.ReadAllBytes(import.assetPath)));
                double sum = 0.0, weight = 0.0;
                foreach (var c in picture.GetPixels32()) { double a = c.a / 255.0; sum += a * (0.2126 * c.r + 0.7152 * c.g + 0.0722 * c.b) / 255.0; weight += a; }
                Assert.AreEqual(0.5, sum / weight, 0.02);
            }
            finally { UnityEngine.Object.DestroyImmediate(picture); }
        }
    }
}
