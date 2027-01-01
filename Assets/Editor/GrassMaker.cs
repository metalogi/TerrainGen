using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using Unity.Collections;
using Unity.Mathematics;
using Sonoma.Core.Content;
using Sonoma.Systems.Configuration;

namespace Sonoma.Editor
{
    // Tools > Sonoma > Make Grass: the tufts of grass and undergrowth (Docs/M7_Content_Plan.md, M7g, K7), three levels
    // each, into Assets/Meshes/Grass, and then the cover table of every GrassSettings. Nothing is downloaded and
    // nothing random: the same code makes the same tufts. GrassTests fails until it is run again after a change
    // here, or to the tufts to a metre or how sizes vary.
    //
    // A tuft is sixteen blades, the same sixteen at every level, each with fewer pieces; undergrowth's last level has every
    // second of them, since it thins too late to lose any there by itself (GrassMesh.BladesAt). A simpler blade bends less
    // and hides another share of the ground, so each level's blades are as wide as makes up for it.
    public static class GrassMaker
    {
        public const string Folder = "Assets/Meshes/Grass";

        // Half the width of a blade at `along` of its length, and where a level has its corners.
        struct Shape
        {
            public string  Name;
            public uint    Seed;
            public float   LengthMin, LengthMax, Width;     // metres
            public float   LeanMin, LeanMax, Bow;           // from upright at the foot, and more by the tip, radians
            public float   Spread;                          // of the feet about the tuft's
            public float[] Profile;                         // the width at even steps along the blade, last the tip
            public float[][] Knots;                         // by level, the pairs of corners below the tip
            public int     Every;                           // the last level has one blade in this many
        }

        static readonly Shape[] s_shapes =
        {
            new Shape
            {
                Name = "Grass", Seed = 0x6A55u, LengthMin = 0.30f, LengthMax = 0.62f, Width = 0.014f, LeanMin = 0.08f, LeanMax = 0.6f, Bow = 1.0f, Spread = 0.11f,
                Profile = new[] { 0.75f, 1f, 0.95f, 0.7f, 0f }, Knots = new[] { new[] { 0f, 0.4f, 0.75f }, new[] { 0f, 0.55f }, new[] { 0f } }, Every = 1,
            },
            new Shape
            {
                Name = "Undergrowth", Seed = 0x1EAFu, LengthMin = 0.14f, LengthMax = 0.30f, Width = 0.05f, LeanMin = 0.45f, LeanMax = 1.15f, Bow = 0.6f, Spread = 0.09f,
                Profile = new[] { 0.3f, 0.85f, 1f, 0.7f, 0f }, Knots = new[] { new[] { 0f, 0.35f, 0.7f }, new[] { 0f, 0.5f }, new[] { 0f } }, Every = 2,
            },
        };

        [MenuItem("Tools/Sonoma/Make Grass")]
        public static void Make()
        {
            Directory.CreateDirectory(Folder);
            AssetDatabase.Refresh();
            foreach (var shape in s_shapes) Write($"{Folder}/{shape.Name}.asset", Tuft(shape));
            foreach (string guid in AssetDatabase.FindAssets("t:GrassSettings"))
                Bake(AssetDatabase.LoadAssetAtPath<GrassSettings>(AssetDatabase.GUIDToAssetPath(guid)));
            AssetDatabase.SaveAssets();
            Debug.Log($"[GrassMaker] {s_shapes.Length} tufts of {GrassMesh.Levels} levels in {Folder}.");
        }

        public static void Bake(GrassSettings s)
        {
            if (s.Grass.Length != GrassMesh.Levels || s.Undergrowth.Length != GrassMesh.Levels) { Debug.LogError($"[GrassMaker] '{s.name}' has no tufts.", s); return; }
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var grass = GrassMesh.Corners(s.Grass[0]);
            var under = GrassMesh.Corners(s.Undergrowth[0]);
            var values = GrassCover.Bake(grass, under, s.TuftsPerMetre, s.SizeVary);
            var  table = s.Cover;
            bool made  = table == null;
            if (made) table = ScriptableObject.CreateInstance<GrassCoverTable>();
            table.Values = System.Array.ConvertAll(values, v => (Vector4)v);
            table.Baked  = GrassCover.Hash(new[] { grass, under }, s.TuftsPerMetre, s.SizeVary);
            if (made)
            {
                AssetDatabase.CreateAsset(table, $"{Folder}/{s.name}Cover.asset");
                s.Cover = table;
                EditorUtility.SetDirty(s);
            }
            EditorUtility.SetDirty(table);
            using var t = table.ToNative(Allocator.Temp);
            string Row(int kind) => $"{GrassCover.Look(t, kind, 1f, 1f).x:P0} from overhead, {GrassCover.Look(t, kind, 1f, 0.5f).x:P0} at 30 degrees and {GrassCover.Look(t, kind, 1f, 0.0872f).x:P0} at 5";
            Debug.Log($"[GrassMaker] {AssetDatabase.GetAssetPath(table)}: a full meadow hides {Row(0)}; undergrowth {Row(1)}. {watch.ElapsedMilliseconds} ms.", table);
        }

        // Into the asset that is there, so that what refers to a mesh still does. The first level is the file's main
        // object, which Unity names after the file.
        static void Write(string path, Mesh[] levels)
        {
            var old = new Dictionary<string, Mesh>();
            foreach (var o in AssetDatabase.LoadAllAssetsAtPath(path)) if (o is Mesh m) old[m.name] = m;
            for (int l = 0; l < levels.Length; l++)
            {
                if (old.TryGetValue(levels[l].name, out var kept))
                {
                    EditorUtility.CopySerialized(levels[l], kept);
                    EditorUtility.SetDirty(kept);
                    Object.DestroyImmediate(levels[l]);
                }
                else if (l == 0) AssetDatabase.CreateAsset(levels[l], path);
                else AssetDatabase.AddObjectToAsset(levels[l], path);
            }
        }

        static Mesh[] Tuft(Shape shape)
        {
            var levels = new Mesh[GrassMesh.Levels];
            float want = 0f;
            for (int l = 0; l < levels.Length; l++)
            {
                float wide = 1f;
                if (l == 0) want = Steep(Build(shape, l, wide));
                else
                {
                    float lo = 0.4f, hi = 8f;
                    for (int step = 0; step < 14; step++)
                    {
                        wide = 0.5f * (lo + hi);
                        if (Steep(Build(shape, l, wide)) < want) lo = wide; else hi = wide;
                    }
                }
                levels[l] = Build(shape, l, wide);
                levels[l].name = l == 0 ? shape.Name : $"{shape.Name}_LOD{l}";
            }
            return levels;
        }

        // What a level hides, in the mean of three views: from overhead, from 30 degrees up and from about 12.
        static float Steep(Mesh m)
        {
            var c = GrassMesh.Corners(m);
            Object.DestroyImmediate(m);
            const int Density = 9;      // 0.72 of a full meadow
            float H(int elevation) => GrassCover.Hidden(c, 7.5f, 0.25f, 1f, Density, elevation);
            return H(GrassCover.Elevations - 1) + H(10) + H(6);
        }

        static Mesh Build(Shape shape, int level, float wide)
        {
            uint next = ScatterPlacement.Mix(shape.Seed);
            float Draw() { next = ScatterPlacement.Mix(next + 0x9E3779B9u); return next / 4294967296f; }
            var spine = new List<Vector3>(); var side = new List<Vector3>(); var blade = new List<Vector2>(); var edge = new List<Vector3>(); var indices = new List<int>();
            for (int b = 0; b < GrassPlacement.Blades; b++)
            {
                // Round the tuft by the golden angle, so that the blades left with distance still stand all round it.
                float turn   = 2.3999632f * b + 0.5f * Draw(), length = math.lerp(shape.LengthMin, shape.LengthMax, Draw()), lean = math.lerp(shape.LeanMin, shape.LeanMax, Draw());
                float foot   = shape.Spread * math.sqrt(Draw()), bow = shape.Bow * math.lerp(0.5f, 1f, Draw()), twist = 0.9f * (Draw() - 0.5f), width = shape.Width * math.lerp(0.8f, 1.2f, Draw());
                var   out3   = new float3(math.cos(turn), 0f, math.sin(turn));
                float around = turn + 2f * (Draw() - 0.5f);
                var   root   = foot * new float3(math.cos(around), 0f, math.sin(around));
                if (level == GrassMesh.Levels - 1 && b % shape.Every != 0) continue;      // its draws taken all the same
                // Across the way it leans, turned a little.
                var   across = math.normalize(new float3(-math.sin(turn + twist), 0f, math.cos(turn + twist)));

                float3 At(float along, out float3 tangent)
                {
                    const int Steps = 24;
                    float3 p = root; tangent = math.up();
                    for (int i = 0; i < Steps; i++)
                    {
                        float a = (i + 0.5f) / Steps;
                        float t = lean + bow * a * a;
                        tangent = math.sin(t) * out3 + math.cos(t) * math.up();
                        if (a > along) break;
                        p += tangent * (length / Steps);
                    }
                    return p;
                }
                float Half(float along)
                {
                    float x = along * (shape.Profile.Length - 1);
                    int   i = math.min((int)x, shape.Profile.Length - 2);
                    return 0.5f * width * wide * math.lerp(shape.Profile[i], shape.Profile[i + 1], x - i);
                }

                int first = spine.Count;
                void Corner(float along, float s)
                {
                    float3 p = At(along, out float3 tangent), n = math.normalize(math.cross(across, tangent));
                    spine.Add(p); side.Add(n); blade.Add(new Vector2(along, b)); edge.Add(across * (s * Half(along)));
                }
                var knots = shape.Knots[level];
                foreach (float k in knots) { Corner(k, -1f); Corner(k, 1f); }
                Corner(1f, 0f);
                for (int k = 0; k + 1 < knots.Length; k++)
                {
                    int i = first + 2 * k;
                    indices.AddRange(new[] { i, i + 2, i + 1, i + 1, i + 2, i + 3 });
                }
                int last = first + 2 * (knots.Length - 1);
                indices.AddRange(new[] { last, last + 2, last + 1 });
            }
            var mesh = new Mesh();
            mesh.SetVertices(spine);
            mesh.SetNormals(side);
            mesh.SetUVs(0, blade);
            mesh.SetUVs(1, edge);
            mesh.SetTriangles(indices, 0);
            mesh.RecalculateBounds();
            return mesh;
        }
    }
}
