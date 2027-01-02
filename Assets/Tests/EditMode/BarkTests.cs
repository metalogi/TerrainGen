using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using Sonoma.Core.Content;
using Sonoma.Systems.Configuration;

namespace Sonoma.Tests
{
    // Bark on the white pines' stems and branches (Docs/M7_Content_Plan.md, M7g). Editor-only.
    public class BarkTests
    {
        const string Picture = "Assets/Meshes/Trees/PineBark.png";
        static ForestSettings Boreal => AssetDatabase.LoadAssetAtPath<ForestSettings>("Assets/Settings/ForestBoreal.asset");

        static float3 About(ForestBark.Skin s, int i) => new float3(s.Places[i].x - s.At[i].x, s.Places[i].y, s.Places[i].z - s.At[i].y);

        // The picture goes round every stem and branch without a tear: on each triangle it is about as large as the bark is,
        // and turned the way the shader takes it to be.
        [Test]
        public void TheBarkGoesRoundEveryTube([Values(0, 1)] int level)
        {
            var mesh = Boreal.Levels[level];
            var s = ForestBark.Wrap(mesh, round: level == 0);
            // The needles find their cushions by the vertices' old numbers.
            CollectionAssert.AreEqual(mesh.vertices, s.Places.Take(mesh.vertexCount));
            CollectionAssert.AreEqual(mesh.uv2, s.Ids.Take(mesh.vertexCount));
            int[] old = mesh.triangles; Vector2[] id = mesh.uv2;
            CollectionAssert.AreEqual(old.Where((_, i) => id[old[i - i % 3]].y > 0f), s.Triangles.Where((_, i) => s.Ids[s.Triangles[i - i % 3]].y > 0f), "the foliage changed");

            var stems = new HashSet<int>(); int wrapped = 0, strips = 0;
            for (int i = 0; i < s.Triangles.Length; i += 3)
            {
                int a = s.Triangles[i], b = s.Triangles[i + 1], c = s.Triangles[i + 2];
                if (s.Ids[a].y > 0f) { Assert.AreEqual(Vector4.zero, s.Barks[a]); continue; }
                bool has = s.Barks[a].w < 0f;
                Assert.IsTrue(has == s.Barks[b].w < 0f && has == s.Barks[c].w < 0f);
                if (!has) { strips++; continue; }
                wrapped++;
                Assert.AreEqual(s.Barks[a].z, s.Barks[b].z); Assert.AreEqual(s.Barks[a].z, s.Barks[c].z);
                float3 axis = ForestBark.UnpackAxis(s.Barks[a].z);
                if (axis.y > 0.999f) stems.Add((int)math.round(s.Ids[a].x));

                float3 p = About(s, a), e = About(s, b) - p, f = About(s, c) - p, face = math.cross(e, f);
                float3 n = math.normalize((float3)(s.Normals[a] + s.Normals[b] + s.Normals[c]));
                Assert.Greater(math.dot(face, n), 0f, "a side faces in");
                // How the picture's two ways run over the triangle, per metre.
                float2 du = (Vector2)(s.Barks[b] - s.Barks[a]), dv = (Vector2)(s.Barks[c] - s.Barks[a]);
                float  area = math.lengthsq(face);
                float3 alongF = math.cross(f, face) / area, alongE = math.cross(face, e) / area;
                float3 gu = alongF * du.x + alongE * dv.x, gv = alongF * du.y + alongE * dv.y;
                Assert.Greater(math.dot(math.normalize(gu), math.cross(n, axis)), 0.7f, "across the picture is not round the tube");
                Assert.Greater(math.dot(math.normalize(gv), axis), 0.7f, "up the picture is not along the tube");
                Assert.Less(math.length(gu), 90f);
            }
            TestContext.WriteLine($"level {level}: {wrapped} triangles with bark, {strips} without, {s.Places.Length - mesh.vertexCount} vertices more than {mesh.vertexCount}");
            Assert.AreEqual(ForestTile.Trees, stems.Count, "a tree's stem has no bark");
            if (level == 0) Assert.AreEqual(0, strips, "a branch has no bark");
        }

        // A stem's bark does not move as its tree changes level: at one height and side it is the same place in the picture.
        [Test]
        public void TheBarkStaysAcrossTheLevels()
        {
            var levels = new[] { Stems(0), Stems(1) };
            for (int t = 0; t < ForestTile.Trees; t++)
            {
                Assert.AreEqual(levels[0][t].x, levels[1][t].x, 1e-4f, $"tree {t}: up the stem, a metre");
                Assert.AreEqual(levels[0][t].y, levels[1][t].y, 1e-3f, $"tree {t}: where it starts");
                Assert.AreEqual(levels[0][t].z, levels[1][t].z, 1e-3f, $"tree {t}: round the stem");
            }

            // By tree: how much of the picture a metre up is, where it is at the ground, and where it is round the side that faces x.
            static float3[] Stems(int level)
            {
                var s = ForestBark.Wrap(Boreal.Levels[level], level == 0);
                var of = new float3[ForestTile.Trees];
                foreach (var tree in Enumerable.Range(0, s.Places.Length).Where(i => s.Barks[i].w < 0f && ForestBark.UnpackAxis(s.Barks[i].z).y > 0.999f).GroupBy(i => (int)math.round(s.Ids[i].x)))
                {
                    int low = tree.OrderBy(i => s.Places[i].y).First(), high = tree.OrderBy(i => s.Places[i].y).Last();
                    float up = (s.Barks[high].y - s.Barks[low].y) / (s.Places[high].y - s.Places[low].y);
                    // The widths round it, from a step between two corners of one triangle's ring, is whole: try them.
                    float round = math.max(1f, math.round(2f * up * 2f * math.PI * Radius(s, tree.ToArray())));
                    float turn  = math.atan2(s.Normals[low].z, s.Normals[low].x) / (2f * math.PI) * round;
                    of[tree.Key] = new float3(up, s.Barks[low].y - up * s.Places[low].y, math.frac(s.Barks[low].x - turn + 0.5f));
                }
                return of;
            }

            // Of the ring at half a metre, across its middle.
            static float Radius(ForestBark.Skin s, int[] tree)
            {
                float y = tree.OrderBy(i => math.abs(s.Places[i].y - 0.5f)).Select(i => s.Places[i].y).First();
                var ring = tree.Where(i => math.abs(s.Places[i].y - y) < 1e-3f).ToArray();
                int a = ring[0], b = ring.OrderByDescending(i => Vector3.Distance(s.Normals[i], s.Normals[a])).First();
                return Vector3.Distance(s.Places[a], s.Places[b]) / Vector3.Distance(s.Normals[a], s.Normals[b]);
            }
        }

        [Test]
        public void TheAxisSurvivesItsPacking()
        {
            var r = new Unity.Mathematics.Random(3);
            for (int i = 0; i < 2000; i++)
            {
                float3 d = i == 0 ? new float3(0f, 1f, 0f) : i == 1 ? new float3(0f, -1f, 0f) : r.NextFloat3Direction();
                Assert.Less(math.distance(d, ForestBark.UnpackAxis(ForestBark.PackAxis(d))), 2e-3f);
            }
        }

        // It keeps the bark's colour, leans no way, and repeats.
        [Test]
        public void ThePictureIsEven()
        {
            var s = Boreal;
            Assert.IsNotNull(s.Bark);
            Assert.IsNull(AssetDatabase.LoadAssetAtPath<ForestSettings>("Assets/Settings/Forest.asset").Bark);
            Assert.AreEqual(Picture, AssetDatabase.GetAssetPath(s.Bark));
            var import = (TextureImporter)AssetImporter.GetAtPath(Picture);
            Assert.IsFalse(import.sRGBTexture); Assert.IsTrue(import.mipmapEnabled); Assert.AreEqual(TextureWrapMode.Repeat, import.wrapMode);
            StringAssert.Contains($"#define SONOMA_BARK_STEEPEST {ForestBark.Steepest:F1} ", ShaderSource.Load("SonomaForest.shader"));

            var t = new Texture2D(2, 2, TextureFormat.RGB24, false, true);
            try
            {
                Assert.IsTrue(t.LoadImage(System.IO.File.ReadAllBytes(Picture)));
                var px = t.GetPixels32(); int w = t.width, h = t.height;
                Assert.AreEqual(2 * w, h);
                double R = 0, G = 0, B = 0;
                foreach (var c in px) { R += c.r; G += c.g; B += c.b; }
                Assert.AreEqual(127.5, R / px.Length, 1.0); Assert.AreEqual(127.5, G / px.Length, 1.0); Assert.AreEqual(127.5, B / px.Length, 2.5);
                double Step(Func<int, int> a, Func<int, int> b, int n) => Enumerable.Range(0, n).Average(i => math.abs(px[a(i)].b - px[b(i)].b));
                Assert.Less(Step(y => y * w, y => y * w + w - 1, h), 1.6 * Step(y => y * w + w / 2, y => y * w + w / 2 - 1, h), "a seam up the picture");
                Assert.Less(Step(x => x, x => (h - 1) * w + x, w), 1.6 * Step(x => h / 2 * w + x, x => (h / 2 - 1) * w + x, w), "a seam across it");
            }
            finally { UnityEngine.Object.DestroyImmediate(t); }
        }

        // Bark shows close up, leaves the forest as light as it was, and is gone past its reach.
        [Test]
        public void TheBarkShows()
        {
            using var w = new ScatterJobTests.World(null, f =>
            {
                var b = Boreal;
                f.Levels = b.Levels; f.Canopy = b.Canopy; f.LodDistances = b.LodDistances; f.OwnShade = b.OwnShade; f.ShadowLevel = b.ShadowLevel; f.ShadowBlend = b.ShadowBlend;
                f.NeedleMaterial = b.NeedleMaterial; f.NeedleReach = b.NeedleReach; f.Bark = b.Bark; f.BarkReach = b.BarkReach; f.BarkRelief = b.BarkRelief;
            });
            double wood = w.Woodland();
            var    f    = w.Root.Settings.Macro.Forest;
            foreach (var (up, down, shows) in new[] { (1.7, 0.0, true), (120.0, 1.0, false) })
            {
                w.Stand(wood, up, down); w.Settle(draw: false);
                f.BarkReach = 0f;  var without = ScatterJobTests.Picture(w, 100f);
                f.BarkReach = 50f; var with    = ScatterJobTests.Picture(w, 100f);
                float off = Light(with) / Light(without) - 1f, share = without.Zip(with, ScatterJobTests.Distance).Count(d => d > 2) / (float)with.Length;
                TestContext.WriteLine($"{up} m up: {100f * off:F1}% lighter, {100f * share:F1}% of the picture changed");
                if (!shows) { Assert.AreEqual(0f, share, "bark past its reach"); continue; }
                Assert.Greater(share, 0.01f); Assert.Less(math.abs(off), 0.05f);
            }
        }

        static float Light(Color32[] picture) => (float)picture.Average(c =>
            0.2126 * Mathf.GammaToLinearSpace(c.r / 255f) + 0.7152 * Mathf.GammaToLinearSpace(c.g / 255f) + 0.0722 * Mathf.GammaToLinearSpace(c.b / 255f));

        [Test]
        public void TheTreesShaderCompiles()
        {
            var shader = AssetDatabase.LoadAssetAtPath<Shader>("Assets/Shaders/SonomaForest.shader");
            Assert.IsFalse(ShaderUtil.ShaderHasError(shader));
            var sub = ShaderUtil.GetShaderData(shader).GetSerializedSubshader(0);
            for (int p = 0; p < sub.PassCount; p++)
            foreach (string m in new[] { null, "_MAIN_LIGHT_SHADOWS_CASCADE" })
            foreach (var stage in new[] { UnityEditor.Rendering.ShaderType.Vertex, UnityEditor.Rendering.ShaderType.Fragment })
            {
                if (p > 0 && m != null) continue;
                var info = sub.GetPass(p).CompileVariant(stage, m == null ? new string[0] : new[] { m }, UnityEditor.Rendering.ShaderCompilerPlatform.D3D, BuildTarget.StandaloneWindows64);
                foreach (var msg in info.Messages)
                    Assert.IsFalse(msg.severity == UnityEditor.Rendering.ShaderCompilerMessageSeverity.Error || msg.file != null && msg.file.Contains("Sonoma"), $"{p} {stage} {m}: {msg.message} ({msg.file}:{msg.line})");
                Assert.IsTrue(info.Success, $"{p} {stage} {m} did not compile");
            }
        }
    }
}
