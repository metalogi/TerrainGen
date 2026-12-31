using System.Diagnostics;
using NUnit.Framework;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Sonoma.Core.Generation;
using Sonoma.Core.Quadtree;
using Sonoma.Core.Surface;

namespace Sonoma.Tests
{
    // The shader's half of the biome classifier (SonomaBiomes.hlsl; Docs/M7_Content_Plan.md, C1), drawn
    // on the GPU and held to Biomes.Classify, which the jobs run. Editor-only.
    public class BiomeShaderTests
    {
        const string ProbeShader = "Assets/Tests/EditMode/SonomaBiomeProbe.shader";
        const int    Probes      = 256;

        static MacroParams Params(params BiomeConfig[] biomes)
        {
            var s  = SurfaceDef.CubeSphere(6371000.0);
            var hp = HeightParams.Create(s, 33, 0.0, 20, 1000f, 0.5f, 2f, 42u);
            return MacroParams.Create(s, hp, new MacroConfig
            {
                LevelCount = 1, Persistence = 0.5f, Biomes = biomes, BiomeSharpness = MacroTests.BiomeSharpness,
                TemperatureScale = MacroTests.TemperatureScale, MoistureScale = MacroTests.MoistureScale,
            });
        }

        internal static void Push(Material m, in MacroParams p)
        {
            var temperature = new Vector4[Biomes.MaxBiomes / 4];
            var moisture    = new Vector4[Biomes.MaxBiomes / 4];
            var colours     = new Vector4[Biomes.MaxBiomes];
            TerrainRoot.PushedBiomeTable(p, temperature, moisture, out Vector4 table);
            for (int b = 0; b < Biomes.MaxBiomes; b++) colours[b] = Colour(b);
            m.SetVectorArray("_SonomaBiomeTemperature", temperature);
            m.SetVectorArray("_SonomaBiomeMoisture", moisture);
            m.SetVectorArray("_SonomaBiomeColors", colours);
            m.SetVector("_SonomaBiomeParams", table);
        }

        static Vector4 Colour(int b) => new Vector4(0.1f + 0.1f * b, 0.9f - 0.1f * b, (b & 1) == 0 ? 0.2f : 0.7f, 1f);

        static Material Probe()
        {
            var shader = AssetDatabase.LoadAssetAtPath<Shader>(ProbeShader);
            Assert.IsNotNull(shader, $"{ProbeShader} is missing");
            Assert.IsFalse(ShaderUtil.ShaderHasError(shader), "the probe shader has an error");
            return new Material(shader);
        }

        // The bytes the mesh job writes go through the shader's unpack and classifier and come out as
        // Biomes.Classify's weights: at the shipped eight, and at three, whose empty slots must weigh
        // nothing. The colour is their blend.
        [Test]
        public void TheShaderClassifiesAsTheJobsDo()
        {
            var material = Probe();
            var target   = new RenderTexture(4 * Probes, 1, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
            var read     = new Texture2D(4 * Probes, 1, TextureFormat.RGBAFloat, false, true);
            try
            {
                var some = new BiomeConfig[3];
                System.Array.Copy(MacroTests.BiomeConfigs, some, 3);
                foreach (var p in new[] { Params(MacroTests.BiomeConfigs), Params(some) })
                {
                    Push(material, p);
                    var rng     = new Unity.Mathematics.Random(0xB10u);
                    var climate = new float2[Probes];
                    var bytes   = new Vector4[Probes];
                    for (int k = 0; k < Probes; k++)
                    {
                        // Each biome's own centre, then anywhere, off the range included.
                        climate[k] = k < p.BiomeCount
                            ? new float2(p.BiomeTemperature[k >> 2][k & 3], p.BiomeMoisture[k >> 2][k & 3])
                            : new float2(rng.NextFloat(-100f, 70f), rng.NextFloat(-0.1f, 1.1f));
                        uint u = Biomes.PackClimate(climate[k].x, climate[k].y);
                        bytes[k] = new Vector4(u & 0xFF, (u >> 8) & 0xFF, (u >> 16) & 0xFF, u >> 24) / 255f;
                    }
                    material.SetVectorArray("_ProbeBytes", bytes);
                    Draw(material, target, 0, 1);

                    var before = RenderTexture.active;
                    RenderTexture.active = target;
                    read.ReadPixels(new Rect(0, 0, 4 * Probes, 1), 0, 0);
                    RenderTexture.active = before;

                    float worst = 0f, worstColour = 0f, worstClimate = 0f;
                    for (int k = 0; k < Probes; k++)
                    {
                        Vector4 Out(int o) => read.GetPixel(4 * k + o, 0);
                        float2 there = Biomes.UnpackClimate(Biomes.PackClimate(climate[k].x, climate[k].y));
                        var    want  = Biomes.Classify(there.x, there.y, p);
                        Vector4 low = Out(0), high = Out(1), colour = Out(2), got = Out(3);
                        float3 blend = 0f;
                        for (int b = 0; b < Biomes.MaxBiomes; b++)
                        {
                            worst = math.max(worst, math.abs(want[b] - (b < 4 ? low[b] : high[b - 4])));
                            Vector4 c = Colour(b);
                            blend += want[b] * new float3(c.x, c.y, c.z);
                        }
                        worstColour  = math.max(worstColour, math.cmax(math.abs(blend - new float3(colour.x, colour.y, colour.z))));
                        worstClimate = math.max(worstClimate, math.max(math.abs(got.x - there.x) / Biomes.TemperatureSpan, math.abs(got.y - there.y)));
                    }
                    TestContext.WriteLine($"{p.BiomeCount} biomes: weights within {worst:E2}, colour {worstColour:E2}, climate {worstClimate:E2}");
                    Assert.Less(worstClimate, 1e-5f, "the shader unpacks another climate");
                    Assert.Less(worst, 2e-3f, "the shader's weights are not Biomes.Classify's");
                    Assert.Less(worstColour, 2e-3f, "the shader's colour is not the weights' blend");
                }
            }
            finally
            {
                Object.DestroyImmediate(material);
                target.Release();
                Object.DestroyImmediate(target);
                Object.DestroyImmediate(read);
            }
        }

        static void Draw(Material material, RenderTexture target, int pass, int times)
        {
            using var cmd = new CommandBuffer { name = "Biome probe" };
            cmd.SetRenderTarget(target);
            cmd.ClearRenderTarget(false, true, Color.clear);
            for (int k = 0; k < times; k++) cmd.DrawProcedural(Matrix4x4.identity, material, pass, MeshTopology.Triangles, 3);
            Graphics.ExecuteCommandBuffer(cmd);
        }

        // C1's price, measured rather than argued: a full-screen 4K pass classifying eight biomes per
        // fragment against one blending eight weights it is given. Times 200 of each, blended so none
        // is skipped, ended by reading a pixel back so the GPU has finished. A figure to read, not a
        // pin: it only fails if the classifier costs more than a millisecond at 4K.
        [Test, Explicit("A GPU timing: run by name with SONOMA_MEASURE=1.")]
        public void TheClassifierIsCheap()
        {
            ContinentTests.MeasuringToolsOnly();
            const int W = 3840, H = 2160, Passes = 200;
            var material = Probe();
            var target   = new RenderTexture(W, H, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
            var read     = new Texture2D(1, 1, TextureFormat.RGBAHalf, false, true);
            try
            {
                Push(material, Params(MacroTests.BiomeConfigs));
                double Time(int pass)
                {
                    double best = double.PositiveInfinity;
                    for (int k = 0; k < 5; k++)
                    {
                        Sync(target, read);
                        var clock = Stopwatch.StartNew();
                        Draw(material, target, pass, Passes);
                        Sync(target, read);
                        best = math.min(best, clock.Elapsed.TotalMilliseconds);
                    }
                    return best / Passes;
                }
                Time(1);
                double classify = Time(1), blend = Time(2);
                TestContext.WriteLine($"{SystemInfo.graphicsDeviceName}, 4K, a pass: classifying {classify:F3} ms, " +
                                      $"blending given weights {blend:F3} ms, so C1 costs {classify - blend:F3} ms");
                Assert.Less(classify - blend, 1.0, "classifying per fragment costs over a millisecond at 4K");
            }
            finally
            {
                Object.DestroyImmediate(material);
                target.Release();
                Object.DestroyImmediate(target);
                Object.DestroyImmediate(read);
            }
        }

        static void Sync(RenderTexture target, Texture2D read)
        {
            var before = RenderTexture.active;
            RenderTexture.active = target;
            read.ReadPixels(new Rect(0, 0, 1, 1), 0, 0);
            RenderTexture.active = before;
        }
    }
}
