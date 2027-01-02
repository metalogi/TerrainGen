using System;
using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using Sonoma.Systems.Configuration;

namespace Sonoma.Core.Content
{
    // The generator's tile, taken apart into its 64 trees (Docs/M7_Content_Plan.md, M7e). Its first UV is the
    // tree's base in the tile, (x, z), and its second (the tree's number, +-(1 + the height up the tree)).
    public static class ForestMesh
    {
        public const int MaxLevels = 5;
        public const int CushionLevels = 2;      // the finest levels, whose foliage is cushions, where there are needles to put on them

        // Throws, naming the settings, what cannot be drawn.
        public static void Check(ForestSettings s)
        {
            int n = s.Levels?.Length ?? 0;
            if (s.Material == null) throw new ArgumentException($"ForestSettings '{s.name}' has no material.");
            if (n < 1 || n > MaxLevels || (s.LodDistances?.Length ?? 0) < n - 1)
                throw new ArgumentException($"ForestSettings '{s.name}' needs one to {MaxLevels} levels, and a LodDistance between each.");
            for (int l = 1; l < n - 1; l++)
                if (!(s.LodDistances[l] > s.LodDistances[l - 1])) throw new ArgumentException($"ForestSettings '{s.name}': the LodDistances must grow.");
            if (s.Canopy == null || !s.Canopy.IsWhole || s.Canopy.Widen.Length != n)
                throw new ArgumentException($"ForestSettings '{s.name}' has no canopy table: run Tools > Sonoma > Bake Forest Canopy.");
            foreach (var m in s.Levels)
                if (m == null || !m.isReadable || m.normals.Length != m.vertexCount || m.colors.Length != m.vertexCount ||
                    m.uv.Length != m.vertexCount || m.uv2.Length != m.vertexCount)
                    throw new ArgumentException($"ForestSettings '{s.name}': a level is missing, unreadable, or without normals, colours or its two UVs.");
        }

        // Every level's, as the canopy's bake takes them.
        public static void Corners(Mesh[] levels, out ForestCorner[][] corners, out int[][] first)
        {
            corners = new ForestCorner[levels.Length][];
            first   = new int[levels.Length][];
            for (int l = 0; l < levels.Length; l++) Corners(levels[l], out corners[l], out first[l]);
        }

        // A level's triangles, tree by tree, each vertex about its tree's base.
        public static void Corners(Mesh level, out ForestCorner[] corners, out int[] first)
        {
            Vector3[] v = level.vertices;
            Vector2[] at = level.uv, id = level.uv2;
            int[]     t = level.triangles;
            first = new int[ForestTile.Trees + 1];
            for (int i = 0; i < t.Length; i++) first[TreeOf(id[t[i]]) + 1]++;
            for (int k = 0; k < ForestTile.Trees; k++) first[k + 1] += first[k];
            var next = (int[])first.Clone();
            corners = new ForestCorner[t.Length];
            for (int i = 0; i < t.Length; i++)
            {
                int k = t[i];
                corners[next[TreeOf(id[k])]++] = new ForestCorner { Position = About(v[k], at[k]), Height = HeightOf(id[k]) };
            }
        }

        // The furthest any vertex of any level is from its tree's base, along the ground and then up or down, at
        // its widest (ForestCanopyTable.Widen).
        public static float2 Extent(Mesh[] levels, float[] widen)
        {
            float2 most = 0f;
            for (int l = 0; l < levels.Length; l++)
            {
                var v = levels[l].vertices; var at = levels[l].uv;
                for (int i = 0; i < v.Length; i++)
                {
                    float3 p = About(v[i], at[i]);
                    most = math.max(most, new float2(math.length(p.xz) * (1f + math.max(widen[l], 0f)), math.abs(p.y)));
                }
            }
            return most;
        }

        // What the crowns of a level look like from above, for the ground past the trees: their colour at
        // even steps up a tree, foot to top, and how far up their sides face, both by the area seen from
        // overhead, where the level is widened by so much. Below the lowest that is seen the colour is that one's.
        public static float Crown(Mesh level, float widen, Vector4[] byHeight)
        {
            const int Fine = 6;
            Vector3[] v = level.vertices;
            Vector2[] id = level.uv2;
            Color[]   c = level.colors;
            int[]     t = level.triangles;
            float up = 0f, seen = 0f;
            var sum = new float4[byHeight.Length];
            for (int i = 0; i < t.Length; i += 3)
            {
                float3 wide = new float3(1f + widen, 1f, 1f + widen);
                float3 n = math.cross(wide * (float3)(v[t[i + 1]] - v[t[i]]), wide * (float3)(v[t[i + 2]] - v[t[i]]));
                if (!(n.y > 0f)) continue;
                up   += n.y * n.y / math.length(n);
                seen += n.y;
                for (int a = 0; a < Fine; a++)
                for (int b = 0; a + b < Fine; b++)
                {
                    float3 w  = new float3(a + 1f / 3f, b + 1f / 3f, Fine - a - b - 2f / 3f) / Fine;
                    float  at = (w.x * HeightOf(id[t[i]]) + w.y * HeightOf(id[t[i + 1]]) + w.z * HeightOf(id[t[i + 2]])) * (sum.Length - 1);
                    float4 colour = (Vector4)(c[t[i]] * w.x + c[t[i + 1]] * w.y + c[t[i + 2]] * w.z);
                    colour.w = 1f;
                    int k = math.min((int)at, sum.Length - 2);
                    sum[k]     += n.y * (1f - (at - k)) * colour;
                    sum[k + 1] += n.y * (at - k) * colour;
                }
            }
            int first = 0;
            while (first < sum.Length - 1 && !(sum[first].w > 1e-4f * seen)) first++;
            for (int k = 0; k < sum.Length; k++)
            {
                // A step with nothing at it has the one's below.
                if (k > first && !(sum[k].w > 1e-4f * seen)) sum[k] = sum[k - 1];
                byHeight[k] = sum[math.max(k, first)] / sum[math.max(k, first)].w;
            }
            return seen > 0f ? up / seen : 1f;
        }

        // Every level in one mesh, so that one call draws them all, with each vertex about its tree's base and
        // (tree + 64 x level, height) in the first UV. The arguments are twice over: the levels of the tiles
        // that cast shadows, then the same of those that do not.
        //
        // needled, where not null, gives the cushions of the first levels (ForestNeedles.Measure), and then each of their
        // vertices has the middle of its own in the second UV.
        public static Mesh Combine(Mesh[] levels, out GraphicsBuffer.IndirectDrawIndexedArgs[] args, (ForestTuft[] tufts, int[] tuftOf)[] needled = null)
        {
            var cushions  = new List<Vector4>();
            var positions = new List<Vector3>();
            var normals   = new List<Vector3>();
            var colors    = new List<Color>();
            var trees     = new List<Vector2>();
            var indices   = new List<int>();
            args = new GraphicsBuffer.IndirectDrawIndexedArgs[2 * levels.Length];
            for (int l = 0; l < levels.Length; l++)
            {
                var m = levels[l];
                int first = positions.Count, from = indices.Count;
                var v = m.vertices; var at = m.uv; var id = m.uv2;
                for (int i = 0; i < v.Length; i++)
                {
                    positions.Add(About(v[i], at[i]));
                    trees.Add(new Vector2(TreeOf(id[i]) + ForestTile.Trees * l, HeightOf(id[i])));
                }
                for (int i = 0; needled != null && i < v.Length; i++)
                {
                    int tuft = l < needled.Length ? needled[l].tuftOf[i] : -1;
                    cushions.Add(tuft < 0 ? Vector4.zero : (Vector4)new float4(needled[l].tufts[tuft].At, 1f));
                }
                normals.AddRange(m.normals);
                colors.AddRange(m.colors);
                foreach (int i in m.triangles) indices.Add(first + i);
                args[l] = args[l + levels.Length] = new GraphicsBuffer.IndirectDrawIndexedArgs
                    { indexCountPerInstance = (uint)(indices.Count - from), startIndex = (uint)from };
            }
            var mesh = new Mesh { name = "Forest", hideFlags = HideFlags.HideAndDontSave, indexFormat = positions.Count > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16 };
            mesh.SetVertices(positions);
            mesh.SetNormals(normals);
            mesh.SetColors(colors);
            mesh.SetUVs(0, trees);
            if (needled != null) mesh.SetUVs(1, cushions);
            mesh.SetIndices(indices, MeshTopology.Triangles, 0, false);
            mesh.UploadMeshData(false);
            return mesh;
        }

        static float3 About(Vector3 v, Vector2 at) => new float3(v.x - at.x, v.y, v.z - at.y);
        static int    TreeOf(Vector2 id)   => math.clamp((int)math.round(id.x), 0, ForestTile.Trees - 1);
        static float  HeightOf(Vector2 id) => math.saturate(math.abs(id.y) - 1f);
    }
}
