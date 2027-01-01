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
using Sonoma.Core.CoordinateSpace;
using Sonoma.Core.Generation;
using Sonoma.Core.Quadtree;
using Sonoma.Core.Surface;
using Sonoma.Systems.Configuration;

namespace Sonoma.Tests
{
    // The forest's tile, its canopy table, its jobs and its drawing (Docs/M7_Content_Plan.md, M7e).
    // Editor-only; ForestTests holds the pure half.
    public class ForestJobTests
    {
        [TearDown]
        public void TearDown() => ChunkJobRunner.DisposeIndices();

        static ForestSettings Shipped => AssetDatabase.LoadAssetAtPath<ForestSettings>("Assets/Settings/Forest.asset");

        // -- The tile and its table ------------------------------------------

        // Every level holds the same 64 trees, each about its own base, and one mesh holds every level.
        [Test]
        public void TheTileComesApartIntoItsTrees()
        {
            var s = Shipped;
            Assert.AreEqual(5, s.Levels.Length);
            foreach (var level in s.Levels)
            {
                ForestMesh.Corners(level, out var corners, out var first);
                Assert.AreEqual(level.triangles.Length, corners.Length);
                Assert.AreEqual(corners.Length, first[ForestTile.Trees]);
                for (int t = 0; t < ForestTile.Trees; t++)
                {
                    var tree = corners.Skip(first[t]).Take(first[t + 1] - first[t]).ToArray();
                    Assert.Greater(tree.Length, 0, $"{level.name} has no tree {t}");
                    Assert.AreEqual(0, tree.Length % 3);
                    float top = tree.Max(c => c.Position.y);
                    Assert.That(top, Is.InRange(5f, 12.5f), $"{level.name}, tree {t}: not a tree's height");
                    Assert.Greater(tree.First(c => c.Position.y == top).Height, 0.95f, "the height up the tree does not end at its top");
                    // About the base and not about the tile's corner, or its turn would swing it away.
                    Assert.Less(tree.Max(c => math.length(c.Position.xz)), 3.5f, $"{level.name}, tree {t} is not about its base");
                    Assert.Less(math.length(tree.Aggregate(float2.zero, (a, c) => a + c.Position.xz) / tree.Length), 0.6f);
                }
            }

            var mesh = ForestMesh.Combine(s.Levels, out var args);
            try
            {
                Assert.AreEqual(s.Levels.Sum(l => l.vertexCount), mesh.vertexCount);
                Assert.AreEqual(10, args.Length);
                for (int l = 0; l < 5; l++)
                {
                    Assert.AreEqual(s.Levels[l].triangles.Length, args[l].indexCountPerInstance);
                    Assert.AreEqual(args[l].startIndex, args[l + 5].startIndex);
                    Assert.AreEqual(s.Levels.Take(l).Sum(m => m.triangles.Length), args[l].startIndex);
                }
                // Each vertex says its tree and its level.
                var uv = mesh.uv; int[] order = mesh.triangles;
                for (int l = 0; l < 5; l++)
                    CollectionAssert.AreEquivalent(Enumerable.Range(64 * l, 64), order.Skip((int)args[l].startIndex).Take((int)args[l].indexCountPerInstance)
                                                                                      .Select(i => (int)math.round(uv[i].x)).Distinct());
            }
            finally { UnityEngine.Object.DestroyImmediate(mesh); }
        }

        // The bake against forests whose cover is known: small cones, so far apart that few hide another.
        [Test]
        public void TheCanopyIsWhatTheTreesHide()
        {
            const float Radius = 0.3f, Height = 1.5f;
            const int Sides = 24;
            var corners = new List<ForestCorner>();
            var first   = new int[ForestCanopy.Trees + 1];
            for (int t = 0; t < ForestCanopy.Trees; t++)
            {
                for (int k = 0; k < Sides; k++)
                {
                    float a = 2f * math.PI * k / Sides, b = 2f * math.PI * (k + 1) / Sides;
                    corners.Add(new ForestCorner { Position = new float3(0f, Height, 0f), Height = 1f });
                    corners.Add(new ForestCorner { Position = new float3(math.cos(b), 0f, math.sin(b)) * Radius });
                    corners.Add(new ForestCorner { Position = new float3(math.cos(a), 0f, math.sin(a)) * Radius });
                }
                first[t + 1] = corners.Count;
            }
            using var table = new NativeArray<float3>(ForestCanopy.Bake(corners.ToArray(), first, corners.ToArray(), first, 1f, 1f, 0f), Allocator.TempJob);
            // At the table's densest every cell has two.
            foreach (int j in new[] { ForestCanopy.Elevations - 1, 7, 4 })
            {
                float  sine = ForestCanopy.SineAt(j), along = Height * math.sqrt(1f - math.min(sine * sine, 1f)) / sine;
                double area = math.PI * Radius * Radius;     // and past the base, the tangents to where the top is seen
                if (along > Radius)
                    area = Radius * Radius * (math.PI - math.acos(Radius / along)) + Radius * math.sqrt(along * along - Radius * Radius);
                double cover = 1.0 - math.exp(-2.0 * area / (ForestCanopy.Cell * ForestCanopy.Cell));
                float  baked = ForestCanopy.Look(table, ForestCanopy.MostDensity, sine).x;
                Assert.AreEqual(baked, ForestCanopy.Look(table, ForestCanopy.MostDensity, sine).z, "one tile gives two shades");
                TestContext.WriteLine($"sine {sine:F2}: {baked:F4} hidden, {cover:F4} by the cones' own outline");
                Assert.AreEqual(cover, baked, 0.05 * cover);
            }
        }

        // The shipped table is the shipped tile's: nothing where there are no trees, everything at a grazing
        // look, more for more trees and for a lower look.
        [Test]
        public void TheCanopyTableIsTheTiles()
        {
            var s = Shipped;
            Assert.IsNotNull(s.Canopy); Assert.IsTrue(s.Canopy.IsWhole);
            ForestMesh.Corners(s.Levels, out var corners, out var first);
            Assert.AreEqual(ForestCanopy.Hash(corners, first, s.SizeMin, s.SizeMax), s.Canopy.Baked,
                            "the tile, the sizes or the placing changed: run Tools > Sonoma > Bake Forest Canopy");
            Assert.AreNotEqual(ForestCanopy.Hash(corners, first, s.SizeMin, s.SizeMax + 0.01f), s.Canopy.Baked);

            using var table = s.Canopy.ToNative(Allocator.TempJob);
            for (int j = 0; j < ForestCanopy.Elevations; j++)
            for (int i = 0; i < ForestCanopy.Densities; i++)
            {
                var at = ForestCanopy.Look(table, ForestCanopy.DensityAt(i), ForestCanopy.SineAt(j));
                Assert.AreEqual(s.Canopy.Values[j * ForestCanopy.Densities + i].x, at.x, 1e-4f, "Look does not read the entry it was baked at");
                if (i == 0) { Assert.AreEqual(0f, at.x, 1e-6f); continue; }
                Assert.GreaterOrEqual(at.x + 1e-3f, ForestCanopy.Look(table, ForestCanopy.DensityAt(i - 1), ForestCanopy.SineAt(j)).x);
                if (j > 0) Assert.LessOrEqual(at.x - 1e-3f, ForestCanopy.Look(table, ForestCanopy.DensityAt(i), ForestCanopy.SineAt(j - 1)).x);
                Assert.That(at.y, Is.InRange(0.2f, 0.95f));
                Assert.GreaterOrEqual(at.z + 0.05f, at.x, "the finest trees shade less than the coarsest hide");
            }
            Assert.Greater(ForestCanopy.Look(table, 1f, 0f).x, 0.98f);
            Assert.That(ForestCanopy.Look(table, 1f, 1f).x, Is.InRange(0.35f, 0.55f), "a full forest seen from overhead");
        }

        // Widened as the table says, every level hides as much ground as the finest, from overhead and on the way
        // down to a view from the side; as they come from the generator they do not.
        [Test]
        public void TheLevelsHideTheSame()
        {
            var s = Shipped;
            ForestMesh.Corners(s.Levels, out var corners, out var first);
            Assert.AreEqual(s.Levels.Length, s.Canopy.Widen.Length); Assert.AreEqual(0f, s.Canopy.Widen[0]);
            float worst = 0f, bare = 0f;
            foreach (int i in new[] { 5, ForestCanopy.WidenAt })
            foreach (int j in new[] { 2, 5, 8, ForestCanopy.Elevations - 1 })
            {
                float finest = ForestCanopy.Hidden(corners[0], first[0], s.SizeMin, s.SizeMax, 0f, i, j);
                string line = $"density {ForestCanopy.DensityAt(i):F2}, sine {ForestCanopy.SineAt(j):F2}: {finest:F3}";
                for (int l = 1; l < corners.Length; l++)
                {
                    float plain = ForestCanopy.Hidden(corners[l], first[l], s.SizeMin, s.SizeMax, 0f, i, j),
                          wide  = ForestCanopy.Hidden(corners[l], first[l], s.SizeMin, s.SizeMax, s.Canopy.Widen[l], i, j);
                    line += $", {plain:F3} > {wide:F3}";
                    worst = math.max(worst, math.abs(wide - finest)); bare = math.max(bare, math.abs(plain - finest));
                }
                TestContext.WriteLine(line);
            }
            TestContext.WriteLine($"widened by {string.Join(", ", s.Canopy.Widen)}: at most {worst:F3} from the finest, {bare:F3} without");
            Assert.Less(worst, 0.03f); Assert.Greater(bare, 0.08f);
        }

        // -- Drawing ---------------------------------------------------------

        // SonomaTreeLevel.
        static int LevelOf(float away, float own, float4 lods) => math.csum(math.select(int4.zero, new int4(1), away >= lods * (1f - ForestParams.SwapBand * own)));

        // The culling against the plain rule, tile by tile: each tile that is to be drawn, at every level one of
        // its trees may be at and no other, once each, with its chunk's share: in the half for the picture if it is
        // in view, and in the half for the shadow map if it is near, there at castFrom at the finest; over a sweep of
        // distances from the camera to past the range.
        [Test]
        public void EveryTileIsDrawnAtItsTreesLevels([Values(0, 1)] int castFrom)
        {
            const int Slots = 60, PerSlot = 16, N = Slots * PerSlot, Levels = 5;
            const float Range = 1270f, Reach = 90f; float Sway = 6f * castFrom;
            float4 lods = new float4(122f, 244f, 487f, 974f);
            var rng = new Unity.Mathematics.Random(0xF0Cu);
            using var planes = new NativeArray<float4>(new[] { new float4(1, 0, 0, 0), new float4(0, 1, 0, 400), new float4(0, -1, 0, 400),
                                                               new float4(0, 0, 1, 400), new float4(0, 0, -1, 400), new float4(-1, 0, 0, 5000) }, Allocator.TempJob);
            using var drawn   = new NativeArray<int>(Enumerable.Range(0, Slots).Where(s => s % 5 != 0).ToArray(), Allocator.TempJob);
            using var where   = new NativeArray<float4>(Enumerable.Range(0, Slots).Select(s => new float4(2000f * (s - 12) / Slots, rng.NextFloat2(-150f, 150f), 7f)).ToArray(), Allocator.TempJob);
            using var ranges  = new NativeArray<ScatterRange>(Enumerable.Range(0, Slots).Select(s => new ScatterRange { Start = s * PerSlot, Count = PerSlot, Radius = 175f }).ToArray(), Allocator.TempJob);
            using var regions = new NativeArray<uint>(Enumerable.Range(0, Slots).Select(s => s % 3 == 0 ? 0x0033u : ForestPlacement.AllRegions).ToArray(), Allocator.TempJob);
            using var tiles   = new NativeArray<ForestCullTile>(Enumerable.Range(0, N).Select(i => new ForestCullTile
                { Centre = rng.NextFloat3(-80f, 80f), Radius = 30f, Regions = 1u << i % 16 }).ToArray(), Allocator.TempJob);
            using var picked  = new NativeArray<uint>(4 * N, Allocator.TempJob);
            using var group   = new NativeArray<byte>(4 * N, Allocator.TempJob);
            using var visible = new NativeArray<uint>(4 * N, Allocator.TempJob);
            using var args    = new NativeArray<GraphicsBuffer.IndirectDrawIndexedArgs>(2 * Levels, Allocator.TempJob);
            using var total   = new NativeArray<int>(1, Allocator.TempJob);
            new ForestCullJob
            {
                Camera = 0f, Range = Range, ShadowReach = Reach, Sway = Sway, LodDistances = lods, Drawn = drawn.Length, Levels = Levels, CastFrom = castFrom, Planes = planes, DrawnSlots = drawn,
                Positions = where, Ranges = ranges, Regions = regions, Tiles = tiles, Picked = picked, PickedGroup = group, Visible = visible, Args = args, Total = total,
            }.Run();

            var got = new HashSet<(int tile, int group)>();
            for (int g = 0; g < 2 * Levels; g++)
                for (int k = 0; k < args[g].instanceCount; k++)
                {
                    uint v = visible[(int)args[g].startInstance + k];
                    int  i = (int)(v & 0xFFFFu);
                    Assert.IsTrue(got.Add((i, g)), $"tile {i} is drawn twice at level {g % Levels}");
                    Assert.AreEqual(regions[i / PerSlot], v >> ForestCullJob.IndexBits);
                }
            Assert.AreEqual(got.Count, total[0]);
            var seen = new int[2 * Levels]; int beyond = 0, elsewhere = 0, twice = 0;
            for (int i = 0; i < N; i++)
            {
                int    slot = i / PerSlot;
                float3 at   = where[slot].xyz + tiles[i].Centre;
                float  d    = math.length(at);
                bool   casts = d - 30f < Reach, inside = Enumerable.Range(0, 6).All(p => math.dot(planes[p].xyz, at) + planes[p].w >= -30f - Sway);
                bool   wanted = slot % 5 != 0 && (tiles[i].Regions & regions[slot]) != 0u && d - 30f <= Range && (casts || inside);
                if (d - 30f > Range) beyond++; else if (!inside) elsewhere++;
                // Trees all through its sphere, each at its own level.
                var levels = new HashSet<int>();
                if (wanted)
                    for (int k = 0; k <= 600; k++)
                        foreach (float own in new[] { 0f, 0.5f, 0.9999f })
                            levels.Add(LevelOf(math.max(d - 30f + 0.1f * k, 0f), own, lods));
                for (int g = 0; g < 2 * Levels; g++)
                {
                    bool here = g < Levels ? casts && levels.Any(l => math.max(l, castFrom) == g) : inside && levels.Contains(g - Levels);
                    Assert.AreEqual(here, got.Contains((i, g)), $"tile {i}, {d} m off, level {g % Levels}, {(g < Levels ? "shadow" : "picture")}");
                    if (here) seen[g]++;
                }
                if (levels.Count > 1) twice++;
            }
            Assert.Greater(twice, 0);
            Assert.Greater(seen[castFrom], 0); for (int l = 0; l < castFrom; l++) Assert.AreEqual(0, seen[l]);
            for (int l = 0; l < Levels; l++) Assert.Greater(seen[Levels + l], 0, $"nothing at level {l}");
            Assert.Greater(beyond, 0); Assert.Greater(elsewhere, 0);
        }

        // A tile near enough casts wherever a point it shades is in view and within the shadow distance, tried by points
        // all through what it shades; and the tiles left out are a good share, or nothing is saved.
        [Test]
        public void OnlyShadowsThatMayShowAreDrawn()
        {
            const int N = 1500, Levels = 5;
            const float Reach = 140f, Distance = 100f, Radius = 12f;
            var rng = new Unity.Mathematics.Random(0x5EEu);
            int near = 0, cast = 0, shows = 0;
            using var planes  = new NativeArray<float4>(6, Allocator.TempJob);
            using var drawn   = new NativeArray<int>(1, Allocator.TempJob);
            using var where   = new NativeArray<float4>(1, Allocator.TempJob);
            using var ranges  = new NativeArray<ScatterRange>(new[] { new ScatterRange { Count = N, Radius = 300f } }, Allocator.TempJob);
            using var regions = new NativeArray<uint>(new[] { ForestPlacement.AllRegions }, Allocator.TempJob);
            using var tiles   = new NativeArray<ForestCullTile>(N, Allocator.TempJob);
            using var picked  = new NativeArray<uint>(4 * N, Allocator.TempJob);
            using var group   = new NativeArray<byte>(4 * N, Allocator.TempJob);
            using var visible = new NativeArray<uint>(4 * N, Allocator.TempJob);
            using var args    = new NativeArray<GraphicsBuffer.IndirectDrawIndexedArgs>(2 * Levels, Allocator.TempJob);
            using var total   = new NativeArray<int>(1, Allocator.TempJob);
            var planesOut = planes; var tilesOut = tiles;
            for (int view = 0; view < 12; view++)
            {
                var clip = Matrix4x4.Perspective(60f, 16f / 9f, 0.2f, 20000f) * Matrix4x4.Scale(new Vector3(1f, 1f, -1f)) * Matrix4x4.Rotate(Quaternion.Inverse(rng.NextQuaternionRotation()));
                var six  = GeometryUtility.CalculateFrustumPlanes(clip);
                for (int p = 0; p < 6; p++) planesOut[p] = new float4(six[p].normal, six[p].distance);
                float3 light = rng.NextFloat3Direction();
                for (int i = 0; i < N; i++) tilesOut[i] = new ForestCullTile { Centre = rng.NextFloat3Direction() * 180f * math.pow(rng.NextFloat(), 1f / 3f), Radius = Radius, Regions = 1u };
                new ForestCullJob
                {
                    Camera = 0f, Range = 1270f, ShadowReach = Reach, Light = light, ShadowDistance = Distance, LodDistances = new float4(122f, 244f, 487f, 974f), Drawn = 1, Levels = Levels,
                    Planes = planes, DrawnSlots = drawn, Positions = where, Ranges = ranges, Regions = regions, Tiles = tiles, Picked = picked, PickedGroup = group, Visible = visible, Args = args, Total = total,
                }.Run();
                var casts = new HashSet<int>();
                for (int g = 0; g < Levels; g++)
                    for (int k = 0; k < args[g].instanceCount; k++) casts.Add((int)(visible[(int)args[g].startInstance + k] & 0xFFFFu));
                for (int i = 0; i < N; i++)
                {
                    if (math.length(tiles[i].Centre) - Radius >= Reach) { Assert.IsFalse(casts.Contains(i)); continue; }
                    near++; if (casts.Contains(i)) cast++;
                    bool seen = false;
                    for (int k = 0; k < 300 && !seen; k++)
                    {
                        float3 at = tiles[i].Centre + rng.NextFloat3Direction() * Radius * rng.NextFloat() + light * rng.NextFloat(0f, 260f);
                        seen = math.length(at) < Distance;
                        for (int p = 0; p < 6 && seen; p++) seen = math.dot(planes[p].xyz, at) + planes[p].w >= 0f;
                    }
                    if (!seen) continue;
                    shows++;
                    Assert.IsTrue(casts.Contains(i), $"view {view}: tile {i} at {tiles[i].Centre} shades what is in view, the light going {light}");
                }
            }
            TestContext.WriteLine($"{near} tiles near enough, {cast} cast, {shows} found to shade what is in view");
            Assert.Greater(shows, 500);
            Assert.Less(cast, 0.6 * near);
        }

        // SonomaPlaceTree, drawn: each tree of a real chunk where its record says, on ground part of the way to
        // the parent's by the chunk's own morph factor, with its axes, size and tint, and none but those that
        // stand in the sixteenths asked for.
        [Test]
        public void TheShaderPutsTreesWhereTheirCellsSay()
        {
            using var g = new Ground("EarthStress");
            var rng  = new Unity.Mathematics.Random(0x6F0u);
            var node = g.Find(ref rng, g.Forest.TileDepth - 1, 0, false);
            var c    = g.Place(node);
            Assert.Greater(c.Planted.Trees, 40);
            const uint Part = 0xF0F3u;
            float3 chunk = new float3(12f, -30f, 45f), view = new float3(100f, 60f, -20f);
            const float Flatten = 0.8f, Anchor = -300f, From = 20f, To = 260f;
            int trees = c.Planted.Tiles * 64;
            // The far band from the nearest of them to most of the way to the furthest, from an eye that is not the LOD's.
            float3 eye = view + new float3(30f, 0f, 0f);
            var    off = Enumerable.Range(0, trees).Where(k => c.Trees[k].Stands).Select(k => math.distance(chunk + c.Tiles[k / 64].Local(c.Trees[k].At), eye)).ToArray();
            float  BandFrom = off.Min(), BandTo = math.lerp(BandFrom, off.Max(), 0.9f);
            var material = new Material(AssetDatabase.LoadAssetAtPath<Shader>("Assets/Tests/EditMode/SonomaForestProbe.shader"));
            var target   = new RenderTexture(4 * trees, 1, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
            var read     = new Texture2D(4 * trees, 1, TextureFormat.RGBAFloat, false, true);
            using var records = new GraphicsBuffer(GraphicsBuffer.Target.Structured, trees, ForestTree.Stride);
            using var tiles   = new GraphicsBuffer(GraphicsBuffer.Target.Structured, c.Planted.Tiles, ForestTile.Stride);
            using var visible = new GraphicsBuffer(GraphicsBuffer.Target.Structured, c.Planted.Tiles, 4);
            using var chunks  = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 78, 16);
            try
            {
                Assert.IsFalse(ShaderUtil.ShaderHasError(material.shader), "the probe shader has an error");
                records.SetData(c.Trees, 0, 0, trees); tiles.SetData(c.Tiles, 0, 0, c.Planted.Tiles);
                visible.SetData(Enumerable.Range(0, c.Planted.Tiles).Select(i => (uint)i | Part << 16).ToArray());
                var where = new Vector4[78]; where[77] = new Vector4(chunk.x, chunk.y, chunk.z, node.Depth); chunks.SetData(where);
                material.SetBuffer("_ForestTrees", records); material.SetBuffer("_ForestTiles", tiles);
                material.SetBuffer("_ForestVisible", visible); material.SetBuffer("_ForestChunks", chunks);
                var ranges = new Vector4[32]; ranges[node.Depth] = new Vector4(From, To, 0f, 0f);
                material.SetVectorArray("_SonomaMorphRanges", ranges);
                material.SetVector("_SonomaForestParams", new Vector4(0.7f, BandFrom, 1f / (BandTo - BandFrom), 0.4f));
                material.SetVector("_SonomaForestEye", (Vector3)eye);
                material.SetVector("_ForestLods", Vector4.one * 1e9f);
                material.SetVector("_SonomaViewPosition", (Vector3)view); material.SetVector("_SonomaLodVertical", new Vector4(Flatten, Anchor, 0f, 0f));
                void Draw()
                {
                    var before = RenderTexture.active;
                    using (var commands = new UnityEngine.Rendering.CommandBuffer())
                    {
                        commands.SetRenderTarget(target);
                        commands.DrawProcedural(Matrix4x4.identity, material, 0, MeshTopology.Triangles, 3);
                        Graphics.ExecuteCommandBuffer(commands);
                    }
                    RenderTexture.active = target;
                    read.ReadPixels(new Rect(0, 0, 4 * trees, 1), 0, 0);
                    RenderTexture.active = before;
                }
                Draw();

                int stood = 0, away = 0, shrinking = 0, gone = 0; float worst = 0f, least = 1f, most = 0f;
                for (int k = 0; k < trees; k++)
                {
                    var r = c.Trees[k]; var t = c.Tiles[k / 64];
                    float4 Out(int o) => (Vector4)read.GetPixel(4 * k + o, 0);
                    bool stands = r.Stands && (Part >> r.Region & 1u) != 0u;
                    float standing = 1f;
                    if (stands)
                    {
                        float3 foot = chunk + t.Local(r.At);
                        float  half = math.saturate((math.distance(foot - t.Up * (Flatten * (t.Elevation + r.At.z - Anchor)), view) - From) / (To - From));
                        float  band = math.saturate((math.distance(foot + t.Up * (half * r.Rise), eye) - BandFrom) / (BandTo - BandFrom));
                        standing = Standing(math.frac((r.Look & 255u) * 0.61803399f), band);
                        if (standing > 0f && standing < 1f) shrinking++; else if (standing == 0f) gone++;
                        stands = standing > 0f;
                    }
                    Assert.AreEqual(stands ? 1f : 0f, Out(0).w, $"tree {k}");
                    if (r.Stands && (Part >> r.Region & 1u) == 0u) away++;
                    if (!stands) continue;
                    float3 fine = chunk + t.Local(r.At), flat = fine - t.Up * (Flatten * (t.Elevation + r.At.z - Anchor));
                    float  m    = math.saturate((math.distance(flat, view) - From) / (To - From));
                    least = math.min(least, m); most = math.max(most, m);
                    math.sincos(r.Turn * 2f * math.PI, out float s, out float cos);
                    worst = math.max(worst, math.distance(Out(0).xyz, fine + t.Up * (m * r.Rise)));
                    Assert.Less(math.distance(Out(1).xyz, t.East * cos + t.North * s), 1e-4f);
                    Assert.Less(math.distance(math.cross(t.Up, Out(2).xyz), Out(1).xyz), 1e-4f, "a tree is mirrored");
                    Assert.AreEqual(r.Size * standing, Out(1).w, 2e-3f); Assert.Less(math.cmax(math.abs(r.Tint - Out(3).xyz)), 1e-4f);
                    stood++;
                }
                TestContext.WriteLine($"{stood} trees within {worst * 1000f:F2} mm of their records, morphed {least:F2} to {most:F2}; {away} left to others; {shrinking} shrinking, {gone} gone");
                Assert.Less(worst, 1e-3f); Assert.Greater(stood, 10); Assert.Greater(away, 5); Assert.Greater(shrinking, 3); Assert.Greater(gone, 3);
                Assert.Greater(most, 0.05f, "nothing morphed"); Assert.Less(least, 0.95f, "everything is at its parent's");

                // From just over the chunk and with no far band, four changes of level across it: each tree that
                // stood stands at one level, its own, which near a change is not its neighbours'; and as wide as
                // that level is from there.
                eye = chunk + c.Tiles[0].Local(c.Trees.First(r => r.Stands).At) + 15f * c.Tiles[0].Up;
                material.SetVector("_SonomaForestEye", (Vector3)eye);
                material.SetVector("_SonomaForestParams", new Vector4(0.7f, 1e9f, 1f, 0.4f));
                Draw();
                var first = Enumerable.Range(0, trees).Select(k => (Vector4)read.GetPixel(4 * k, 0)).ToArray();
                var near  = first.Where(f => f.w > 0.5f).Select(f => math.distance(((float4)f).xyz, eye)).OrderBy(d => d).ToArray();
                var lods  = new float4(near[near.Length / 5], near[2 * near.Length / 5], near[3 * near.Length / 5], near[4 * near.Length / 5]);
                var widen = new float4(0.1f, -0.2f, 0.3f, 0.4f);
                material.SetVector("_ForestLods", lods); material.SetVector("_ForestWiden", widen);
                var drawnAt = new int[trees]; var at = new int[5]; int early = 0;
                for (int l = 0; l < 5; l++)
                {
                    material.SetFloat("_ProbeLevel", l);
                    Draw();
                    for (int k = 0; k < trees; k++)
                    {
                        if (read.GetPixel(4 * k, 0).a < 0.5f) continue;
                        drawnAt[k]++; at[l]++;
                        Assert.AreEqual(1f, first[k].w, "a change of level stood a tree up");
                        float3 to = eye - ((float4)first[k]).xyz; float far = math.length(to), own = math.frac((c.Trees[k].Look & 255u) * 0.75487767f);
                        Assert.That(l, Is.InRange(LevelOf(far - 1e-3f, own, lods), LevelOf(far + 1e-3f, own, lods)), $"tree {k}, {far} m off");
                        if (l > LevelOf(far, 0f, lods)) early++;
                        float sine = math.dot(to, c.Tiles[k / 64].Up) / far;
                        Assert.AreEqual(1f + (l > 0 ? widen[l - 1] : 0f) * sine * sine, read.GetPixel(4 * k + 2, 0).a, 1e-4f);
                    }
                }
                for (int k = 0; k < trees; k++) Assert.AreEqual(first[k].w > 0.5f ? 1 : 0, drawnAt[k], $"tree {k} is drawn at {drawnAt[k]} levels");
                TestContext.WriteLine($"at each level {string.Join(", ", at)}, {early} of them ahead of the rest");
                Assert.Greater(at.Min(), 0); Assert.Greater(early, 3);
            }
            finally { UnityEngine.Object.DestroyImmediate(material); UnityEngine.Object.DestroyImmediate(target); UnityEngine.Object.DestroyImmediate(read); }
        }

        // SonomaForestStanding.
        internal static float Standing(float own, float band) => math.saturate((0.65f * own + 0.35f - band) / 0.35f);

        // Every pass places the trees through the one function, which takes the ground's own morph factor, and
        // every variant compiles without a warning of ours.
        [Test]
        public void EveryPassPlacesTreesTheSameWay()
        {
            string source = ShaderSource.Load("SonomaForest.shader"), raw = ShaderSource.Raw("SonomaForest.shader");
            StringAssert.Contains("SonomaMorphFactorAt(fine, t.up, t.elevation + height, chunk.w)", source);
            StringAssert.DoesNotContain("float SonomaMorphFactorAt(", raw, "a copy of the morph would drift from the ground's");
            Assert.AreEqual(1, System.Text.RegularExpressions.Regex.Matches(raw, @"= SonomaPlaceTree\(").Count);
            Assert.AreEqual(5, System.Text.RegularExpressions.Regex.Matches(raw, @"\bStand\(").Count, "a pass does not place its trees");

            var sub = ShaderUtil.GetShaderData(Shader.Find("Sonoma/Forest")).GetSubshader(0);
            CollectionAssert.AreEqual(new[] { "ForwardLit", "ShadowCaster", "DepthOnly", "DepthNormals" },
                                      Enumerable.Range(0, sub.PassCount).Select(p => sub.GetPass(p).Name).ToArray());
            for (int p = 0; p < sub.PassCount; p++)
            {
                var pass = sub.GetPass(p);
                foreach (string shadows in pass.Name == "ForwardLit" ? new[] { null, "_MAIN_LIGHT_SHADOWS_CASCADE" } : new string[] { null })
                foreach (var stage in new[] { UnityEditor.Rendering.ShaderType.Vertex, UnityEditor.Rendering.ShaderType.Fragment })
                {
                    var info = pass.CompileVariant(stage, shadows == null ? new string[0] : new[] { shadows },
                                                   UnityEditor.Rendering.ShaderCompilerPlatform.D3D, BuildTarget.StandaloneWindows64);
                    foreach (var msg in info.Messages)
                        Assert.IsFalse(msg.severity == UnityEditor.Rendering.ShaderCompilerMessageSeverity.Error || msg.file != null && msg.file.Contains("Sonoma"),
                                       $"{pass.Name} {stage} [{shadows}]: {msg.message} ({msg.file}:{msg.line})");
                    Assert.IsTrue(info.Success, $"{pass.Name} {stage} [{shadows}] did not compile");
                }
            }
        }

        // A chunk drawn before its trees have landed has its share of its parent's drawn for it: the same trees
        // it will have itself, each once. Without that the split bares the ground. And nothing is left of the
        // parent's once the children's are there, nor of any when the chunks have gone.
        [Test]
        public void ASplitNeverBaresTheGround()
        {
            using var w = new ScatterJobTests.World(null, _ => { });
            var scatter = w.Root.Scatter; var forest = scatter.Forest;
            double wood = w.Woodland();
            w.Stand(wood, 120.0);
            w.Settle();
            Assert.AreEqual(0, forest.HeldCount);

            scatter.PauseLanding = true;
            w.Stand(wood, 60.0);
            var stats = new TerrainStats();
            for (int i = 0, quiet = 0; i < 20000 && quiet < 10; i++)
            {
                w.Root.RunFrame();
                w.Root.GetStats(ref stats);
                quiet = stats.Resident == stats.Wanted && stats.InFlight == 0 && stats.Queued == 0 ? quiet + 1 : 0;
            }
            (int, uint, uint) Key((NodeId carrier, int tree, ForestTree record) t) => (t.tree, t.record.Look & 0xFFFFFFu, t.record.Ground & 0xFFFFFu);
            w.Root.DrawContent();
            TestContext.WriteLine($"{scatter.PlacingCount} jobs wait, {scatter.LateChunks} chunks shown early");
            int held  = forest.HeldCount;
            var split = forest.DrawnTrees();
            forest.HoldsParents = false;
            w.Root.DrawContent();
            var bare = forest.DrawnTrees();
            Assert.AreEqual(0, forest.HeldCount);
            forest.HoldsParents = true;
            w.Root.DrawContent();
            Assert.AreEqual(split.Count, forest.DrawnTrees().Count);

            scatter.PauseLanding = false;
            scatter.CompletePlacing();
            w.Root.DrawContent();
            Assert.AreEqual(0, forest.HeldCount, "a parent's trees are drawn beside its children's");
            var landed = forest.DrawnTrees();
            TestContext.WriteLine($"{held} chunks held; {split.Count} trees drawn while waiting, {bare.Count} without, {landed.Count} once landed");
            Assert.Greater(held, 3, "nothing was waiting, so nothing was tried");
            Assert.Less(bare.Count, landed.Count - 50, "the ground was not bared without the parents, so nothing was tried");
            var left = landed.Select(Key).GroupBy(k => k).ToDictionary(k => k.Key, k => k.Count());
            foreach (var t in split)
            {
                Assert.IsTrue(left.TryGetValue(Key(t), out int n) && n > 0, "a tree is drawn that should not be, or twice");
                left[Key(t)] = n - 1;
            }
            // But for chunks newly in range, whose parents carry none.
            Assert.LessOrEqual(left.Values.Sum(), landed.Count(t => t.carrier.Depth == forest.Params.MinDepth), "the ground is bare where a chunk split");

            w.Camera.transform.position = (float3)(w.Out * 60000.0 - WorldOriginSystem.WorldOrigin);
            w.Settle();
            Assert.AreEqual(0, forest.DrawnTrees().Count); Assert.AreEqual(0, forest.Resident); Assert.AreEqual(0, forest.Trees); Assert.AreEqual(0, forest.BufferUsed);
        }

        // Through the camera: trees change the picture, and the same trees whether or not they cast shadows.
        [Test]
        public void TheTreesAreDrawn()
        {
            using var w = new ScatterJobTests.World(null, _ => { });
            w.Stand(w.Woodland(), 40.0, 0.5);
            w.Settle(draw: false);
            var bare = ScatterJobTests.Picture(w, null);
            var far  = ScatterJobTests.Picture(w, -1e6f);
            var near = ScatterJobTests.Picture(w, 1e6f);
            int tree = 0, missing = 0;
            for (int i = 0; i < far.Length; i++)
            {
                if (ScatterJobTests.Distance(far[i], bare[i]) <= 8) continue;
                tree++;
                if (ScatterJobTests.Distance(near[i], bare[i]) <= 4) missing++;
            }
            TestContext.WriteLine($"{w.Root.Scatter.Forest.Trees} trees on {tree} pixels of {far.Length}; {missing} missing when all cast");
            Assert.Greater(tree, far.Length / 50, "no trees in the picture");
            Assert.Less(missing, tree / 20, "casting a shadow takes trees out of the picture");
        }

        // No room is one warning and bare chunks, and settings that cannot be used an error, with the rocks as
        // they were.
        [Test]
        public void NoRoomLeavesAChunkWithoutTrees()
        {
            ScatterJobTests.LogAssertMatch(LogType.Warning, "No room for more trees");
            using (var w = new ScatterJobTests.World(null, f => f.Capacity = 64))
            {
                w.Settle();
                var forest = w.Root.Scatter.Forest;
                Assert.Greater(forest.RefusedChunks, 1); Assert.AreEqual(64, forest.Capacity); Assert.LessOrEqual(forest.BufferPeak, 64);
                Assert.Greater(forest.Trees, 0); Assert.Greater(w.Root.Scatter.Drawn, 0);
            }
            ScatterJobTests.LogAssertMatch(LogType.Error, "No forest.*no material");
            using (var w = new ScatterJobTests.World(null, f => f.Material = null))
            {
                w.Settle();
                Assert.IsNull(w.Root.Scatter.Forest); Assert.Greater(w.Root.Scatter.Drawn, 0);
            }
        }

        // The stress scenes and their sandbox share one forest, the white pines, at the depths and ranges the plan gives (E2),
        // whose levels change inside the range. SampleScene has none.
        [Test]
        public void TheStressScenesHaveTheirForest()
        {
            var forest = AssetDatabase.LoadAssetAtPath<ForestSettings>("Assets/Settings/ForestBoreal.asset");
            foreach (string scene in new[] { "Earth", "SmallPlanet", "Ringworld", "NarrowRing", "Terrarium", "Sandbox" })
                Assert.AreSame(forest, AssetDatabase.LoadAssetAtPath<MacroLayerSettings>($"Assets/Settings/{scene}Macro.asset").Forest, scene);
            Assert.IsNull(AssetDatabase.LoadAssetAtPath<TerrainSettings>("Assets/Settings/TerrainSettings.asset").Macro, "SampleScene has a macro layer");
            ForestMesh.Check(forest);
            Assert.AreEqual("Sonoma/Forest", forest.Material.shader.name);

            var scatter = AssetDatabase.LoadAssetAtPath<ScatterSettings>("Assets/Settings/Scatter.asset");
            var expect  = new Dictionary<string, (int depth, float range)>
            {
                ["EarthStress"] = (18, 1270f), ["SmallPlanetStress"] = (16, 1270f), ["RingworldStress"] = (15, 1279f),
                ["NarrowRingStress"] = (12, 1553f), ["TerrariumStress"] = (8, 1005f),
            };
            foreach (var m in MacroTests.StressMacros)
            {
                var hp      = MacroTests.SceneParams(m, MacroTests.RoughParams(m.Scene));
                var lod     = LodMath.Create(m.Surface, AssetDatabase.LoadAssetAtPath<TerrainSettings>(m.Settings), hp);
                var mp      = MacroParams.Create(m.Surface, hp, m.Config);
                var lattice = ScatterLattice.Create(hp, mp.Cover, m.MaxDepth, scatter.ToConfig());
                var biomes  = AssetDatabase.LoadAssetAtPath<MacroLayerSettings>("Assets/Settings/EarthMacro.asset").Biomes;
                var p       = ForestParams.Create(forest.ToConfig(), m.Surface, SurfaceMath.BuildRoots(m.Surface)[0], hp, lattice, m.MaxDepth, lod.SplitDistance,
                                                  Array.ConvertAll(biomes, b => b.ToTrees()), 3.1f, 12f);
                TestContext.WriteLine($"{m.Scene}: tiles at depth {p.TileDepth}, trees to {p.Range:F0} m, {p.CellArea:F1} m2 a cell");
                Assert.AreEqual(expect[m.Scene].depth, p.TileDepth, m.Scene); Assert.AreEqual(expect[m.Scene].range, p.Range, 1f, m.Scene);
                Assert.AreEqual(2, p.TileDepth - p.MinDepth); Assert.LessOrEqual(p.TileDepth, m.MaxDepth);
            }
        }

        // -- Placing ---------------------------------------------------------

        // A stress scene's own ground, with every biome wooded so that there is something to see wherever it
        // is looked for, and boulders large enough that no tree may stand in one.
        sealed class Ground : IDisposable
        {
            public readonly MacroTests.SceneMacro Scene;
            public readonly HeightParams Params;
            public readonly MacroMaps    Maps;
            public readonly RootQuad[]   Roots;
            public readonly ScatterLattice Lattice;
            public readonly ForestParams Forest;
            public readonly ScatterLayer[] Layers;

            public Ground(string scene, float density = 0.7f)
            {
                Scene  = MacroTests.For(scene);
                Params = MacroTests.SceneParams(Scene, MacroTests.RoughParams(scene));
                var config = Scene.Config;
                config.Biomes = Array.ConvertAll(config.Biomes, b => { b.Cover.x = density; b.Cover.y = 0.6f; return b; });
                var mp  = MacroParams.Create(Scene.Surface, Params, config);
                Roots   = SurfaceMath.BuildRoots(Scene.Surface);
                Maps    = MacroMaps.Build(Scene.Surface, Roots, mp, ContinentParams.Create(Scene.Surface, mp, config), Params, default);
                Lattice = ScatterLattice.Create(Params, mp.Cover, Scene.MaxDepth, ScatterTests.Ground);
                double s0 = Params.S0;
                Forest  = ForestParams.Create(ForestTests.Config, Scene.Surface, Roots[0], Params, Lattice, Scene.MaxDepth, d => 4.0 * s0 / (1L << d),
                                              config.Biomes.Select((_, i) => new ForestBiome { Tint = 0.5f + 0.1f * i, Size = 0.7f + 0.05f * i }).ToArray(), 3.07f, 11.9f);
                var boulders = ScatterTests.Config(30.0); boulders.SizeMin = 6f; boulders.SizeMax = 14f;
                var stones   = ScatterTests.Config(12.0); stones.GroupReach = 0.2f;     // inside what buries them: Needs has to reach further
                Layers = new[] { ScatterLayer.Create(boulders, s0, Scene.MaxDepth, _ => 0.0, Params.Seed, 4),
                                 ScatterLayer.Create(stones,   s0, Scene.MaxDepth, _ => 0.0, Params.Seed, 4, 0) };
                for (int l = 0; l < 2; l++) { Layers[l].MinDepth = 0; Layers[l].Chance *= 3.0; }
            }

            public ScatterJobTests.Chunk Place(NodeId node, ForestParams? forest = null) =>
                ScatterJobTests.PlaceOn(Scene.Surface, Roots, Params, Maps, Lattice, Layers, node, forest ?? Forest);

            public SurfaceSite Site(int quad, double u, double v) =>
                SurfaceSite.At(new MacroMapReader(Maps.Texels, Maps.Drainage), Maps.Params, Params, quad, u, v, SurfaceMath.SurfacePoint(Scene.Surface, Roots[quad], u, v),
                               Scene.MaxDepth, Params.MaxOctave(Scene.MaxDepth), false);

            // A node of this depth with trees on it, or by the sea; every other one at a root quad's edge, and
            // some of those in its corner.
            public NodeId Find(ref Unity.Mathematics.Random rng, int depth, int k, bool shore)
            {
                int span = 1 << depth;
                for (int tries = 0; tries < 200000; tries++)
                {
                    int x = rng.NextInt(0, span), y = rng.NextInt(0, span);
                    if (k % 4 == 1 || k % 4 == 3) x = rng.NextInt(0, 2) * (span - 1);
                    if (k % 8 == 3) y = rng.NextInt(0, 2) * (span - 1);
                    var node = new NodeId(rng.NextInt(0, Roots.Length), depth, x, y);
                    var s = Site(node.Quad, 0.5 * (node.UMin + node.UMax), 0.5 * (node.VMin + node.VMax));
                    double above = s.Height - Maps.Params.Cover.SeaLevel;
                    if (shore ? math.abs(above - 6.0) < 4.0 : s.Cover.x > 0.2f) return node;
                }
                throw new InvalidOperationException("nowhere to look at");
            }

            public void Dispose() => Maps.Dispose();
        }

        // A tree as it stands, from its record and its tile's.
        struct Tree { public double3 Fine, Coarse; public int Mesh; public ForestTree Record; }

        static List<Tree> TreesOf(in ScatterJobTests.Chunk c)
        {
            var all = new List<Tree>();
            for (int i = 0; i < c.Planted.Tiles * ForestTile.Trees; i++)
            {
                var r = c.Trees[i];
                if (!r.Stands) continue;
                var t = c.Tiles[i / ForestTile.Trees];
                all.Add(new Tree { Fine = c.Anchor + t.Local(r.At), Coarse = c.Anchor + t.Local(r.At + new float3(0f, 0f, r.Rise)), Mesh = i % ForestTile.Trees, Record = r });
            }
            Assert.AreEqual(c.Planted.Trees, all.Count);
            return all;
        }

        // A chunk and its four children carry the same trees, each once, whether a chunk holds sixteen tiles or
        // a quarter of one, at root quads' edges and by the sea, with boulders on this chunk and the next. A
        // child fully morphed has each where its parent has it, and in the parent's sixteenths that it covers.
        [Test]
        public void TheSameTreesStandWhicheverChunkCarriesThem([Values("EarthStress", "RingworldStress", "TerrariumStress")] string scene)
        {
            using var g = new Ground(scene);
            var f   = g.Forest;
            var rng = new Unity.Mathematics.Random(0xF0E5u);
            int trees = 0, cleared = 0; double furthest = 0.0;
            for (int k = 0; k < 24; k++)
            {
                int depth  = math.min(f.MinDepth + k % 3, g.Scene.MaxDepth - 1);
                bool shore = k % 6 == 5;            // looked for anywhere: a quad's edge has too few beaches
                var node   = g.Find(ref rng, depth, shore ? 0 : k, shore);
                var parent = g.Place(node);
                var left   = TreesOf(parent).ToLookup(t => (t.Mesh, t.Record.Look & 0xFFFFFFu, t.Record.Ground & 0xFFFFFu)).ToDictionary(t => t.Key, t => t.ToList());
                int standing = left.Sum(t => t.Value.Count);
                cleared += TreesOf(g.Place(node, Without(f))).Count - standing;
                for (int c = 0; c < 4; c++)
                {
                    var  child   = node.Child(c);
                    uint covered = ForestPlacement.RegionsUnder(child, node);
                    foreach (var t in TreesOf(g.Place(child)))
                    {
                        Assert.IsTrue(left.TryGetValue((t.Mesh, t.Record.Look & 0xFFFFFFu, t.Record.Ground & 0xFFFFFu), out var same), $"{node}'s child {c} has a tree its parent has not");
                        int at = 0;
                        for (int i = 1; i < same.Count; i++) if (math.distance(same[i].Fine, t.Coarse) < math.distance(same[at].Fine, t.Coarse)) at = i;
                        Assert.Greater(same.Count, 0, $"{node}'s child {c} has a tree twice");
                        furthest = math.max(furthest, math.distance(same[at].Fine, t.Coarse));
                        Assert.AreNotEqual(0u, covered & 1u << same[at].Record.Region, "a tree is outside its own child's share of the parent");
                        same.RemoveAt(at);
                        trees++; standing--;
                    }
                }
                Assert.AreEqual(0, standing, $"{node} has trees none of its children has");
            }
            TestContext.WriteLine($"{scene}: {trees} trees, {cleared} fewer for boulders; furthest between child and parent {furthest * 1000.0:F2} mm");
            Assert.Greater(trees, 1000); Assert.Greater(cleared, 20, "no boulder stood in a tree's way");
            // Both records step by 2 mm, along and up, on ground that may be steep.
            Assert.Less(furthest, 0.01, "a fully morphed child stands its trees elsewhere than its parent");
        }

        static ForestParams Without(ForestParams f) { f.ClearOf = 1e9f; return f; }

        // No tree on the beach or in the sea by the ground it stands on, none past the treeline or on a cliff,
        // none in a boulder.
        [Test]
        public void NoTreeStandsWhereNoneShould()
        {
            using var g = new Ground("EarthStress");
            var cover = g.Maps.Params.Cover;
            var rng   = new Unity.Mathematics.Random(0xBEACu);
            int trees = 0, low = 0, beach = 0, boulders = 0;
            for (int k = 0; k < 24; k++)
            {
                var node = g.Find(ref rng, g.Forest.MinDepth + k % 3, 0, k % 4 != 0);
                var c    = g.Place(node);
                foreach (var t in TreesOf(c))
                {
                    SurfaceMath.Locate(g.Scene.Surface, t.Fine, out int quad, out double u, out double v);
                    Assert.AreEqual(node.Quad, quad);
                    var    s     = g.Site(quad, u, v);
                    double above = s.Height - cover.SeaLevel;
                    Assert.Greater(above, cover.ForestShoreClear - 0.01, "a tree on the beach");
                    if (above < cover.ForestShoreFull) low++;
                    // Away from the sea the lattice says, and its points are 40 m apart.
                    Assert.Greater(s.Temperature, cover.TreelineCold - 0.5f, "a tree past the treeline");
                    trees++;
                    foreach (var b in c.Things)
                        if (b.Layer == 0) Assert.Greater(math.distance(c.Anchor + (double3)b.Fine, t.Fine), 0.34 * b.Size, "a tree in a boulder");
                }
                boulders += c.Things.Count(b => b.Layer == 0);
                for (int i = 0; i < 64; i++)
                {
                    double h = g.Site(node.Quad, math.lerp(node.UMin, node.UMax, rng.NextDouble()), math.lerp(node.VMin, node.VMax, rng.NextDouble())).Height - cover.SeaLevel;
                    if (h > 0.0 && h < cover.ForestShoreClear) beach++;
                }
            }
            TestContext.WriteLine($"{trees} trees, {low} of them thinned by the shore, {boulders} boulders, beach at {beach} of {24 * 64} places");
            Assert.Greater(trees, 1000); Assert.Greater(low, 100); Assert.Greater(beach, 100, "no beach was tried"); Assert.Greater(boulders, 50);
        }

        // Each stands on the triangles its chunk draws and, its rise added, on the parent's, through the record,
        // and inside the spheres it is culled by.
        [Test]
        public void TreesStandOnTheDrawnMesh([Values("EarthStress", "TerrariumStress")] string scene)
        {
            using var g = new Ground(scene);
            var   rng   = new Unity.Mathematics.Random(0x6D5u);
            float worst = 0f;
            for (int k = 0; k < 4; k++)
            {
                int depth = math.min(g.Forest.MinDepth + k, g.Scene.MaxDepth);
                var node  = g.Find(ref rng, depth, 0, false);
                var c     = g.Place(node);
                var mesh  = ChunkJobRunner.Build(g.Scene.Surface, g.Roots, g.Params, node, g.Maps);
                Assert.Greater(c.Planted.Trees, 0);
                for (int i = 0; i < c.Planted.Tiles; i++)
                {
                    var tile = c.Tiles[i]; var cull = c.TileCull[i];
                    Assert.AreEqual(77u, tile.Slot);
                    Assert.AreEqual(1f, math.length(tile.East), 1e-4f); Assert.AreEqual(0f, math.dot(tile.East, tile.Up), 1e-4f);
                    Assert.Greater(math.dot(math.cross(tile.North, tile.East), tile.Up), 0.999f, "a tile's trees are mirrored");
                    Assert.LessOrEqual(math.distance(cull.Centre, c.Planted.Centre) + cull.Radius, c.Planted.Radius * 1.75f);
                    uint regions = 0u;
                    foreach (var t in Enumerable.Range(i * 64, 64).Select(n => c.Trees[n]).Where(t => t.Stands))
                    {
                        regions |= 1u << t.Region;
                        float3 fine = tile.Local(t.At), coarse = tile.Local(t.At + new float3(0f, 0f, t.Rise));
                        worst = math.max(worst, math.max(ScatterJobTests.OffMesh(mesh, fine, false), ScatterJobTests.OffMesh(mesh, coarse, true)));
                        foreach (var at in new[] { fine, coarse })
                        {
                            Assert.LessOrEqual(math.distance(at, cull.Centre), cull.Radius);
                            Assert.LessOrEqual(math.distance(at + tile.Up * 11.9f * t.Size + tile.East * 3f * t.Size, cull.Centre), cull.Radius * 1.001f + 0.01f, "a crown sticks out of its tile's sphere");
                        }
                    }
                    Assert.AreEqual(regions, cull.Regions);
                }
            }
            TestContext.WriteLine($"{scene}: furthest off the ground {worst * 1000f:F1} mm");
            Assert.Less(worst, 0.01f, "off the drawn ground");
        }

        // The biomes' tint and size, by the ground's own climate, reach the record; and what trees cost to place.
        [Test]
        public void TreesTakeTheirBiomesLook()
        {
            using var g = new Ground("EarthStress");
            var rng = new Unity.Mathematics.Random(0x100Cu);
            var f   = g.Forest; f.Vary = 0f; f.SizeMin = f.SizeMax = 1f;
            var ms  = new double[4]; var most = new double[4]; var trees = new int[4]; var rocks = new double[4];
            var ratio = Unity.Profiling.LowLevel.Unsafe.ProfilerUnsafeUtility.TimestampToNanosecondsConversionRatio;
            double Ms(long ticks) => ticks * (double)ratio.Numerator / ratio.Denominator * 1e-6;
            float2 seen = new float2(9f, 0f);
            for (int k = 0; k < 40; k++)
            {
                int at = k % 4;
                var c  = g.Place(g.Find(ref rng, f.MinDepth + at, 0, false), f);
                ms[at] += Ms(c.Planted.Ticks) / 10.0; rocks[at] += Ms(c.Placed.Ticks) / 10.0; trees[at] += c.Planted.Trees / 10; most[at] = math.max(most[at], Ms(c.Planted.Ticks));
                foreach (var t in TreesOf(c).Take(20))
                {
                    SurfaceMath.Locate(g.Scene.Surface, t.Fine, out int quad, out double u, out double v);
                    var s = g.Site(quad, u, v);
                    double tint = s.Weights.Blend(f.TintR), size = s.Weights.Blend(f.Size);
                    // The lattice's climate and not the point's own, so near and not the same.
                    Assert.AreEqual(tint, t.Record.Tint.x, 0.06); Assert.AreEqual(size, t.Record.Size, 0.04);
                    seen = new float2(math.min(seen.x, (float)size), math.max(seen.y, (float)size));
                }
            }
            for (int d = 0; d < 4; d++) TestContext.WriteLine($"depth {f.MinDepth + d}: {trees[d]} trees in {ms[d]:F3} ms, {most[d]:F3} at most; the rocks {rocks[d]:F3}");
            Assert.Greater(seen.y - seen.x, 0.1f, "one biome is all that was tried");
        }
    }
}
