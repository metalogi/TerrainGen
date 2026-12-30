using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using Unity.Mathematics;
using Sonoma.Core.Content;
using Sonoma.Core.Generation;

namespace Sonoma.Editor
{
    // Makes the rocks the scatter draws (Docs/M7_Content_Plan.md, M7d and D7): Tools > Sonoma > Make Rock
    // Meshes writes four variants of four levels each to Assets/Meshes/Rocks. Nothing is downloaded and
    // nothing random: the same code makes the same rocks.
    //
    // A rock is a lump with pieces struck off it: the distance to its surface along a direction is the
    // least of a rough ellipsoid's and those of a few cutting planes. Every level samples that one
    // function on a sphere of fewer points, so they are one shape and hand over quietly.
    public static class RockMeshMaker
    {
        public const string Folder = "Assets/Meshes/Rocks";
        const int Variants = 4, Lods = 4;

        [MenuItem("Tools/Sonoma/Make Rock Meshes")]
        public static void Make()
        {
            Directory.CreateDirectory(Folder);
            AssetDatabase.Refresh();
            for (int v = 0; v < Variants; v++)
            {
                string path = $"{Folder}/Rock{v + 1}.asset";
                var levels  = Rock(v);
                // Into the asset that is there, so that what refers to a mesh still does. The first level is
                // the file's main object, which Unity names after the file.
                var old = new Dictionary<string, Mesh>();
                foreach (var o in AssetDatabase.LoadAllAssetsAtPath(path)) if (o is Mesh m) old[m.name] = m;
                for (int l = 0; l < Lods; l++)
                {
                    if (old.TryGetValue(levels[l].name, out var kept))
                    {
                        kept.Clear();
                        kept.SetVertices(levels[l].vertices);
                        kept.SetNormals(levels[l].normals);
                        kept.SetColors(levels[l].colors32);
                        kept.SetTriangles(levels[l].triangles, 0);
                        kept.RecalculateBounds();
                        EditorUtility.SetDirty(kept);
                    }
                    else if (l == 0) AssetDatabase.CreateAsset(levels[l], path);
                    else AssetDatabase.AddObjectToAsset(levels[l], path);
                }
            }
            AssetDatabase.SaveAssets();
            Debug.Log($"[RockMeshMaker] {Variants} rocks of {Lods} levels in {Folder}.");
        }

        // One variant's levels, finest first, about a metre across, standing on y = 0.
        public static Mesh[] Rock(int variant)
        {
            uint seed = ScatterPlacement.Mix(0x50C4u + (uint)variant * 101u);
            uint next = seed;
            float Draw() { next = ScatterPlacement.Mix(next + 0x9E3779B9u); return next / 4294967296f; }

            float3 axes = new float3(1f, math.lerp(0.62f, 0.9f, Draw()), math.lerp(0.7f, 1f, Draw()));
            var planes = new float4[13 + 2 * variant];
            for (int p = 0; p < planes.Length; p++)
            {
                float y = 2f * Draw() - 1f, a = 6.2831853f * Draw(), r = math.sqrt(1f - y * y);
                planes[p] = new float4(r * math.cos(a), y, r * math.sin(a), math.lerp(0.5f, 0.86f, Draw()));
            }

            var meshes = new Mesh[Lods];
            float3 centre = 0f; float scale = 1f;
            for (int l = 0; l < Lods; l++)
            {
                Sphere(Lods - 1 - l, out var directions, out var triangles);
                var points = new float3[directions.Count];
                var faces  = new float3[directions.Count];
                float3 lo = float.MaxValue, hi = float.MinValue;
                for (int i = 0; i < points.Length; i++)
                {
                    points[i] = directions[i] * Radius(directions[i], axes, planes, seed, out faces[i]);
                    lo = math.min(lo, points[i]);
                    hi = math.max(hi, points[i]);
                }
                // The finest level's box places them all.
                if (l == 0)
                {
                    centre = new float3(0.5f * (lo.x + hi.x), lo.y, 0.5f * (lo.z + hi.z));
                    scale  = 1f / math.max(hi.x - lo.x, hi.z - lo.z);
                }

                var vertices = new Vector3[points.Length];
                var colors   = new Color32[points.Length];
                for (int i = 0; i < points.Length; i++)
                {
                    float3 q = (points[i] - centre) * scale;
                    vertices[i] = q;
                    byte occlusion = (byte)math.round(255f * math.lerp(0.45f, 1f, math.smoothstep(0f, 0.4f, q.y)));
                    colors[i] = new Color32(occlusion, 0, 0, 255);
                }
                var mesh = new Mesh { name = l == 0 ? $"Rock{variant + 1}" : $"Rock{variant + 1}_LOD{l}" };
                mesh.SetVertices(vertices);
                mesh.SetColors(colors);
                mesh.SetTriangles(triangles, 0);
                mesh.RecalculateNormals();
                // A struck face is lit as one: the normals the mesh works out are rounded over every edge,
                // and make a potato of it.
                var normals = mesh.normals;
                for (int i = 0; i < normals.Length; i++)
                    if (math.any(faces[i] != 0f)) normals[i] = math.normalize(math.lerp(normals[i], faces[i], 0.8f));
                mesh.SetNormals(normals);
                mesh.RecalculateBounds();
                meshes[l] = mesh;
            }
            return meshes;
        }

        // face is the plane a direction ends on, or 0 for the lump's own surface.
        static float Radius(float3 d, float3 axes, float4[] planes, uint seed, out float3 face)
        {
            face = 0f;
            float r = 1f / math.length(d / axes);
            r *= 1f + 0.16f * (float)LatticeNoise.Gradient3D((double3)d * 1.7, seed);
            foreach (var p in planes)
            {
                float along = math.dot(d, p.xyz);
                // How far the ellipsoid reaches along the plane's normal, less what is struck off.
                float cut = along > 1e-3f ? p.w * math.length(p.xyz * axes) / along : float.MaxValue;
                if (cut < r) { r = cut; face = p.xyz; }
            }
            return r * (1f + 0.025f * (float)LatticeNoise.Gradient3D((double3)d * 4.3, seed + 1u));
        }

        // An icosahedron split so many times, its points on the unit sphere: 12, 42, 162 and 642 of them.
        static void Sphere(int splits, out List<float3> points, out List<int> triangles)
        {
            float t = (1f + math.sqrt(5f)) / 2f;
            points = new List<float3>
            {
                new float3(-1, t, 0), new float3(1, t, 0), new float3(-1, -t, 0), new float3(1, -t, 0),
                new float3(0, -1, t), new float3(0, 1, t), new float3(0, -1, -t), new float3(0, 1, -t),
                new float3(t, 0, -1), new float3(t, 0, 1), new float3(-t, 0, -1), new float3(-t, 0, 1),
            };
            for (int i = 0; i < 12; i++) points[i] = math.normalize(points[i]);
            triangles = new List<int>
            {
                0, 11, 5, 0, 5, 1, 0, 1, 7, 0, 7, 10, 0, 10, 11, 1, 5, 9, 5, 11, 4, 11, 10, 2, 10, 7, 6, 7, 1, 8,
                3, 9, 4, 3, 4, 2, 3, 2, 6, 3, 6, 8, 3, 8, 9, 4, 9, 5, 2, 4, 11, 6, 2, 10, 8, 6, 7, 9, 8, 1,
            };
            for (int s = 0; s < splits; s++)
            {
                var middles = new Dictionary<long, int>();
                var finer   = new List<int>(triangles.Count * 4);
                var all     = points;
                int Middle(int a, int b)
                {
                    long key = a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
                    if (middles.TryGetValue(key, out int at)) return at;
                    all.Add(math.normalize(all[a] + all[b]));
                    return middles[key] = all.Count - 1;
                }
                for (int i = 0; i < triangles.Count; i += 3)
                {
                    int a = triangles[i], b = triangles[i + 1], c = triangles[i + 2];
                    int ab = Middle(a, b), bc = Middle(b, c), ca = Middle(c, a);
                    finer.AddRange(new[] { a, ab, ca, b, bc, ab, c, ca, bc, ab, bc, ca });
                }
                triangles = finer;
            }
            // Unity's front faces are clockwise seen from outside: cross(b - a, c - a) points out.
            for (int i = 0; i < triangles.Count; i += 3)
            {
                float3 a = points[triangles[i]], b = points[triangles[i + 1]], c = points[triangles[i + 2]];
                if (math.dot(math.cross(b - a, c - a), a) < 0f) (triangles[i + 1], triangles[i + 2]) = (triangles[i + 2], triangles[i + 1]);
            }
        }
    }
}
