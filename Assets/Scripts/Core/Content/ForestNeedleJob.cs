using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Sonoma.Core.Content
{
    // Picks the cushions near the camera and in view, whose needles are drawn this frame (ForestNeedles), nearest
    // trees first, so that near needles hide far ones and it is the far ones that go if there are too many.
    //
    // Where a cushion is here leaves out the ground's morph, which near the camera is next to nothing, and the wind. So
    // everything is given Slack; the shader goes by the true places.
    [BurstCompile(CompileSynchronously = true)]
    public struct ForestNeedleJob : IJob
    {
        public const float Slack = 1f;

        public float3 Camera;        // render space
        public float  Reach, Sway;
        public int    Drawn;
        [ReadOnly] public NativeArray<float4>         Planes;      // six, inward
        [ReadOnly] public NativeArray<int>            DrawnSlots;
        [ReadOnly] public NativeArray<float4>         Positions;   // chunks', render space, by slot
        [ReadOnly] public NativeArray<ScatterRange>   Ranges;      // in tiles, by slot
        [ReadOnly] public NativeArray<uint>           Regions;     // the chunk's sixteenths to draw, by slot
        [ReadOnly] public NativeArray<ForestCullTile> CullTiles;
        [ReadOnly] public NativeArray<ForestTile>     Tiles;
        [ReadOnly] public NativeArray<ForestTree>     Trees;       // 64 to a tile
        [ReadOnly] public NativeArray<ForestTuft>     Tufts;       // the mesh's, tree by tree
        [ReadOnly] public NativeArray<int>            First;       // where each tree's start
        [ReadOnly] public NativeArray<float4>         Balls;       // round each of the mesh's trees' cushions and their needles

        public NativeArray<Near> Nearest;                 // scratch
        public NativeArray<uint> Picked;                  // scratch, as long as Visible
        public NativeArray<byte> PickedGroup;
        [WriteOnly] public NativeArray<uint> Visible;     // tile 16 bits, cushion 16
        // instanceCount and startInstance are filled in; the mesh's own fields are the caller's.
        public NativeArray<GraphicsBuffer.IndirectDrawIndexedArgs> Args;
        [WriteOnly] public NativeArray<int> Total;

        public struct Near : System.IComparable<Near>
        {
            public float Away;
            public int   Tree;           // in Trees
            public float3 Chunk;
            public bool  Whole;          // all of it in view and within the reach
            public int CompareTo(Near other) => Away != other.Away ? Away.CompareTo(other.Away) : Tree.CompareTo(other.Tree);
        }

        public void Execute()
        {
            // The four sides of the view. Nothing near enough for needles is past the far plane, and the near one hides little.
            var sides = math.transpose(new float4x4(Planes[0], Planes[1], Planes[2], Planes[3]));
            int near  = 0;
            for (int d = 0; d < Drawn; d++)
            {
                int    slot  = DrawnSlots[d];
                uint   part  = Regions[slot];
                var    range = Ranges[slot];
                float3 chunk = Positions[slot].xyz;
                if (math.distance(chunk + range.Centre, Camera) - range.Radius > Reach) continue;
                for (int i = range.Start; i < range.Start + range.Count; i++)
                {
                    var cull = CullTiles[i];
                    if ((cull.Regions & part) == 0u || math.distance(chunk + cull.Centre, Camera) - cull.Radius > Reach || !(Inside(sides, chunk + cull.Centre) >= -(cull.Radius + Sway))) continue;
                    var tile = Tiles[i];
                    for (int k = 0; k < ForestTile.Trees; k++)
                    {
                        var tree = Trees[i * ForestTile.Trees + k];
                        if (!tree.Stands || (part >> tree.Region & 1u) == 0u || near == Nearest.Length) continue;
                        var    ball   = Balls[k];
                        float3 at     = chunk + Axes(tile, tree, out float3x3 axes) + math.mul(axes, ball.xyz);
                        float  radius = ball.w * tree.Size + Sway + Slack, away = math.distance(at, Camera) - radius, inside = Inside(sides, at);
                        if (away > Reach || !(inside >= -radius)) continue;
                        Nearest[near++] = new Near { Away = away, Tree = i * ForestTile.Trees + k, Chunk = chunk, Whole = inside >= radius && away + 2f * radius <= Reach };
                    }
                }
            }
            Nearest.GetSubArray(0, near).Sort();

            // Squared, and with the slack, which is towards more cards rather than fewer.
            float all = math.square(Reach + Slack), end0 = math.square(Reach * ForestNeedles.End0 + Slack), end1 = math.square(Reach * ForestNeedles.End1 + Slack);
            int3  counts = 0;
            int   picked = 0;
            for (int i = 0; i < near && picked < Picked.Length; i++)
            {
                var    n    = Nearest[i];
                var    tree = Trees[n.Tree];
                int    tile = n.Tree / ForestTile.Trees, k = n.Tree % ForestTile.Trees;
                float3 foot = n.Chunk + Axes(Tiles[tile], tree, out float3x3 axes);
                int    last = math.min(First[k + 1], First[k] + Picked.Length - picked);
                for (int t = First[k]; t < last; t++)
                {
                    var    tuft = Tufts[t];
                    float3 at   = foot + math.mul(axes, tuft.At);
                    float  away = math.distancesq(at, Camera);
                    if (!n.Whole && (away > all || !(Inside(sides, at) >= -(tuft.Radius * ForestNeedles.Spread * tree.Size + Sway + Slack)))) continue;
                    int group = math.select(0, 1, away >= end0) + math.select(0, 1, away >= end1);
                    Picked[picked]        = (uint)tile | (uint)t << 16;
                    PickedGroup[picked++] = (byte)group;
                    counts[group]++;
                }
            }

            var next = new int3(0, counts.x, counts.x + counts.y);
            for (int g = 0; g < ForestNeedles.Groups; g++)
            {
                var a = Args[g];
                a.startInstance = (uint)next[g];
                a.instanceCount = (uint)counts[g];
                Args[g] = a;
            }
            for (int i = 0; i < picked; i++) Visible[next[PickedGroup[i]]++] = Picked[i];
            Total[0] = picked;
        }

        // A tree's foot, chunk-local, and its axes times its size, as SonomaPlaceTree has them unmorphed.
        static float3 Axes(in ForestTile tile, in ForestTree tree, out float3x3 axes)
        {
            math.sincos(tree.Turn * 2f * math.PI, out float s, out float c);
            axes = new float3x3(tile.East * c + tile.North * s, tile.Up, tile.North * c - tile.East * s) * tree.Size;
            return tile.Local(tree.At);
        }

        // How far inside the nearest side a point is.
        static float Inside(in float4x4 sides, float3 at) => math.cmin(sides.c0 * at.x + sides.c1 * at.y + sides.c2 * at.z + sides.c3);
    }
}
