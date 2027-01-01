using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Sonoma.Core.Content
{
    // Which cells the compute shader is to look at (Docs/M7_Content_Plan.md, M7g, H3): the blocks of the drawn chunks that
    // something grows on, near enough and in view, as groups of 8 x 8 cells.
    [BurstCompile(CompileSynchronously = true)]
    public struct GrassCullJob : IJob
    {
        public const int MostGroups = 65535;     // to a dispatch

        public float3 Camera;
        public float  Reach, Tall;               // metres; Tall is the furthest a plant is from its foot
        public int    Drawn, CellDepth;

        [ReadOnly] public NativeArray<float4> Planes, Positions;     // inwards; by slot, render space and depth
        [ReadOnly] public NativeArray<int>    DrawnSlots, PlaceOf;   // PlaceOf: its place on the GPU, by slot
        [ReadOnly] public NativeArray<uint>   Regions;               // by slot, a bit for each block that is drawn
        [ReadOnly] public NativeArray<float4> Blocks;                // 16 a place, chunk-local, radius 0 for bare

        // A group is its chunk's place in 16 bits, and its column and row there in 8 each.
        public NativeArray<uint> Groups;
        public NativeArray<int>  Total;

        public void Execute()
        {
            const int Side = GrassParams.Blocks;
            int count = 0;
            for (int d = 0; d < Drawn; d++)
            {
                int    slot   = DrawnSlots[d], place = PlaceOf[slot];
                float4 at     = Positions[slot];
                int    to     = (1 << (CellDepth - (int)at.w)) / (Side * GrassParams.Group);     // groups to a block's side
                uint   region = Regions[slot];
                for (int b = 0; b < Side * Side; b++)
                {
                    float4 block = Blocks[place * Side * Side + b];
                    if (block.w <= 0f || (region >> b & 1u) == 0u) continue;
                    float3 centre = at.xyz + block.xyz;
                    float  radius = block.w + Tall;
                    if (math.distancesq(centre, Camera) > (Reach + radius) * (Reach + radius) || !Inside(centre, radius)) continue;
                    if (count + to * to > Groups.Length) break;
                    int2 from = new int2(b % Side, b / Side) * to;
                    for (int y = 0; y < to; y++)
                    for (int x = 0; x < to; x++)
                        Groups[count++] = (uint)place | (uint)(from.x + x) << 16 | (uint)(from.y + y) << 24;
                }
            }
            Total[0] = count;
        }

        bool Inside(float3 centre, float radius)
        {
            for (int p = 0; p < 6; p++)
                if (math.dot(Planes[p].xyz, centre) + Planes[p].w < -radius) return false;
            return true;
        }
    }
}
