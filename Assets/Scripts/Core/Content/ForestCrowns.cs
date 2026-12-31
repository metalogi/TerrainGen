using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Sonoma.Core.Content
{
    // The crowns the far ground is drawn with, past the last trees (Docs/M7_Content_Plan.md, M7e, amendment
    // 21): how high the forest stands over each point, 0..1, for SonomaForest.hlsl to look into. Baked once
    // into a small repeating texture.
    //
    // A cube and not a picture, as GroundBumpJob's is and for its reason: the ground cuts through it at any
    // angle, with nothing laid over it. So its crowns are round, and a cut through one is a crown again, lower
    // the further it is from its middle.
    [BurstCompile(CompileSynchronously = true)]
    public struct ForestCrownJob : IJobParallelFor
    {
        public const int   Size  = 64;      // texels along the cube
        public const int   Cells = 18;      // crowns along it
        public const float Reach = 0.9f;    // of a crown from its middle, in cells

        [WriteOnly] public NativeArray<float> Heights;

        public void Execute(int i)
        {
            float3 at   = (new float3(i % Size, i / Size % Size, i / (Size * Size)) + 0.5f) * ((float)Cells / Size);
            int3   cell = (int3)at;
            float  most = 0f;
            for (int z = -1; z <= 1; z++)
            for (int y = -1; y <= 1; y++)
            for (int x = -1; x <= 1; x++)
            {
                int3   c      = cell + new int3(x, y, z);
                // Not math.hash of the cell, which is linear in it: the crowns lay in rows.
                int3   w      = (c + Cells) % Cells;
                var    random = Unity.Mathematics.Random.CreateFromIndex((uint)(w.x + Cells * (w.y + Cells * w.z)));
                float3 middle = (float3)c + 0.5f + 0.8f * (random.NextFloat3() - 0.5f);
                float  top    = random.NextFloat(0.75f, 1f);
                most = math.max(most, top * (1f - math.distance(at, middle) / Reach));
            }
            Heights[i] = math.saturate(most);
        }

        // Each height as the share of the cube that is lower. So of any ground the share s has a texel over
        // 1 - s, and the shader can have as much of it under crowns as the canopy table says. Each mip is
        // ranked by itself: a mean of ranks crowds round a half, and the forest thinned out at every mip.
        [BurstCompile(CompileSynchronously = true)]
        struct RankJob : IJob
        {
            [ReadOnly]  public NativeArray<float> Heights;
            [WriteOnly] public NativeArray<byte>  Texels;

            public void Execute()
            {
                const int Bins = 4096;
                var below = new NativeArray<int>(Bins + 1, Allocator.Temp);
                for (int i = 0; i < Heights.Length; i++) below[(int)(Heights[i] * (Bins - 1)) + 1]++;
                for (int b = 0; b < Bins; b++) below[b + 1] += below[b];
                for (int i = 0; i < Heights.Length; i++)
                {
                    int b = (int)(Heights[i] * (Bins - 1));
                    Texels[i] = (byte)math.round(255f * 0.5f * (below[b] + below[b + 1]) / Heights.Length);
                }
            }
        }

        // The next mip's heights, over the last one's: a texel is written only after those it is made of are read.
        [BurstCompile(CompileSynchronously = true)]
        struct HalveJob : IJob
        {
            public NativeArray<float> Heights;
            public int Size;                    // the new mip's

            public void Execute()
            {
                int wide = 2 * Size;
                for (int z = 0, to = 0; z < Size; z++)
                for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++, to++)
                {
                    int   at  = 2 * (x + wide * (y + wide * z));
                    float sum = 0f;
                    for (int k = 0; k < 8; k++) sum += Heights[at + (k & 1) + wide * (k >> 1 & 1) + wide * wide * (k >> 2)];
                    Heights[to] = sum / 8f;
                }
            }
        }

        public static Texture3D Bake()
        {
            var texture = new Texture3D(Size, Size, Size, TextureFormat.R8, true)
            {
                name = "Sonoma forest crowns", wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear,
                hideFlags = HideFlags.HideAndDontSave,
            };
            var heights = new NativeArray<float>(Size * Size * Size, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
            var texels  = new NativeArray<byte>(heights.Length, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
            try
            {
                new ForestCrownJob { Heights = heights }.Schedule(heights.Length, Size * Size).Complete();
                for (int mip = 0, size = Size; size > 0; mip++, size >>= 1)
                {
                    int n = size * size * size;
                    if (mip > 0) new HalveJob { Heights = heights, Size = size }.Run();
                    new RankJob { Heights = heights.GetSubArray(0, n), Texels = texels.GetSubArray(0, n) }.Run();
                    texture.SetPixelData(texels, mip);
                }
                texture.Apply(false, true);
            }
            finally { heights.Dispose(); texels.Dispose(); }
            return texture;
        }
    }
}
