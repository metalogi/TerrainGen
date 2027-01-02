using System.IO;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using Unity.Mathematics;

namespace Sonoma.Editor
{
    // Tools > Sonoma > Make Bark: the picture of bark on the white pines' stems and branches (Docs/M7_Content_Plan.md,
    // M7g), an old white pine's: long plates with deep furrows between them. Nothing is downloaded and nothing random.
    //
    // It repeats both ways, and is ForestBark.Tile wide and twice as tall. Red and green are how steeply the bark
    // rises across it and up it, and blue a share of the bark's own colour that averages 1, half of it stored.
    public static class BarkMaker
    {
        public const string Picture = "Assets/Meshes/Trees/PineBark.png";
        const int   Wide = 1024, Tall = 2 * Wide;
        const float Metres = Core.Content.ForestBark.Tile;

        [MenuItem("Tools/Sonoma/Make Bark")]
        public static void Make()
        {
            var height = new float[Wide * Tall]; var light = new float[Wide * Tall];
            Parallel.For(0, Tall, y =>
            {
                for (int x = 0; x < Wide; x++) At((new float2(x, y) + 0.5f) / new float2(Wide, Tall), out height[y * Wide + x], out light[y * Wide + x]);
            });
            double sum = 0.0;
            foreach (float l in light) sum += l;
            float mean = (float)(sum / light.Length), step = 2f * Metres / Wide;
            var pixels = new Color32[light.Length];
            Parallel.For(0, Tall, y =>
            {
                for (int x = 0; x < Wide; x++)
                {
                    float H(int i, int j) => height[((j + Tall) % Tall) * Wide + (i + Wide) % Wide];
                    float2 slope = new float2(H(x + 1, y) - H(x - 1, y), H(x, y + 1) - H(x, y - 1)) / step;
                    float3 v = math.saturate(new float3(slope / Core.Content.ForestBark.Steepest * 0.5f + 0.5f, 0.5f * light[y * Wide + x] / mean));
                    pixels[y * Wide + x] = new Color32((byte)math.round(v.x * 255f), (byte)math.round(v.y * 255f), (byte)math.round(v.z * 255f), 255);
                }
            });
            var t = new Texture2D(Wide, Tall, TextureFormat.RGB24, false, true);
            t.SetPixels32(pixels);
            File.WriteAllBytes(Picture, t.EncodeToPNG());
            Object.DestroyImmediate(t);
            AssetDatabase.ImportAsset(Picture, ImportAssetOptions.ForceSynchronousImport);
            var import = (TextureImporter)AssetImporter.GetAtPath(Picture);
            import.sRGBTexture = false; import.mipmapEnabled = true; import.wrapMode = TextureWrapMode.Repeat;
            import.filterMode = FilterMode.Trilinear; import.anisoLevel = 4;
            import.textureCompression = TextureImporterCompression.CompressedHQ; import.maxTextureSize = Tall;
            import.SaveAndReimport();
            Debug.Log($"[BarkMaker] {Picture}");
        }

        // How far out the bark stands at a place, in metres, and how light it is.
        static void At(float2 at, out float height, out float light)
        {
            // Bent, so that no furrow runs straight and no edge is clean.
            float2 bent = at + new float2(0.034f * Noise(at, new int2(4, 5), 1) + 0.016f * Noise(at, new int2(10, 15), 2) + 0.008f * Noise(at, new int2(28, 44), 8) + 0.003f * Noise(at, new int2(70, 100), 14),
                                          0.030f * Noise(at, new int2(5, 5), 3) + 0.012f * Noise(at, new int2(16, 20), 9) + 0.005f * Noise(at, new int2(40, 60), 10));
            float  rough = Noise(at, new int2(26, 30), 7), fine = Noise(at, new int2(70, 64), 15), grain = Noise(at, new int2(120, 34), 5) * 0.55f + Noise(at, new int2(230, 120), 6) * 0.45f;
            // Furrows come and go, and finer ones split the plates.
            float  sunk  = Plates(bent, new int2(11, 6), 11u, 1f + 0.6f * rough, out float own) * math.saturate(0.85f + 0.9f * Noise(at, new int2(9, 13), 16));
            float  split = Plates(bent + 0.01f * fine, new int2(24, 8), 21u, 0.42f, out float part) * math.saturate(0.25f + 1.3f * Noise(at, new int2(8, 9), 17));
            float  deep  = math.max(sunk, 0.6f * split), plate = 1f - deep;
            // Thin scales, one over the other, each ending in a ragged edge.
            float  scales = 2.4f * (Noise(bent, new int2(10, 11), 4) + 0.6f * Noise(bent, new int2(24, 24), 12) + 0.45f * Noise(at, new int2(52, 50), 13) + 0.2f * fine) + 1.2f * own + 0.7f * part + 8f;
            float  rise   = math.frac(scales), scale = math.floor(scales) + math.smoothstep(0f, 0.14f, rise), lip = math.saturate(1f - rise / 0.2f);
            height = -0.016f * deep + plate * 0.0026f * (scale - 8f) + 0.0016f * rough + 0.0013f * fine + 0.0011f * grain;
            light  = math.lerp(1f, 0.26f, deep) * (1f + plate * (0.10f * own + 0.10f * (scale - 8f) - 0.34f * lip)) * (1f + 0.22f * grain + 0.14f * fine + 0.12f * rough);
            light  = math.max(light, 0.1f);
        }

        // How far down in the furrows between plates, 0 to 1: cells of a jittered grid that repeats, and a number of the
        // cell's own, -1 to 1. A furrow is as wide and deep as it runs up the stem, and a crack across it is neither.
        static float Plates(float2 at, int2 cells, uint seed, float wider, out float own)
        {
            float2 p = at * cells, size = new float2(Metres, 2f * Metres) / cells;
            int2   c = (int2)math.floor(p), best = 0;
            float2 centre = 0f; float nearest = float.MaxValue, sunk = 0f;
            for (int y = -2; y <= 2; y++)
            for (int x = -2; x <= 2; x++)
            {
                float2 q = Seed(c + new int2(x, y), cells, seed);
                float  d = math.distancesq(p, q);
                if (d < nearest) { nearest = d; centre = q; best = c + new int2(x, y); }
            }
            for (int y = -2; y <= 2; y++)
            for (int x = -2; x <= 2; x++)
            {
                int2 o = best + new int2(x, y);
                if (math.all(o == best)) continue;
                float2 to   = Seed(o, cells, seed) - centre, line = math.normalize(to) / size;
                float  edge = math.dot(0.5f * to + centre - p, math.normalize(to)) / math.length(line), up = math.abs(math.normalize(line).x);
                float  down = math.saturate(1f - edge / (math.lerp(0.007f, 0.020f, up) * wider));
                sunk = math.max(sunk, down * down * (3f - 2f * down) * math.lerp(0.45f, 1f, up));
            }
            own = Hash(best, cells, seed + 5u).x * 2f - 1f;
            return sunk;
        }

        static float2 Hash(int2 c, int2 cells, uint seed)
        {
            c = (c % cells + cells) % cells;
            return Unity.Mathematics.Random.CreateFromIndex((uint)(c.x + c.y * 4099) + seed * 15485863u).NextFloat2();
        }

        // Every other row half a cell along, as plates lie, so the rows must be even in number to repeat.
        static float2 Seed(int2 c, int2 cells, uint seed) => c + new float2((c.y & 1) * 0.5f, 0f) + 0.15f + 0.7f * Hash(c, cells, seed);

        // Gradient noise that repeats, about -1 to 1.
        static float Noise(float2 at, int2 cells, uint seed)
        {
            float2 p = at * cells; int2 c = (int2)math.floor(p); float2 f = p - c, w = f * f * f * (f * (f * 6f - 15f) + 10f);
            float G(int x, int y)
            {
                math.sincos(Hash(c + new int2(x, y), cells, seed + 100u).x * 2f * math.PI, out float s, out float k);
                return math.dot(new float2(k, s), f - new float2(x, y));
            }
            return 1.5f * math.lerp(math.lerp(G(0, 0), G(1, 0), w.x), math.lerp(G(0, 1), G(1, 1), w.x), w.y);
        }
    }
}
