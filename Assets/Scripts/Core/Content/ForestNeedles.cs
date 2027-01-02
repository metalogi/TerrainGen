using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Unity.Mathematics;
using UnityEngine;

namespace Sonoma.Core.Content
{
    // One cushion of a tile tree's foliage as SonomaNeedles.shader reads it, 32 bytes: where the sprays of needles that
    // stand for it close up are rooted, and how they lie.
    [StructLayout(LayoutKind.Sequential)]
    public struct ForestTuft
    {
        public float3 At;            // the middle of its underside, about its tree's base
        public float  Radius;        // of a disc as large as its underside
        public uint   Up, Fore;      // ScatterPlacement's packing of a normal: its own up, and away from the stem along it
        public uint   Look;          // its mean colour, the square root of linear, 8 bits each, then its tree, 8
        public uint   Tall;          // how thick it is along its up, and how far up its tree, 0..1: half floats

        public const int Stride = 32;

        public int   Tree  => (int)(Look >> 24);
        public float Thick => math.f16tof32(Tall & 0xFFFFu);
    }

    // White pine close up (Docs/M7_Content_Plan.md, M7g). A tree's foliage is closed cushions, which near the camera
    // look like one broad leaf each. So there each cushion draws in to nothing, and sprays of needles grow in its place: cards
    // with a picture of a spray on them, the same bunch of cards for every cushion of every tree.
    //
    // Nothing is baked. The cushions are found in the tile's own meshes, as the pieces that hang together.
    public static class ForestNeedles
    {
        // Cards to a bunch, by group of distance. A nearer group has all of a further one's and more, and those it has over
        // it are gone by where the further one starts, so nothing shows at the change.
        public const int Groups = 3;
        public static readonly int[]   Cards    = { 26, 16, 9 };
        public static readonly int[]   Segments = { 3, 2, 1 };
        public const float End0 = 0.25f, End1 = 0.55f;      // of the needles' reach, where the first two end
        static readonly float[] Ends = { End0, End1, 1f };
        // The cushions come back, and the last cards go, over the last this share of the reach.
        public const float Fade = 0.4f;
        public const int   WideSteps = 16;       // SONOMA_NEEDLE_STEPS
        public const float MostWide  = 1.5f;
        // How far a card reaches from its cushion's middle, in radii, at its widest.
        public const float Spread = 1.45f * MostWide;

        // The cushions of a level, tree by tree, and for each vertex the cushion it is part of, or -1 for bark.
        public static ForestTuft[] Measure(Mesh level, out int[] first, out int[] tuftOf)
        {
            Vector3[] v = level.vertices;
            Vector2[] at = level.uv, id = level.uv2;
            Color[]   c = level.colors;
            int[]     t = level.triangles;
            float3 About(int i) => new float3(v[i].x - at[i].x, v[i].y, v[i].z - at[i].y);

            // What hangs together, by the lowest of its vertices.
            var parent = new int[v.Length];
            for (int i = 0; i < parent.Length; i++) parent[i] = i;
            int Root(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
            for (int i = 0; i < t.Length; i += 3)
            {
                if (!(id[t[i]].y > 0f)) continue;
                int a = Root(t[i]), b = Root(t[i + 1]), d = Root(t[i + 2]);
                parent[a] = parent[b] = parent[d] = math.min(a, math.min(b, d));
            }
            tuftOf = new int[v.Length];
            var tree = new List<int>();
            for (int i = 0; i < v.Length; i++)
            {
                if (!(id[i].y > 0f)) { tuftOf[i] = -1; continue; }
                int r = Root(i);
                if (r == i) { tuftOf[i] = tree.Count; tree.Add(math.clamp((int)math.round(id[i].x), 0, ForestTile.Trees - 1)); }
                else tuftOf[i] = tuftOf[r];      // a root is the lowest, so it has its own already
            }

            int n = tree.Count;
            var under = new float3[n]; var low = new float4[n]; var all = new float4[n]; var colour = new float4[n]; var thick = new float[n]; var high = new float2[n];
            for (int i = 0; i < t.Length; i += 3)
            {
                int k = tuftOf[t[i]];
                if (k < 0) continue;
                float3 a = About(t[i]), b = About(t[i + 1]), d = About(t[i + 2]), area = 0.5f * math.cross(b - a, d - a);
                float  size = math.length(area);
                float4 mid  = new float4((a + b + d) / 3f, 1f) * size;
                all[k] += mid;
                if (area.y < 0f) { under[k] -= area; low[k] += mid; }
                else
                {
                    Color sum = c[t[i]] + c[t[i + 1]] + c[t[i + 2]];
                    colour[k] += new float4(sum.r, sum.g, sum.b, 3f) * size;
                }
            }
            var tufts = new ForestTuft[n];
            for (int k = 0; k < n; k++)
            {
                float  area = math.length(under[k]);
                float3 up   = area > 1e-5f ? under[k] / area : new float3(0f, 1f, 0f);
                float4 mid  = low[k].w > 1e-6f ? low[k] : all[k];
                float3 foot = mid.xyz / math.max(mid.w, 1e-6f);
                float3 away = new float3(foot.x, 0f, foot.z);
                away -= up * math.dot(away, up);
                if (!(math.lengthsq(away) > 1e-4f)) away = math.cross(up, new float3(0f, 0f, 1f));
                uint3 look = (uint3)math.round(math.sqrt(math.saturate(colour[k].xyz / math.max(colour[k].w, 1e-6f))) * 255f);
                tufts[k] = new ForestTuft
                {
                    At = foot, Radius = math.sqrt(area / math.PI), Up = ScatterPlacement.PackNormal(up), Fore = ScatterPlacement.PackNormal(math.normalize(away)),
                    Look = look.x | look.y << 8 | look.z << 16 | (uint)tree[k] << 24,
                };
                under[k] = up;
            }
            for (int i = 0; i < v.Length; i++)
            {
                int k = tuftOf[i];
                if (k < 0) continue;
                thick[k] = math.max(thick[k], math.dot(About(i) - tufts[k].At, under[k]));
                high[k] += new float2(math.saturate(id[i].y - 1f), 1f);
            }

            // Tree by tree.
            first = new int[ForestTile.Trees + 1];
            foreach (int k in tree) first[k + 1]++;
            for (int k = 0; k < ForestTile.Trees; k++) first[k + 1] += first[k];
            var next = (int[])first.Clone(); var moved = new int[n]; var sorted = new ForestTuft[n];
            for (int k = 0; k < n; k++)
            {
                tufts[k].Tall = math.f32tof16(thick[k]) | math.f32tof16(high[k].x / high[k].y) << 16;
                moved[k] = next[tree[k]]++;
                sorted[moved[k]] = tufts[k];
            }
            for (int i = 0; i < tuftOf.Length; i++) if (tuftOf[i] >= 0) tuftOf[i] = moved[tuftOf[i]];
            return sorted;
        }

        // A sphere round each tree's cushions with their needles.
        public static float4[] Balls(ForestTuft[] tufts, int[] first)
        {
            var balls = new float4[first.Length - 1];
            for (int k = 0; k < balls.Length; k++)
            {
                if (first[k] == first[k + 1]) continue;
                float3 low = float.MaxValue, high = float.MinValue;
                for (int t = first[k]; t < first[k + 1]; t++) { low = math.min(low, tufts[t].At); high = math.max(high, tufts[t].At); }
                float3 middle = 0.5f * (low + high); float radius = 0f;
                for (int t = first[k]; t < first[k + 1]; t++) radius = math.max(radius, math.distance(tufts[t].At, middle) + tufts[t].Radius * Spread);
                balls[k] = new float4(middle, radius);
            }
            return balls;
        }

        // How far off a card is gone, and over how far before that it goes, as shares of the reach. Cards go one by one,
        // but for the last group's, which go together as the cushions come back. SonomaNeedles.shader reads it from the mesh.
        public static float2 Going(int card)
        {
            int group = card >= Cards[1] ? 0 : card >= Cards[2] ? 1 : 2;
            if (group == 2) return new float2(1e4f, 1f);
            float end  = Ends[group], from = group == 0 ? 0.3f * end : Ends[group - 1];
            float gone = math.lerp(end, math.lerp(from, end, 0.4f), (card - Cards[group + 1]) / (float)(Cards[group] - Cards[group + 1]));
            return new float2(gone, 0.4f * (end - from));
        }

        public static float Keep(int card, float away) { float2 g = Going(card); return math.saturate((g.x - away) / g.y); }

        // How much wider the cards left are, by even steps of the reach, so that they hide about what all of them did.
        public static float[] Wide()
        {
            var wide = new float[WideSteps];
            for (int s = 0; s < WideSteps; s++)
            {
                float sum = 0f;
                for (int c = 0; c < Cards[0]; c++) { float k = Keep(c, s / (WideSteps - 1f)); sum += k * k; }
                wide[s] = math.min(math.pow(Cards[0] / sum, 0.36f), MostWide);
            }
            return wide;
        }

        // The bunch, its groups one after the other, about a cushion of radius 1 whose up is y and whose far side is x.
        // A vertex is from its card's root, which is in the second UV.
        public static Mesh Bunch(out GraphicsBuffer.IndirectDrawIndexedArgs[] args)
        {
            var b = new Building();
            args = new GraphicsBuffer.IndirectDrawIndexedArgs[Groups];
            for (int g = 0; g < Groups; g++)
            {
                int from = b.Order.Count;
                for (int card = 0; card < Cards[g]; card++) Card(b, card, Segments[g]);
                args[g] = new GraphicsBuffer.IndirectDrawIndexedArgs { indexCountPerInstance = (uint)(b.Order.Count - from), startIndex = (uint)from };
            }
            var mesh = new Mesh { name = "Needles", hideFlags = HideFlags.HideAndDontSave };
            mesh.SetVertices(b.Places); mesh.SetNormals(b.Normals); mesh.SetUVs(0, b.Pictures); mesh.SetUVs(1, b.Roots); mesh.SetUVs(2, b.Goings);
            mesh.SetIndices(b.Order, MeshTopology.Triangles, 0, false);
            mesh.UploadMeshData(false);
            return mesh;
        }

        sealed class Building
        {
            public readonly List<Vector3> Places = new List<Vector3>(), Normals = new List<Vector3>(), Roots = new List<Vector3>();
            public readonly List<Vector4> Pictures = new List<Vector4>();      // where in the picture, how far along the card, how light it is
            public readonly List<Vector2> Goings = new List<Vector2>();
            public readonly List<int>     Order = new List<int>();
        }

        static void Card(Building b, int card, int segments)
        {
            var    r     = Unity.Mathematics.Random.CreateFromIndex((uint)card * 7919u + 13u);
            // By the golden angle, so that the first few lie as evenly round as all of them do.
            float  turn  = card * 2.3999632f + r.NextFloat(-0.2f, 0.2f);
            int    kind  = card % 5;            // two over the cushion, two under it, and one that stands
            bool   over  = kind % 2 == 0, stands = kind == 4;
            float  pitch = stands ? r.NextFloat(0.7f, 1.1f) : over ? r.NextFloat(0.18f, 0.45f) : r.NextFloat(-0.18f, 0.08f);
            float  size  = stands ? r.NextFloat(0.75f, 0.9f) : r.NextFloat(1f, 1.2f);
            // Turned about its own length, so that no side of the bunch sees all of them edge on.
            float  twist = r.NextFloat(0.3f, 0.75f) * ((card / 2 & 1) == 0 ? 1f : -1f);
            float  bow   = r.NextFloat(0.25f, 0.5f), half = 0.4f * size;
            int    cell  = r.NextInt(4), flip = r.NextInt(2), first = b.Places.Count;
            float3 up    = new float3(0f, 1f, 0f), way = new float3(math.cos(turn), 0f, math.sin(turn));
            float3 root  = way * (stands ? 0.05f : 0.16f) + up * (stands ? 0.15f : over ? 0.16f : 0.02f);
            float3 along = way * math.cos(pitch) + up * math.sin(pitch), above = up * math.cos(pitch) - way * math.sin(pitch);
            float3 side  = math.cross(way, up) * math.cos(twist) + above * math.sin(twist);
            float3 Spine(float f) => along * (f * size) + above * (bow * size * (0.5f * (f - f * f) - 0.1f * f * f));      // an arch, over at the tip

            for (int s = 0; s <= segments; s++)
            {
                float  f    = s / (float)segments;
                float3 face = math.normalize(math.cross(side, Spine(f + 0.05f) - Spine(f - 0.05f)));
                if (face.y < 0f) face = -face;
                for (int e = 0; e < 2; e++)
                {
                    float3 p = Spine(f) + side * ((2 * e - 1) * half), from = root + p;
                    b.Places.Add(p);
                    b.Normals.Add(math.normalize(new float3(from.x, 0f, from.z) * 0.6f + up * 0.6f + face * 0.35f));
                    b.Pictures.Add(new Vector4(((flip == 0 ? e : 1 - e) + (cell & 1)) * 0.5f, (f + (cell >> 1)) * 0.5f, f, over ? 1f : 0.84f));
                    b.Roots.Add(root);
                    b.Goings.Add(Going(card));
                }
                if (s == segments) break;
                int k = first + 2 * s;
                b.Order.AddRange(new[] { k, k + 2, k + 1, k + 1, k + 2, k + 3 });
            }
        }
    }
}
