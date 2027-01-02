using System.IO;
using UnityEditor;
using UnityEngine;
using Unity.Mathematics;

namespace Sonoma.Editor
{
    // Tools > Sonoma > Make Needles: the picture on the white pines' needle cards (Docs/M7_Content_Plan.md, M7g), and its
    // material where there is none. Nothing is downloaded and nothing random: the same code makes the same picture.
    //
    // It is four sprays, two by two, each from its root at the bottom to its tip at the top: a stem with shoots to
    // either side, and bundles of needles all along them that point forward. The colour is a share of the foliage's own, and
    // averages 1 where there are needles, so that a tree keeps its colour; half of it is stored, so that it can go over 1.
    public static class NeedleMaker
    {
        public const string Picture = "Assets/Meshes/Trees/PineNeedles.png", Material = "Assets/Materials/PineNeedles.mat";
        const int Size = 1024, Cell = Size / 2;

        [MenuItem("Tools/Sonoma/Make Needles")]
        public static void Make()
        {
            var colour = new float3[Size * Size]; var there = new float[Size * Size];
            for (int c = 0; c < 4; c++) Spray(colour, there, c);

            // Even out to a mean of 1, and give the empty texels the mean, for what filtering takes from them.
            float3 sum = 0f; float weight = 0f;
            for (int i = 0; i < there.Length; i++) { sum += colour[i] * there[i]; weight += there[i]; }
            float mean = math.dot(sum / weight, new float3(0.2126f, 0.7152f, 0.0722f));
            var pixels = new Color32[there.Length];
            for (int i = 0; i < pixels.Length; i++)
            {
                float3 v = math.saturate(0.5f * math.lerp(new float3(0.85f), colour[i] / mean, math.saturate(4f * there[i])));
                pixels[i] = new Color32((byte)math.round(v.x * 255f), (byte)math.round(v.y * 255f), (byte)math.round(v.z * 255f), (byte)math.round(there[i] * 255f));
            }
            var t = new Texture2D(Size, Size, TextureFormat.RGBA32, false, true);
            t.SetPixels32(pixels);
            File.WriteAllBytes(Picture, t.EncodeToPNG());
            Object.DestroyImmediate(t);
            AssetDatabase.ImportAsset(Picture, ImportAssetOptions.ForceSynchronousImport);
            var import = (TextureImporter)AssetImporter.GetAtPath(Picture);
            import.sRGBTexture = false; import.alphaIsTransparency = false; import.alphaSource = TextureImporterAlphaSource.FromInput;
            import.mipmapEnabled = true; import.mipMapsPreserveCoverage = true; import.alphaTestReferenceValue = 0.5f;
            import.wrapMode = TextureWrapMode.Clamp; import.filterMode = FilterMode.Trilinear; import.anisoLevel = 4;
            import.textureCompression = TextureImporterCompression.CompressedHQ; import.maxTextureSize = Size;
            import.SaveAndReimport();

            var material = AssetDatabase.LoadAssetAtPath<Material>(Material);
            if (material == null)
            {
                material = new Material(Shader.Find("Sonoma/Needles"));
                AssetDatabase.CreateAsset(material, Material);
            }
            material.SetTexture("_MainTex", AssetDatabase.LoadAssetAtPath<Texture2D>(Picture));
            EditorUtility.SetDirty(material);
            AssetDatabase.SaveAssetIfDirty(material);
            Debug.Log($"[NeedleMaker] {Picture}: needles over {weight / there.Length:P0} of it.");
        }

        static void Spray(float3[] colour, float[] there, int cell)
        {
            var r = Unity.Mathematics.Random.CreateFromIndex((uint)cell * 104729u + 7u);
            float2 Stem(float f) => new float2(0.5f + 0.03f * math.sin(3.1f * f + cell), 0.02f + 0.775f * f);
            // The shoots low on the stem first, so that those nearer the tip lie over them.
            const int Nodes = 5;
            for (int k = 0; k < Nodes; k++)
            {
                float f = 0.08f + 0.76f * k / (Nodes - 1f);
                for (int s = -1; s <= 1; s += 2)
                {
                    float  angle = r.NextFloat(0.60f, 0.90f) * (1f - 0.35f * f), length = math.lerp(0.40f, 0.17f, f) * r.NextFloat(0.85f, 1.1f);
                    float2 from  = Stem(f + 0.04f * s), way = new float2(s * math.sin(angle), math.cos(angle));
                    Shoot(colour, there, cell, from, from + way * length, new float2(-s * 0.03f, 0.05f) * length / 0.3f, 0.25f, ref r);
                }
            }
            Shoot(colour, there, cell, Stem(0f), Stem(0.5f), 0f, 0.25f, ref r);
            Shoot(colour, there, cell, Stem(0.5f), Stem(1f), 0f, 0f, ref r);
        }

        // A bent twig and its needles, from a share of the way along.
        static void Shoot(float3[] colour, float[] there, int cell, float2 from, float2 to, float2 bend, float bare, ref Unity.Mathematics.Random r)
        {
            float2 At(float f) => math.lerp(from, to, f) + bend * (4f * f * (1f - f));
            float length = math.distance(from, to);
            for (int s = 0; s < 8; s++) Line(colour, there, cell, At(s / 8f), At((s + 1) / 8f), 2.6f, 2.2f, new float3(0.95f, 0.62f, 0.50f) * 0.75f, new float3(0.95f, 0.62f, 0.50f) * 0.75f);
            int bundles = (int)math.ceil(length * 95f);
            for (int k = 0; k < bundles; k++)
            {
                float  f    = math.lerp(bare, 1f, (k + r.NextFloat()) / bundles);
                float2 root = At(f), way = math.normalize(At(math.min(f + 0.05f, 1.05f)) - At(f - 0.05f));
                float  tip  = math.saturate((f - 0.5f) * 2f), layer = (k + 0.5f) / bundles;
                for (int n = 0; n < 4; n++)
                {
                    float  side  = (n & 1) == 0 ? 1f : -1f, angle = side * math.lerp(r.NextFloat(0.30f, 0.85f), r.NextFloat(0.05f, 0.65f), tip * tip);
                    math.sincos(angle, out float sn, out float cs);
                    float2 dir   = new float2(way.x * cs - way.y * sn, way.x * sn + way.y * cs);
                    float  reach = r.NextFloat(0.070f, 0.105f);
                    float2 curl  = way * (0.18f * reach);         // towards the tip
                    float  light = r.NextFloat(0.62f, 1.25f) * math.lerp(0.6f, 1.3f, layer);
                    float3 body  = new float3(0.96f, 1f, 0.94f) * light, end = new float3(1.10f, 1.04f, 0.88f) * (light * 1.25f);
                    float2 mid   = root + dir * (0.55f * reach), last = root + dir * reach + curl;
                    Line(colour, there, cell, root, mid, 2.5f, 2.9f, body * 0.72f, body);
                    Line(colour, there, cell, mid, last, 2.9f, 1.0f, body, end);
                }
            }
        }

        // A tapered line over what is there. Places are in the cell, 0..1, and widths in texels.
        static void Line(float3[] colour, float[] there, int cell, float2 a, float2 b, float wideA, float wideB, float3 colourA, float3 colourB)
        {
            float2 p = a * Cell, q = b * Cell, along = q - p;
            float  square = math.max(math.lengthsq(along), 1e-6f);
            int2   low = (int2)math.floor(math.min(p, q) - 3f), high = (int2)math.ceil(math.max(p, q) + 3f);
            low = math.max(low, 3); high = math.min(high, Cell - 3);        // clear of the next cell
            for (int y = low.y; y <= high.y; y++)
            for (int x = low.x; x <= high.x; x++)
            {
                float2 at = new float2(x + 0.5f, y + 0.5f);
                float  f  = math.saturate(math.dot(at - p, along) / square), cover = math.saturate(0.5f * math.lerp(wideA, wideB, f) - math.distance(at, p + along * f) + 0.5f);
                if (cover <= 0f) continue;
                int i = (y + (cell >> 1) * Cell) * Size + x + (cell & 1) * Cell;
                float total = cover + there[i] * (1f - cover);
                colour[i] = (math.lerp(colourA, colourB, f) * cover + colour[i] * (there[i] * (1f - cover))) / total;
                there[i]  = total;
            }
        }
    }
}
