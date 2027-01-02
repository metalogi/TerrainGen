using System;
using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;

namespace Sonoma.Core.Content
{
    // Bark close up (Docs/M7_Content_Plan.md, M7g). The tile's stems are tubes of seven sides and its branches of three,
    // with no UVs of their own. This wraps a picture of bark round each of them and doubles their sides.
    //
    // Nothing is baked: all of it comes from the mesh, whose normals point straight out from a tube's middle.
    public static class ForestBark
    {
        public const float Tile  = 0.9f;         // metres of stem the picture is wide, and it is twice as tall
        public const float Steepest = 2f;        // the slope that fills the picture's range: SONOMA_BARK_STEEPEST
        const float Girthed = 0.5f;              // the height a stem is measured at: nearest it, every level has a ring in one place

        // A level's vertices and triangles, which these replace: the old vertices first, in their order, then new ones.
        public sealed class Skin
        {
            public Vector3[] Places, Normals;
            public Vector2[] At, Ids;
            public Color[]   Colours;
            public int[]     Triangles;
            // (across the picture, up it, PackAxis of which way is up it, -how deep the bark is); all 0 for what has none.
            public Vector4[] Barks;
        }

        // round doubles the sides.
        public static Skin Wrap(Mesh level, bool round)
        {
            var places = new List<Vector3>(level.vertices); var normals = new List<Vector3>(level.normals); var colours = new List<Color>(level.colors);
            var at = new List<Vector2>(level.uv); var ids = new List<Vector2>(level.uv2);
            int[] t = level.triangles;
            bool Bark(int i) => !(ids[i].y > 0f);
            var triangles = new List<int>(t.Length); var bark = new List<int>();
            for (int i = 0; i < t.Length; i += 3)
            {
                var to = Bark(t[i]) ? bark : triangles;
                to.Add(t[i]); to.Add(t[i + 1]); to.Add(t[i + 2]);
            }
            if (round) bark = Round(bark, places, normals, colours, at, ids);

            // Each tube by itself.
            int[] piece = ForestMesh.Pieces(places.Count, bark);
            var tubes = new Dictionary<int, List<int>>();
            foreach (int i in new HashSet<int>(bark))
            {
                if (!tubes.TryGetValue(piece[i], out var of)) tubes[piece[i]] = of = new List<int>();
                of.Add(i);
            }
            var u = new float[places.Count]; var v = new float[places.Count]; var deep = new float[places.Count]; var repeats = new float[places.Count];
            var axes = new float[places.Count]; var tip = new bool[places.Count];
            foreach (var tube in tubes.Values)
            {
                tube.Sort();
                int end = End(tube, normals);
                float3 axis = end < 0 ? new float3(0f, 1f, 0f) : math.normalize(normals[end]);
                // How thick it is, by the side of a ring: a stem's at one height, and a branch's where it is thickest.
                float girth = 0f, near = float.MaxValue, foot = float.MaxValue;
                for (int k = 0; k < tube.Count; k++)
                {
                    foot = math.min(foot, math.dot(axis, places[tube[k]]));
                    for (int j = 0; j < k; j++)
                    {
                        if (!Ring(places[tube[k]], places[tube[j]], normals[tube[k]], normals[tube[j]], out float radius)) continue;
                        float off = math.abs(places[tube[k]].y - Girthed);
                        if (end < 0 ? off < near - 1e-3f : radius > girth) { near = off; girth = radius; }
                    }
                }
                if (!(girth > 0f)) continue;         // a flat strip
                float  around = end < 0 ? math.max(1f, math.round(2f * math.PI * girth / Tile)) : 1f, wide = 2f * math.PI * girth / around;
                // By its tree, or a branch's place, so that no two start alike, and the same at every level.
                float3 seed   = end < 0 ? new float3(ids[tube[0]].x * 0.37f, ids[tube[0]].x * 0.61f, 0f) : math.frac((float3)places[end] * 1.7f);
                math.orthonormal_basis(axis, out float3 a, out _);
                if (end < 0) a = new float3(1f, 0f, 0f);
                float3 b = math.cross(a, axis);
                foreach (int i in tube)
                {
                    float3 n = normals[i];
                    tip[i]     = i == end;
                    u[i]       = math.atan2(math.dot(n, b), math.dot(n, a)) / (2f * math.PI) * around + math.frac(seed.x);
                    v[i]       = (math.dot(axis, places[i]) - (end < 0 ? 0f : foot)) / (2f * wide) + math.frac(seed.y);
                    repeats[i] = around;
                    deep[i]    = end < 0 ? 1f : 0.7f;
                    axes[i]    = PackAxis(axis);
                }
            }

            // Where a tube's picture comes round to its start, a corner is a whole number of widths on: one vertex for each.
            var barks = new List<Vector4>(places.Count);
            for (int i = 0; i < places.Count; i++) barks.Add(deep[i] > 0f ? new Vector4(u[i], v[i], axes[i], -deep[i]) : Vector4.zero);
            var again = new Dictionary<(int, int), int>();
            for (int i = 0; i < bark.Count; i += 3)
            {
                if (!(deep[bark[i]] > 0f)) { triangles.AddRange(new[] { bark[i], bark[i + 1], bark[i + 2] }); continue; }
                int from = !tip[bark[i]] ? 0 : 1;
                float start = u[bark[i + from]], sum = 0f;
                var on = new float[3];
                for (int k = 0; k < 3; k++)
                {
                    int c = bark[i + k];
                    if (tip[c]) continue;
                    on[k] = u[c] - math.round((u[c] - start) / repeats[c]) * repeats[c];
                    sum += 0.5f * on[k];
                }
                for (int k = 0; k < 3; k++)
                {
                    int c = bark[i + k];
                    float to = tip[c] ? sum : on[k];       // a tip has no side of its own: between the other two
                    if (math.abs(to - u[c]) < 1e-5f) { triangles.Add(c); continue; }
                    var key = (c, (int)math.round(to * 4096f));
                    if (!again.TryGetValue(key, out int copy))
                    {
                        again[key] = copy = places.Count;
                        places.Add(places[c]); normals.Add(normals[c]); colours.Add(colours[c]); at.Add(at[c]); ids.Add(ids[c]);
                        barks.Add(new Vector4(to, v[c], axes[c], -deep[c]));
                    }
                    triangles.Add(copy);
                }
            }
            return new Skin
            {
                Places = places.ToArray(), Normals = normals.ToArray(), Colours = colours.ToArray(), At = at.ToArray(), Ids = ids.ToArray(),
                Triangles = triangles.ToArray(), Barks = barks.ToArray(),
            };
        }

        // A direction as one whole number a float holds exactly: an octahedron's two coordinates, 12 bits each.
        // SonomaForest.shader takes it apart.
        public static float PackAxis(float3 d)
        {
            d /= math.csum(math.abs(d));
            float2 o = d.y >= 0f ? d.xz : (1f - math.abs(d.zx)) * math.select(-1f, 1f, d.xz >= 0f);
            float2 q = math.round(math.saturate(o * 0.5f + 0.5f) * 4095f);
            return q.x + 4096f * q.y;
        }

        public static float3 UnpackAxis(float p)
        {
            float2 o = new float2(math.fmod(p, 4096f), math.floor(p / 4096f)) / 4095f * 2f - 1f;
            float3 d = new float3(o.x, 1f - math.abs(o.x) - math.abs(o.y), o.y);
            if (d.y < 0f) d.xz = (1f - math.abs(d.zx)) * math.select(-1f, 1f, d.xz >= 0f);
            return math.normalize(d);
        }

        // Whether two vertices are on one ring of a tube, and the ring's radius: then they are apart as their normals are.
        static bool Ring(float3 p, float3 q, float3 n, float3 m, out float radius)
        {
            float3 apart = p - q, turned = n - m;
            float  far = math.length(apart), turn = math.length(turned);
            radius = 0f;
            if (!(far > 1e-4f) || !(turn > 1e-2f) || math.dot(apart, turned) < 0.999f * far * turn) return false;
            radius = far / turn;
            return true;
        }

        // A branch's tip, whose normal lies along it, square to every other; -1 for a stem, which has none.
        static int End(List<int> tube, List<Vector3> normals)
        {
            foreach (int i in tube)
            {
                bool square = true;
                foreach (int j in tube) if (j != i && math.abs(math.dot(normals[i], normals[j])) > 0.02f) { square = false; break; }
                if (square && tube.Count > 3) return i;
            }
            return -1;
        }

        // Every triangle with a side of a ring, in two, with the new corner out on the circle.
        static List<int> Round(List<int> bark, List<Vector3> places, List<Vector3> normals, List<Color> colours, List<Vector2> at, List<Vector2> ids)
        {
            var halves = new Dictionary<(int, int), int>(); var done = new List<int>(2 * bark.Count);
            for (int i = 0; i < bark.Count; i += 3)
            {
                int side = -1; float radius = 0f;
                for (int k = 0; k < 3 && side < 0; k++)
                    if (Ring(places[bark[i + k]], places[bark[i + (k + 1) % 3]], normals[bark[i + k]], normals[bark[i + (k + 1) % 3]], out radius)) side = k;
                if (side < 0) { done.Add(bark[i]); done.Add(bark[i + 1]); done.Add(bark[i + 2]); continue; }
                int a = bark[i + side], b = bark[i + (side + 1) % 3], c = bark[i + (side + 2) % 3];
                var key = (math.min(a, b), math.max(a, b));
                if (!halves.TryGetValue(key, out int half))
                {
                    halves[key] = half = places.Count;
                    float3 n = math.normalize((float3)(normals[a] + normals[b]));
                    float  flat = 0.5f * math.length((float3)(normals[a] + normals[b]));         // the cosine of half the turn
                    places.Add(0.5f * (places[a] + places[b]) + (Vector3)(n * (radius * (1f - flat))));
                    normals.Add(n); colours.Add(0.5f * (colours[a] + colours[b])); at.Add(at[a]);
                    ids.Add(0.5f * (ids[a] + ids[b]));
                }
                done.AddRange(new[] { a, half, c, half, b, c });
            }
            return done;
        }
    }
}
