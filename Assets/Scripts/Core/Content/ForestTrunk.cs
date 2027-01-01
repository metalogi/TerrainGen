using System;
using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;

namespace Sonoma.Core.Content
{
    // The trunk of one of a tile's trees, as something solid (Docs/M7_Content_Plan.md, M7g, H6): a cone cut off
    // below the top, about the tree's base and at its own size of one. The canopy's bake measures it from the
    // tile's finest level, and ForestCanopyTable keeps the 64.
    [Serializable]
    public struct ForestTrunk
    {
        public float   Foot, Top;            // radii at the ground and at Height, metres
        public float   Height;
        public Vector2 FootAt, TopAt;        // its middle there, (x, z): a trunk leans and curves a little

        // How far up the tree it is solid, and where it is measured: between a walker's chest and that.
        public const float Share = 0.6f, Chest = 1.3f;

        // From a tree's corners (ForestMesh.Corners), from..to. The trunk is whatever hangs together with the
        // tree's lowest corner. A line goes through its sections at chest height and at the top, so that the
        // swelling of the roots at the ankle does not make the whole of it stout.
        public static ForestTrunk Measure(ForestCorner[] corners, int from, int to)
        {
            var trunk = Trunk(corners, from, to);
            float treeTop = 0f, trunkTop = 0f;
            for (int i = from; i < to; i++) treeTop = math.max(treeTop, corners[i].Position.y);
            foreach (var p in trunk) trunkTop = math.max(trunkTop, p.y);
            float top   = math.min(Share * treeTop, 0.98f * trunkTop);
            float chest = math.min(Chest, 0.5f * top);
            if (!Section(trunk, chest, out float2 chestAt, out float chestRadius) || !Section(trunk, top, out float2 topAt, out float topRadius))
                throw new ArgumentException("ForestTrunk: a tree has no trunk to measure.");
            float down = -chest / (top - chest);
            return new ForestTrunk
            {
                Foot = math.lerp(chestRadius, topRadius, down), Top = topRadius, Height = top,
                FootAt = math.lerp(chestAt, topAt, down), TopAt = topAt,
            };
        }

        public static ForestTrunk[] Measure(ForestCorner[] corners, int[] first)
        {
            var all = new ForestTrunk[first.Length - 1];
            for (int t = 0; t < all.Length; t++) all[t] = Measure(corners, first[t], first[t + 1]);
            return all;
        }

        // The triangles that share corners, by place, with the lowest one's.
        static List<float3> Trunk(ForestCorner[] corners, int from, int to)
        {
            var ids    = new Dictionary<int3, int>();
            var parent = new List<int>();
            int Root(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
            int Id(float3 p)
            {
                var key = (int3)math.round(p * 1000f);
                if (!ids.TryGetValue(key, out int id)) { ids[key] = id = parent.Count; parent.Add(id); }
                return id;
            }
            int lowest = from;
            for (int i = from; i < to; i += 3)
            {
                int a = Root(Id(corners[i].Position));
                for (int k = 1; k < 3; k++) parent[Root(Id(corners[i + k].Position))] = a;
                for (int k = 0; k < 3; k++) if (corners[i + k].Position.y < corners[lowest].Position.y) lowest = i + k;
            }
            int foot  = Root(Id(corners[lowest].Position));
            var trunk = new List<float3>();
            for (int i = from; i < to; i += 3)
                if (Root(Id(corners[i].Position)) == foot)
                    for (int k = 0; k < 3; k++) trunk.Add(corners[i + k].Position);
            return trunk;
        }

        // The middle and mean radius of the outline that a level plane cuts.
        static bool Section(List<float3> triangles, float height, out float2 at, out float radius)
        {
            var outline = new List<(float2 a, float2 b)>();
            for (int i = 0; i < triangles.Count; i += 3)
            {
                float2 first = default; int cuts = 0;
                for (int k = 0; k < 3; k++)
                {
                    float3 a = triangles[i + k], b = triangles[i + (k + 1) % 3];
                    if (a.y < height == b.y < height) continue;
                    float2 cut = math.lerp(a.xz, b.xz, (height - a.y) / (b.y - a.y));
                    if (cuts++ == 0) first = cut; else outline.Add((first, cut));
                }
            }
            float length = 0f; at = 0f; radius = 0f;
            foreach (var (a, b) in outline) { float l = math.distance(a, b); at += l * 0.5f * (a + b); length += l; }
            if (!(length > 0f)) return false;
            at /= length;
            foreach (var (a, b) in outline) radius += math.distance(a, b) * 0.5f * (math.distance(a, at) + math.distance(b, at)) / length;
            return true;
        }
    }
}
