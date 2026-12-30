using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Sonoma.Core.Content
{
    // A chunk's rocks: where they are in the instance buffer and the sphere round them.
    public struct ScatterRange
    {
        public int    Start, Count;
        public float3 Centre;        // chunk-local
        public float  Radius;
    }

    // What the culling needs of a layer.
    public struct ScatterCullLayer
    {
        public float  DrawPerSize;   // metres of distance to a metre of size, past which a rock is not drawn
        public float3 LodPerSize;    // and at which each level gives way to the next; huge past the last
        public int    Lods;
        public int    FirstGroup;    // groups run by variant, then level
    }

    // Picks what is drawn this frame, of every layer at once: the drawn chunks whose sphere the camera
    // sees, their rocks one by one, each with a level by its distance over its size. Rocks near enough
    // to cast a shadow into view go into a second set of groups, whichever way the camera faces, so
    // that only those are drawn into the shadow maps.
    //
    // Visible is the instance indices, group by group, with a shrink in the top bits: a rock dwindles to
    // nothing over the last of its range rather than going out. The shrink is worked out here because
    // the shadow pass has no camera position it can trust (SonomaCommon.hlsl).
    [BurstCompile(CompileSynchronously = true)]
    public struct ScatterCullJob : IJob
    {
        public const int   IndexBits = 20, ShrinkSteps = (1 << (32 - IndexBits)) - 1;
        public const float ShrinkOver = 0.15f;

        public float3 Camera;        // render space
        public float  ShadowDistance;
        public int    Drawn, Groups;
        [ReadOnly] public NativeArray<float4>              Planes;      // six, inward
        [ReadOnly] public NativeArray<int>                 DrawnSlots;
        [ReadOnly] public NativeArray<float4>              Positions;   // chunks', render space, by slot
        [ReadOnly] public NativeArray<ScatterRange>        Ranges;      // by slot
        [ReadOnly] public NativeArray<ScatterCullInstance> Instances;
        [ReadOnly] public NativeArray<ScatterCullLayer>    Layers;

        public NativeArray<uint>   Picked;                  // scratch, as long as Visible
        public NativeArray<ushort> PickedGroup;
        [WriteOnly] public NativeArray<uint> Visible;
        // instanceCount and startInstance are filled in; the mesh's own fields are the caller's.
        public NativeArray<GraphicsBuffer.IndirectDrawIndexedArgs> Args;
        [WriteOnly] public NativeArray<int> Total;

        public void Execute()
        {
            for (int g = 0; g < 2 * Groups; g++) { var a = Args[g]; a.instanceCount = 0; Args[g] = a; }

            int picked = 0;
            for (int d = 0; d < Drawn; d++)
            {
                int    slot   = DrawnSlots[d];
                var    range  = Ranges[slot];
                float3 chunk  = Positions[slot].xyz;
                float  away   = math.distance(chunk + range.Centre, Camera);
                bool   seen   = Inside(chunk + range.Centre, range.Radius);
                if (!seen && away - range.Radius > ShadowDistance) continue;

                for (int i = range.Start; i < range.Start + range.Count; i++)
                {
                    var    r        = Instances[i];
                    float3 at       = chunk + r.Centre;
                    float  distance = math.distance(at, Camera);
                    var    layer    = Layers[r.LayerVariant >> 8];
                    float  limit    = layer.DrawPerSize * r.Size;
                    // They come furthest seen first: with the whole chunk beyond this one's distance, it is
                    // beyond the rest's too.
                    if (away - range.Radius >= limit) break;
                    if (distance >= limit) continue;
                    bool casts = distance - r.Reach < ShadowDistance;
                    if (!casts && !Inside(at, r.Reach)) continue;
                    if (picked == Picked.Length) break;

                    float per = distance / r.Size;
                    int   lod = math.min(math.csum(math.select(int3.zero, new int3(1), per > layer.LodPerSize)), layer.Lods - 1);
                    int   group = layer.FirstGroup + (r.LayerVariant & 255) * layer.Lods + lod + (casts ? 0 : Groups);
                    float shrink = math.saturate((limit - distance) / (ShrinkOver * limit));
                    Picked[picked]      = (uint)i | ((uint)math.ceil(shrink * ShrinkSteps) << IndexBits);
                    PickedGroup[picked] = (ushort)group;
                    picked++;
                    var a = Args[group]; a.instanceCount++; Args[group] = a;
                }
            }

            uint start = 0;
            for (int g = 0; g < 2 * Groups; g++)
            {
                var a = Args[g];
                a.startInstance = start;
                start += a.instanceCount;
                a.instanceCount = 0;
                Args[g] = a;
            }
            for (int k = 0; k < picked; k++)
            {
                var a = Args[PickedGroup[k]];
                Visible[(int)(a.startInstance + a.instanceCount)] = Picked[k];
                a.instanceCount++;
                Args[PickedGroup[k]] = a;
            }
            Total[0] = picked;
        }

        bool Inside(float3 centre, float radius)
        {
            for (int p = 0; p < 6; p++)
                if (math.dot(Planes[p].xyz, centre) + Planes[p].w < -radius) return false;
            return true;
        }
    }
}
