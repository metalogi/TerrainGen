using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

namespace Sonoma.Core.Rendering
{
    // The large soft bumps the ground's light has (Docs/M7_Content_Plan.md, M7d): the slope of gradient
    // noise over a cube of space, baked once into a small texture that SonomaGround.hlsl reads at three
    // sizes. Working the noise out for every pixel looked the same and cost 0.9 to 1.6 ms at 4K, against 0.05 to 0.25.
    //
    // A cube and not a picture, so that nothing has to be laid over the ground and no face of a planet is
    // special. It repeats every Cells bumps, and its lattice is turned within the cube, so that neither the
    // repeat nor the lattice lines up with ground that faces along a world axis.
    [BurstCompile(CompileSynchronously = true)]
    public struct GroundBumpJob : IJobParallelFor
    {
        public const int   Size  = 64;      // texels along the cube
        public const int   Turn  = 5;
        public const int   Cells = 3 * Turn; // bumps along it
        public const float Range = 4f;      // the slope a texel's 1 stands for (SONOMA_BUMP_RANGE)

        [WriteOnly] public NativeArray<uint> Texels;

        // A turn whose entries are whole numbers over 3. Turn times three times it takes the cube's repeat to
        // whole cells, which is what lets the turned noise still meet itself at the cube's faces.
        static readonly int3x3 Rows = new int3x3(1, 2, 2, 2, 1, -2, 2, -2, 1);

        public void Execute(int i)
        {
            float3 at = (new float3(i % Size, i / Size % Size, i / (Size * Size)) + 0.5f) / Size;
            float3 s  = math.clamp(Slope(at) / Range, -1f, 1f);
            // Unsigned, with 128 for none: Unity averages a signed format's bytes as though they were not,
            // and every mip but the first came out steep and wrong.
            uint3  b  = (uint3)(math.round(s * 127f) + 128f);
            Texels[i] = b.x | b.y << 8 | b.z << 16 | 255u << 24;
        }

        // The slope at a point of the cube, 0..1 along each side, per bump.
        public static float3 Slope(float3 at)
        {
            float3 q    = math.mul((float3x3)Rows, at) * Turn;
            float3 cell = math.floor(q), f = q - cell;
            int3   c    = (int3)cell;
            float3 w    = f * f * f * (f * (f * 6f - 15f) + 10f);
            float3 dw   = 30f * f * f * (f * (f - 2f) + 1f);
            float3 sum  = 0f;
            for (int k = 0; k < 8; k++)
            {
                int3   o = new int3(k & 1, k >> 1 & 1, k >> 2);
                float3 g = Corner(c + o);
                float3 u = math.select(1f - w, w, o == 1), du = math.select(-dw, dw, o == 1);
                float  h = math.dot(g, f - o);
                sum += g * (u.x * u.y * u.z) + h * new float3(du.x * u.y * u.z, u.x * du.y * u.z, u.x * u.y * du.z);
            }
            return math.mul(math.transpose((float3x3)Rows), sum) / 3f;
        }

        // A corner's gradient, the same for every corner that is the same point of the repeating cube:
        // turned back, corners are whole ninths of a Turn-th of it.
        static float3 Corner(int3 n)
        {
            const int Whole = 9 * Turn;
            int3 t = math.mul(math.transpose(Rows), n) % Whole;
            t += math.select(int3.zero, Whole, t < 0);
            uint h = math.hash(t);
            return new float3(h & 1023u, h >> 10 & 1023u, h >> 20 & 1023u) / 511.5f - 1f;
        }

        public static Texture3D Bake()
        {
            var texture = new Texture3D(Size, Size, Size, GraphicsFormat.R8G8B8A8_UNorm, TextureCreationFlags.MipChain)
            {
                name = "Sonoma ground bumps", wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear,
                hideFlags = HideFlags.HideAndDontSave,
            };
            var texels = new NativeArray<uint>(Size * Size * Size, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
            try
            {
                new GroundBumpJob { Texels = texels }.Schedule(texels.Length, Size * Size).Complete();
                texture.SetPixelData(texels, 0);
                texture.Apply(true, true);
            }
            finally { texels.Dispose(); }
            return texture;
        }
    }
}
