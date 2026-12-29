using System;
using System.IO;
using System.Threading.Tasks;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using Sonoma.Core.Generation;
using Sonoma.Core.Surface;
using Sonoma.Systems.Configuration;

// The biome and cover images of MacroMapExport (Docs/M7_Content_Plan.md, M7b), and the land's share
// of each biome in the console. Every pixel is a SurfaceSite, the route the sample jobs take, at the
// deepest depth and with no lighting, so what is tuned here is what the chunks carry.
//
//   <scene>_biomes.png   the biomes' colours as the terrain shader blends them, by the climate at
//                        the ground, the sea in flat blue
//   <scene>_forest.png   forest density, black to green
//   <scene>_rock.png     bare rock, black to white
//   <scene>_grass.png    grass, black to yellow
//   <scene>_cover.png    a close-up at a treeline, two panels: the biome colours hillshaded, and the
//                        same with rock, grass and forest laid over them
static class CoverMapExport
{
    const int    PatchPixels = 720;
    const double PatchSize   = 20000.0;   // metres across, or a quarter of a root quad if that is less

    static readonly float3 SeaColour = new float3(0.05f, 0.16f, 0.30f);

    internal static void Write(SurfaceDef s, RootQuad[] roots, HeightParams hp, MacroParams mp, MacroLayerSettings settings,
                               float4[] texels, float2[] drainage, int maxDepth, bool hasSea, double sea,
                               int tile, int w, int h, string folder, string scene)
    {
        if (mp.BiomeCount == 0) return;
        var reader = new ArrayMacroTexels(texels, drainage);
        var colour = new float3[Biomes.MaxBiomes];
        for (int b = 0; b < mp.BiomeCount; b++)
        {
            Color c = settings.Biomes[b].Color;
            colour[b] = new float3(c.r, c.g, c.b);
        }
        double level = hasSea ? sea : double.NegativeInfinity;

        int n     = tile - 1;
        var sites = new SurfaceSite[w * h];
        var drawn = new bool[w * h];
        for (int q = 0; q < roots.Length; q++)
        {
            EditorUtility.DisplayProgressBar("Export Macro Maps", $"Biomes and cover, root quad {q + 1} of {roots.Length}",
                                             (q + 1f) / roots.Length);
            MacroMapExport.Place(s, q, out int tx, out int ty);
            int quad = q;
            Parallel.For(0, n + 1, j =>
            {
                for (int i = 0; i <= n; i++)
                {
                    int at    = (ty * tile + j) * w + tx * tile + i;
                    drawn[at] = true;
                    sites[at] = Site(s, roots, hp, mp, reader, quad, i / (double)n, j / (double)n, maxDepth);
                }
            });
        }

        void Image(string name, Func<SurfaceSite, float3> pixel)
        {
            var pixels = new Color32[w * h];
            for (int k = 0; k < pixels.Length; k++)
                pixels[k] = !drawn[k]                 ? new Color32(40, 40, 40, 255)
                          : sites[k].Height <= level  ? MacroMapExport.Pixel(SeaColour)
                          :                             MacroMapExport.Pixel(pixel(sites[k]));
            Save(pixels, w, h, Path.Combine(folder, $"{scene}_{name}.png"));
        }
        Image("biomes", x => Blend(x.Weights, colour));
        Report(s, roots[0], mp, settings, sites, level, tile, w, h, scene);
        if (!mp.Cover.Enabled) return;
        Image("forest", x => x.Cover.x * new float3(0.35f, 1f, 0.35f));
        Image("rock",   x => new float3(x.Cover.y));
        Image("grass",  x => x.Cover.z * new float3(1f, 0.9f, 0.3f));
        WritePatch(s, roots, hp, mp, reader, colour, sites, drawn, level, maxDepth, tile, w, folder, scene);
    }

    static SurfaceSite Site(in SurfaceDef s, RootQuad[] roots, in HeightParams hp, in MacroParams mp, ArrayMacroTexels reader,
                            int quad, double u, double v, int maxDepth)
        => SurfaceSite.At(reader, mp, hp, quad, u, v, SurfaceMath.SurfacePoint(s, roots[quad], u, v), maxDepth,
                          hp.MaxOctave(maxDepth), false);

    static float3 Blend(in BiomeWeights w, float3[] colour)
    {
        float3 sum = 0f;
        for (int b = 0; b < Biomes.MaxBiomes; b++) sum += w[b] * colour[b];
        return sum;
    }

    // The land by area: its biomes, its temperature, and its mean cover.
    static void Report(in SurfaceDef s, in RootQuad root, in MacroParams mp, MacroLayerSettings settings, SurfaceSite[] sites,
                       double level, int tile, int w, int h, string scene)
    {
        double[] area  = ContinentMap.AreaTable(s, root, tile - 1);
        var      share = new double[Biomes.MaxBiomes];
        double   land = 0.0, temperature = 0.0, moisture = 0.0;
        double3  cover = 0.0;
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            SurfaceSite site = sites[y * w + x];
            if (site.Weights.Sum == 0f || site.Height <= level) continue;   // no face there, or sea
            double a = area[(y % tile) * tile + x % tile];
            land        += a;
            temperature += a * site.Temperature;
            moisture    += a * site.Moisture;
            cover       += a * (double3)site.Cover;
            for (int b = 0; b < mp.BiomeCount; b++) share[b] += a * site.Weights[b];
        }
        if (land == 0.0) return;
        string biomes = "";
        for (int b = 0; b < mp.BiomeCount; b++) biomes += $"{settings.Biomes[b].name} {share[b] / land:P0}, ";
        cover /= land;
        Debug.Log($"[MacroMapExport] {scene} land: {biomes}mean {temperature / land:F1} C, moisture {moisture / land:F2}; " +
                  $"mean forest {cover.x:P0}, rock {cover.y:P0}, grass {cover.z:P0}.");
    }

    // Two panels round a texel near the middle of the treeline, in country the biomes would forest were
    // it warmer and as mountainous as there is: valleys forested, tops bare, if the fields work.
    static void WritePatch(SurfaceDef s, RootQuad[] roots, HeightParams hp, MacroParams mp, ArrayMacroTexels reader,
                           float3[] colour, SurfaceSite[] sites, bool[] drawn, double level, int maxDepth, int tile, int w,
                           string folder, string scene)
    {
        float middle = 0.5f * (mp.Cover.TreelineCold + mp.Cover.TreelineWarm);
        int    n = tile - 1, best = -1, bestQuad = 0, bi = 0, bj = 0;
        double score = double.NegativeInfinity;
        for (int q = 0; q < roots.Length; q++)
        {
            MacroMapExport.Place(s, q, out int tx, out int ty);
            for (int j = n / 8; j <= n - n / 8; j++)
            for (int i = n / 8; i <= n - n / 8; i++)
            {
                int k = (ty * tile + j) * w + tx * tile + i;
                if (!drawn[k] || sites[k].Height <= level + 200.0) continue;
                double relief = math.max(math.max(sites[k - 1].Height, sites[k + 1].Height), math.max(sites[k - w].Height, sites[k + w].Height))
                              - math.min(math.min(sites[k - 1].Height, sites[k + 1].Height), math.min(sites[k - w].Height, sites[k + w].Height));
                double x = sites[k].Weights.Blend(mp.Cover.Forest) - 0.1 * math.abs(sites[k].Temperature - middle)
                         + math.saturate(relief / (0.2 * hp.HeightScale));
                if (x <= score) continue;
                score = x; best = k; bestQuad = q; bi = i; bj = j;
            }
        }
        if (best < 0) return;

        double edge  = hp.S0 / math.sqrt(2.0);
        double size  = math.min(PatchSize, 0.25 * edge), half = 0.5 * size / edge;
        double u0    = bi / (double)n - half, v0 = bj / (double)n - half, step = 2.0 * half / (PatchPixels - 1);
        var    patch = new SurfaceSite[PatchPixels * PatchPixels];
        int    quad  = bestQuad;
        Parallel.For(0, PatchPixels, y =>
        {
            for (int x = 0; x < PatchPixels; x++)
                patch[y * PatchPixels + x] = Site(s, roots, hp, mp, reader, quad, u0 + x * step, v0 + y * step, maxDepth);
        });

        const int Gap = 8;
        int       width  = 2 * PatchPixels + Gap;
        var       pixels = new Color32[width * PatchPixels];
        Array.Fill(pixels, new Color32(40, 40, 40, 255));
        double metres = size / (PatchPixels - 1), high = double.NegativeInfinity, low = double.PositiveInfinity;
        for (int y = 0; y < PatchPixels; y++)
        for (int x = 0; x < PatchPixels; x++)
        {
            SurfaceSite c = patch[y * PatchPixels + x];
            high = math.max(high, c.Height);
            low  = math.min(low, c.Height);
            // Lit from the upper left at 45 degrees, unexaggerated.
            int    x1 = math.min(x + 1, PatchPixels - 1), y1 = math.min(y + 1, PatchPixels - 1);
            double dx = (patch[y * PatchPixels + x1].Height - c.Height) / metres;
            double dy = (patch[y1 * PatchPixels + x].Height - c.Height) / metres;
            float  lit = (float)math.max(0.15, math.dot(math.normalize(new double3(-dx, -dy, 1.0)),
                                                        math.normalize(new double3(-1.0, 1.0, 1.4))));
            float3 ground = c.Height <= level ? SeaColour : Blend(c.Weights, colour);
            float3 grown  = ground;
            if (c.Height > level)
            {
                grown = math.lerp(grown, new float3(0.42f, 0.40f, 0.38f), c.Cover.y);
                grown = math.lerp(grown, new float3(0.45f, 0.55f, 0.20f), 0.7f * c.Cover.z);
                grown = math.lerp(grown, new float3(0.05f, 0.17f, 0.06f), c.Cover.x);
            }
            pixels[y * width + x]                     = MacroMapExport.Pixel(ground * lit * 1.2f);
            pixels[y * width + PatchPixels + Gap + x] = MacroMapExport.Pixel(grown * lit * 1.2f);
        }
        Save(pixels, width, PatchPixels, Path.Combine(folder, $"{scene}_cover.png"));
        Debug.Log($"[MacroMapExport] {scene} cover close-up: quad {quad}, u {bi / (double)n:F3}, v {bj / (double)n:F3}, " +
                  $"{size / 1000.0:F1} km across, {low:F0} to {high:F0} m, {sites[best].Temperature:F1} C at its centre.");
    }

    static void Save(Color32[] pixels, int w, int h, string path)
    {
        var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
        try
        {
            tex.SetPixels32(pixels);
            tex.Apply();
            File.WriteAllBytes(path, tex.EncodeToPNG());
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(tex);
        }
    }
}
