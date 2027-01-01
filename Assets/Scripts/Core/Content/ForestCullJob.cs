using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Sonoma.Core.Content
{
    // Picks the tiles of trees that are drawn this frame, each at every level that one of its trees may be at:
    // a tree changes level at its own distance, and the shader keeps it at the one level that is its own
    // (Docs/M7_Content_Plan.md, M7e, F7 and F8). There are two sets of groups. The first is the trees near enough to
    // cast a shadow and whose shadow may fall in view, for the shadow map alone, and at CastFrom at the
    // finest: a shadow does not show what the finest level has over the next, and every cascade draws them all.
    // The second is the trees in view, for the picture. So a near tree in view is in both.
    //
    // Visible is the tiles' indices, group by group, with the chunk's sixteenths to draw in the top bits.
    [BurstCompile(CompileSynchronously = true)]
    public struct ForestCullJob : IJob
    {
        public const int IndexBits = 16;
        // How far outside its shape a shadow may show, in metres: soft shadows are read a few texels round, and the
        // furthest cascade's are about 0.2 m.
        public const float Soft = 2f;

        public float3 Camera;        // render space
        public float  Range;         // no tile that is further whole is drawn
        public float  ShadowReach;   // no tile that is further whole casts
        public float  Sway;          // how far the wind may move a tree out of its tile's sphere
        public float3 Light;           // the way the sun's light goes; 0 if not known, and then every tile in reach casts
        public float  ShadowDistance;  // from the camera, past which no shadow is drawn
        public float4 LodDistances;  // where each level ends; huge past the last
        public int    Drawn, Levels, CastFrom;
        [ReadOnly] public NativeArray<float4>         Planes;      // six, inward
        [ReadOnly] public NativeArray<int>            DrawnSlots;
        [ReadOnly] public NativeArray<float4>         Positions;   // chunks', render space, by slot
        [ReadOnly] public NativeArray<ScatterRange>   Ranges;      // in tiles, by slot
        [ReadOnly] public NativeArray<uint>           Regions;     // the chunk's sixteenths to draw, by slot
        [ReadOnly] public NativeArray<ForestCullTile> Tiles;

        public NativeArray<uint> Picked;                  // scratch, as long as Visible
        public NativeArray<byte> PickedGroup;
        [WriteOnly] public NativeArray<uint> Visible;
        // instanceCount and startInstance are filled in; the mesh's own fields are the caller's.
        public NativeArray<GraphicsBuffer.IndirectDrawIndexedArgs> Args;
        [WriteOnly] public NativeArray<int> Total;

        public void Execute()
        {
            for (int g = 0; g < 2 * Levels; g++) { var a = Args[g]; a.instanceCount = 0; Args[g] = a; }

            int picked = 0;
            for (int d = 0; d < Drawn; d++)
            {
                int    slot  = DrawnSlots[d];
                uint   part  = Regions[slot];
                var    range = Ranges[slot];
                float3 chunk = Positions[slot].xyz;
                float  away  = math.distance(chunk + range.Centre, Camera) - range.Radius;
                if (away > Range) continue;
                bool chunkCasts = away < ShadowReach && Shades(chunk + range.Centre, range.Radius + Sway);
                if (!chunkCasts && !Inside(chunk + range.Centre, range.Radius + Sway)) continue;

                for (int i = range.Start; i < range.Start + range.Count; i++)
                {
                    var    t        = Tiles[i];
                    float3 at       = chunk + t.Centre;
                    float  distance = math.distance(at, Camera);
                    if ((t.Regions & part) == 0u || distance - t.Radius > Range) continue;
                    bool casts = chunkCasts && distance - t.Radius < ShadowReach && Shades(at, t.Radius + Sway);
                    bool seen  = Inside(at, t.Radius + Sway);
                    if (!casts && !seen) continue;

                    // From the level its nearest tree may still be at to the one its furthest may have reached.
                    int first = math.csum(math.select(int4.zero, new int4(1), distance - t.Radius > LodDistances));
                    int last  = math.csum(math.select(int4.zero, new int4(1), distance + t.Radius > LodDistances * (1f - ForestParams.SwapBand)));
                    last = math.min(last, Levels - 1);
                    uint tile = (uint)i | part << IndexBits;
                    if (casts)
                        for (int level = math.max(first, CastFrom); level <= math.max(last, CastFrom); level++) Pick(tile, level, ref picked);
                    if (seen)
                        for (int level = first; level <= last; level++) Pick(tile, level + Levels, ref picked);
                }
            }

            uint start = 0;
            for (int g = 0; g < 2 * Levels; g++)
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

        void Pick(uint tile, int group, ref int picked)
        {
            if (picked >= Picked.Length) return;
            Picked[picked]      = tile;
            PickedGroup[picked] = (byte)group;
            picked++;
            var a = Args[group]; a.instanceCount++; Args[group] = a;
        }

        // Whether any of what a sphere shades, itself and all that is down the light from it, may be in view and within
        // the shadow distance: the part of the light's line through its centre that is so near the camera, then what
        // each plane of the view leaves of that. Both are widened by the sphere, so it may say yes too often, never no.
        bool Shades(float3 centre, float radius)
        {
            if (math.all(Light == 0f)) return true;
            float  r    = radius + Soft;
            float3 from = centre - Camera;
            float  b    = math.dot(from, Light), reach = ShadowDistance + r;
            float  d    = b * b - math.lengthsq(from) + reach * reach;
            if (d < 0f) return false;
            d = math.sqrt(d);
            float near = math.max(-b - d, 0f), far = d - b;
            for (int p = 0; p < 6; p++)
            {
                float inside = math.dot(Planes[p].xyz, centre) + Planes[p].w + r, along = math.dot(Planes[p].xyz, Light);
                if (along > 0f) near = math.max(near, -inside / along);
                else if (along < 0f) far = math.min(far, -inside / along);
                else if (inside < 0f) return false;
            }
            return near <= far;
        }

        bool Inside(float3 centre, float radius)
        {
            for (int p = 0; p < 6; p++)
                if (math.dot(Planes[p].xyz, centre) + Planes[p].w < -radius) return false;
            return true;
        }
    }
}
