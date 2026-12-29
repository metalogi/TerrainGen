using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Sonoma.Systems.Configuration;

// Packs a downloaded ground texture into the two the terrain shader reads, and makes or updates its
// GroundMaterial (Docs/M7_Content_Plan.md, M7c).
//
// It takes Poly Haven's 1K JPGs as downloaded, in any folder outside the project: <id>_diff_1k,
// <id>_nor_gl_1k, <id>_arm_1k (occlusion, roughness, metal) and <id>_disp_1k. The originals are not kept
// in the project; GroundMaterial.Source says where they came from.
//
// What it does to them:
//   - The albedo is divided by its own mean, so the shader can colour it as the biome and it averages to
//     that colour. Most of its large blotches are taken out first: seen from a hill, they are what makes
//     the tiling show.
//   - The height and the occlusion are centred on a half.
//   - The normals' mean slope is taken out. Some lean, snow_02's by nine degrees, which would light a
//     whole field as if it were tilted.
public static class GroundTexturePacker
{
    public const string TextureFolder  = "Assets/Textures/Ground";
    public const string MaterialFolder = "Assets/Settings/Ground";
    // The share of the variation larger than an eighth of the texture that is taken out.
    const float Flatten = 0.7f;
    const int   Blocks  = 8;

    // How each map's file ends after the id: as downloaded, then the shorter names the first five had.
    static readonly string[] Diffuse = { "_diff_1k.jpg", "_diff.jpg" }, Normal = { "_nor_gl_1k.jpg", "_nor.jpg" },
                             Arm     = { "_arm_1k.jpg", "_arm.jpg" },   Height = { "_disp_1k.jpg", "_disp.jpg" };

    [MenuItem("Tools/Sonoma/Pack Ground Textures...")]
    static void PackFolder()
    {
        string folder = EditorUtility.OpenFolderPanel("A folder of Poly Haven's _diff, _nor_gl, _arm and _disp JPGs", "", "");
        if (string.IsNullOrEmpty(folder)) return;
        string[] ids = Ids(folder);
        foreach (string id in ids) Pack(folder, id, id, null);
        Debug.Log(ids.Length == 0 ? $"[GroundTexturePacker] No *_diff_1k.jpg or *_diff.jpg in {folder}."
                                  : $"[GroundTexturePacker] Packed {string.Join(", ", ids)} into {TextureFolder} and {MaterialFolder}.");
    }

    // The texture sets in a folder, by their diffuse images.
    static string[] Ids(string folder) =>
        Directory.GetFiles(folder).Select(Path.GetFileName)
                 .Select(f => (File: f, End: Diffuse.FirstOrDefault(e => f.EndsWith(e, StringComparison.OrdinalIgnoreCase))))
                 .Where(f => f.End != null).Select(f => f.File.Substring(0, f.File.Length - f.End.Length)).Distinct().ToArray();

    // Reads <folder>/<id>_*.jpg and writes <name>_albedo.png, <name>_detail.png and the <name> material.
    // An existing material keeps its period and strengths.
    public static GroundMaterial Pack(string folder, string id, string name, string source)
    {
        // Read and checked first, so a missing or wrong image leaves nothing half made.
        Color32[] diff = Read(folder, id, Diffuse, out int size), nor = Read(folder, id, Normal, out int n1),
                  arm  = Read(folder, id, Arm, out int n2),       disp = Read(folder, id, Height, out int n3);
        if (n1 != size || n2 != size || n3 != size)
            throw new ArgumentException($"{id}: its four images are not one size.");

        Directory.CreateDirectory(TextureFolder);
        Directory.CreateDirectory(MaterialFolder);
        string a = $"{TextureFolder}/{name}_albedo.png", d = $"{TextureFolder}/{name}_detail.png", m = $"{MaterialFolder}/{name}.asset";
        var material = AssetDatabase.LoadAssetAtPath<GroundMaterial>(m);
        if (material == null)
        {
            material = ScriptableObject.CreateInstance<GroundMaterial>();
            AssetDatabase.CreateAsset(material, m);
        }

        Color32[] albedo = new Color32[size * size], detail = new Color32[size * size];
        float[][] rgb = Enumerable.Range(0, 3).Select(c => Centred(Flat(Linear(diff, c), size), GroundMaterial.PackedMean)).ToArray();
        float[] height = Spread(disp.Select(c => c.r / 255f).ToArray());
        float[] ao     = Centred(arm.Select(c => c.r / 255f).ToArray(), 0.5f);
        Vector2[] slope = nor.Select(Slope).ToArray();
        var lean = new Vector2(slope.Average(v => v.x), slope.Average(v => v.y));
        for (int i = 0; i < albedo.Length; i++)
        {
            Vector2 g = slope[i] - lean;
            g /= Mathf.Sqrt(1f + g.sqrMagnitude);
            albedo[i] = new Color32(Byte(Mathf.LinearToGammaSpace(rgb[0][i])), Byte(Mathf.LinearToGammaSpace(rgb[1][i])),
                                    Byte(Mathf.LinearToGammaSpace(rgb[2][i])), Byte(height[i]));
            detail[i] = new Color32(Byte(0.5f + 0.5f * g.x), Byte(0.5f + 0.5f * g.y), arm[i].g, Byte(ao[i]));
        }

        Write(a, albedo, size, srgb: true);
        Write(d, detail, size, srgb: false);

        material.Albedo = AssetDatabase.LoadAssetAtPath<Texture2D>(a);
        material.Detail = AssetDatabase.LoadAssetAtPath<Texture2D>(d);
        material.Source = source ?? (string.IsNullOrEmpty(material.Source) ? id : material.Source);
        EditorUtility.SetDirty(material);
        AssetDatabase.SaveAssetIfDirty(material);
        return material;
    }

    static Color32[] Read(string folder, string id, string[] ends, out int size)
    {
        string path = ends.Select(e => Path.Combine(folder, id + e)).FirstOrDefault(File.Exists) ??
                      throw new ArgumentException($"{folder} has no {string.Join(" or ", ends.Select(e => id + e))}.");
        var t = new Texture2D(2, 2, TextureFormat.RGB24, false, true);
        try
        {
            if (!t.LoadImage(File.ReadAllBytes(path))) throw new ArgumentException($"{path} is not an image.");
            if (t.width != t.height || !Mathf.IsPowerOfTwo(t.width))
                throw new ArgumentException($"{path} is {t.width} x {t.height}; it must be square and a power of two.");
            size = t.width;
            return t.GetPixels32();
        }
        finally { UnityEngine.Object.DestroyImmediate(t); }
    }

    // A normal's x and y over its z.
    static Vector2 Slope(Color32 c)
    {
        var xy = new Vector2(c.r / 127.5f - 1f, c.g / 127.5f - 1f);
        return xy / Mathf.Sqrt(Mathf.Max(1f - xy.sqrMagnitude, 0.04f));
    }

    static float[] Linear(Color32[] px, int channel) => px.Select(c => Mathf.GammaToLinearSpace(c[channel] / 255f)).ToArray();

    // Divides out most of what varies over more than a block, wrapping at the edges.
    static float[] Flat(float[] v, int size)
    {
        int     b    = size / Blocks;
        float   mean = v.Average();
        var     grid = new float[Blocks, Blocks];
        for (int i = 0; i < v.Length; i++) grid[i / size / b, i % size / b] += v[i] / (b * b);
        var flat = new float[v.Length];
        for (int i = 0; i < v.Length; i++)
        {
            float x = (i % size + 0.5f) / b - 0.5f, y = (i / size + 0.5f) / b - 0.5f;
            int   x0 = Mathf.FloorToInt(x), y0 = Mathf.FloorToInt(y);
            float At(int gy, int gx) => grid[(gy + Blocks) % Blocks, (gx + Blocks) % Blocks];
            float local = Mathf.Lerp(Mathf.Lerp(At(y0, x0), At(y0, x0 + 1), x - x0),
                                     Mathf.Lerp(At(y0 + 1, x0), At(y0 + 1, x0 + 1), x - x0), y - y0);
            flat[i] = v[i] * Mathf.Lerp(1f, mean / Mathf.Max(local, 1e-4f), Flatten);
        }
        return flat;
    }

    // Scaled to average `mean` in 0..1. The brightest are clipped, which lowers the average, so again.
    static float[] Centred(float[] v, float mean)
    {
        var o = (float[])v.Clone();
        for (int pass = 0; pass < 4; pass++)
        {
            float k = mean / Mathf.Max(o.Average(), 1e-5f);
            for (int i = 0; i < o.Length; i++) o[i] = Mathf.Min(o[i] * k, 1f);
        }
        return o;
    }

    // Centred on a half, with three standard deviations either way.
    static float[] Spread(float[] v)
    {
        float mean = v.Average(), sd = Mathf.Sqrt(v.Average(x => (x - mean) * (x - mean)));
        return v.Select(x => Mathf.Clamp01(0.5f + (x - mean) / (6f * Mathf.Max(sd, 1e-4f)))).ToArray();
    }

    static byte Byte(float v) => (byte)Mathf.RoundToInt(Mathf.Clamp01(v) * 255f);

    static void Write(string path, Color32[] px, int size, bool srgb)
    {
        var t = new Texture2D(size, size, TextureFormat.RGBA32, false, !srgb);
        t.SetPixels32(px);
        File.WriteAllBytes(path, t.EncodeToPNG());
        UnityEngine.Object.DestroyImmediate(t);
        AssetDatabase.ImportAsset(path);

        var importer = (TextureImporter)AssetImporter.GetAtPath(path);
        importer.textureType         = TextureImporterType.Default;
        importer.sRGBTexture         = srgb;
        importer.alphaSource         = TextureImporterAlphaSource.FromInput;
        importer.alphaIsTransparency = false;
        importer.mipmapEnabled       = true;
        importer.mipmapFilter        = TextureImporterMipFilter.BoxFilter;   // keeps the mean down the mips
        importer.wrapMode            = TextureWrapMode.Repeat;
        importer.isReadable          = false;
        importer.SetPlatformTextureSettings(new TextureImporterPlatformSettings
            { name = "Standalone", overridden = true, format = TextureImporterFormat.BC7, maxTextureSize = 2048 });
        importer.SaveAndReimport();
    }
}
