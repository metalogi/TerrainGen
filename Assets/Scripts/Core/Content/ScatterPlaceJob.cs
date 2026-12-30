using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Profiling.LowLevel.Unsafe;
using Sonoma.Core.Generation;
using Sonoma.Core.Surface;

namespace Sonoma.Core.Content
{
    // What a placement job made of its chunk.
    public struct ScatterPlaced
    {
        public int    Count;
        public float3 Centre;        // a chunk-local sphere round everything placed, at any morph
        public float  Radius;
        public long   Ticks;         // the job's own time (ProfilerUnsafeUtility.Timestamp)
    }

    // Stands every layer's rocks on one chunk (Docs/M7_Content_Plan.md, M7d). It runs after the chunk is
    // uploaded, over the samples the chunk was built from, so it never holds the chunk back.
    [BurstCompile(CompileSynchronously = true)]
    public struct ScatterPlaceJob : IJob
    {
        public const string MarkerName = "ScatterPlaceJob.Execute";
        static readonly ProfilerMarker s_Marker = new ProfilerMarker(MarkerName);

        public SurfaceDef     Surface;
        public RootQuad       Root;
        public NodeId         Node;
        public double3        Anchor;
        public HeightParams   Params;
        public MacroParams    Macro;
        public ScatterLattice Lattice;
        public int            Resolution;
        public int            Slot;

        [ReadOnly] public NativeArray<float4>       MacroTexels;
        [ReadOnly] public NativeArray<float2>       MacroDrainage;
        [ReadOnly] public NativeArray<ScatterLayer> Layers;

        // The chunk's samples (HeightSampleJob, CoarseHeightSampleJob).
        [ReadOnly] public NativeArray<double3> BasePoints,  CoarsePoints;
        [ReadOnly] public NativeArray<float3>  BaseNormals, CoarseNormals;
        [ReadOnly] public NativeArray<float>   Heights,     CoarseHeights;

        // Room for a candidate from every cell the chunk covers. In both, what is seen from furthest away
        // comes first, which is where the culling stops (ScatterCullJob).
        public NativeArray<ScatterInstance>     Instances;
        public NativeArray<ScatterCullInstance> Cull;
        [WriteOnly] public NativeArray<ScatterPlaced>       Placed;

        public void Execute()
        {
            using var marker = s_Marker.Auto();
            long started = ProfilerUnsafeUtility.Timestamp;

            // The lattice under the chunk, each point evaluated the first time something asks for it.
            int down = Node.Depth - Lattice.Depth;
            int side = down >= 0 ? 1 : 1 << -down;
            int x0   = down >= 0 ? Node.X >> down : Node.X << -down, y0 = down >= 0 ? Node.Y >> down : Node.Y << -down;
            var sites = new NativeArray<ScatterSite>((side + 1) * (side + 1), Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            var known = new NativeArray<bool>(sites.Length, Allocator.Temp);

            var seen  = new NativeArray<Seen>(Cull.Length, Allocator.Temp, NativeArrayOptions.UninitializedMemory);

            int    count = 0;
            float3 lo = float.MaxValue, hi = float.MinValue;
            for (int l = 0; l < Layers.Length; l++)
            {
                var layer = Layers[l];
                if (Node.Depth < layer.MinDepth) continue;
                double most = ScatterPlacement.MostChance(layer);

                int below = layer.CellDepth - Node.Depth;
                int cells = below > 0 ? 1 << below : 1;
                for (int cy = 0; cy < cells; cy++)
                for (int cx = 0; cx < cells; cx++)
                {
                    var cell = below > 0
                        ? new NodeId(Node.Quad, layer.CellDepth, (Node.X << below) + cx, (Node.Y << below) + cy)
                        : new NodeId(Node.Quad, layer.CellDepth, Node.X >> -below, Node.Y >> -below);
                    var c = ScatterPlacement.Candidate(cell, layer);
                    if (c.Threshold >= most) continue;
                    // A chunk deeper than the cell has the candidate only if it stands inside it.
                    if (below < 0 && !(c.U >= Node.UMin && c.U < Node.UMax && c.V >= Node.VMin && c.V < Node.VMax)) continue;

                    double lx = c.U * (1L << Lattice.Depth) - x0, ly = c.V * (1L << Lattice.Depth) - y0;
                    int    ix = math.clamp((int)math.floor(lx), 0, side - 1), iy = math.clamp((int)math.floor(ly), 0, side - 1);
                    var south = ScatterSite.Lerp(Site(sites, known, side, x0, y0, ix, iy),
                                                 Site(sites, known, side, x0, y0, ix + 1, iy), (float)(lx - ix));
                    var north = ScatterSite.Lerp(Site(sites, known, side, x0, y0, ix, iy + 1),
                                                 Site(sites, known, side, x0, y0, ix + 1, iy + 1), (float)(lx - ix));
                    var site  = ScatterSite.Lerp(south, north, (float)(ly - iy));
                    if (c.Threshold >= ScatterPlacement.Chance(layer, site, SurfaceMath.SurfacePoint(Surface, Root, c.U, c.V))) continue;

                    double gx = (c.U * Node.Span - Node.X) * (Resolution - 1), gy = (c.V * Node.Span - Node.Y) * (Resolution - 1);
                    ScatterPlacement.Ground(BasePoints, BaseNormals, Heights, Anchor, Resolution + 2, gx, gy,
                                            out float3 fine, out float elevation, out float3 fineNormal);
                    ScatterPlacement.Ground(CoarsePoints, CoarseNormals, CoarseHeights, Anchor, ChunkMeshLayout.CoarseGridSize(Resolution),
                                            0.5 * gx, 0.5 * gy, out float3 coarse, out _, out float3 coarseNormal);

                    Instances[count] = new ScatterInstance
                    {
                        Fine = fine, Elevation = elevation, Coarse = coarse, Size = c.Size,
                        FineNormal = ScatterPlacement.PackNormal(fineNormal), CoarseNormal = ScatterPlacement.PackNormal(coarseNormal),
                        Climate = Biomes.PackClimate(site.Climate.x, site.Climate.y),
                        Bits = ScatterInstance.Pack(Slot, l, c.Turn),
                    };
                    float3 centre = 0.5f * (fine + coarse);
                    // A mesh is about a unit across; its furthest point is within 1.5 of its base, sunk
                    // or stood on its slope.
                    float  reach  = 0.5f * math.distance(fine, coarse) + 1.5f * c.Size;
                    Cull[count] = new ScatterCullInstance { Centre = centre, Reach = reach, Size = c.Size, LayerVariant = l * 256 + c.Variant };
                    lo = math.min(lo, centre - reach);
                    hi = math.max(hi, centre + reach);
                    seen[count] = new Seen { From = layer.DrawPerSize * c.Size, At = count };
                    count++;
                }
            }

            Order(seen.GetSubArray(0, count));

            Placed[0] = new ScatterPlaced
            {
                Count = count, Centre = count > 0 ? 0.5f * (lo + hi) : 0f, Radius = count > 0 ? 0.5f * math.distance(lo, hi) : 0f,
                Ticks = ProfilerUnsafeUtility.Timestamp - started,
            };
        }

        // How far off a thing is still drawn, and where it is in the arrays. Furthest first, and in the
        // order they were placed where two are equal, so that the order is the chunk's alone.
        struct Seen : IComparable<Seen>
        {
            public float From;
            public int   At;
            public int CompareTo(Seen b) => From != b.From ? (From > b.From ? -1 : 1) : At - b.At;
        }

        // Sorts both arrays, in place, a cycle of the permutation at a time.
        void Order(NativeArray<Seen> seen)
        {
            seen.Sort();
            for (int k = 0; k < seen.Length; k++)
            {
                if (seen[k].At < 0) continue;
                var thing = Instances[k];
                var cull  = Cull[k];
                for (int to = k; ;)
                {
                    int from = seen[to].At;
                    seen[to] = new Seen { At = -1 };
                    if (from == k) { Instances[to] = thing; Cull[to] = cull; break; }
                    Instances[to] = Instances[from];
                    Cull[to]      = Cull[from];
                    to = from;
                }
            }
        }

        ScatterSite Site(NativeArray<ScatterSite> sites, NativeArray<bool> known, int side, int x0, int y0, int i, int j)
        {
            int at = j * (side + 1) + i;
            if (!known[at])
            {
                sites[at] = ScatterPlacement.SiteAt(new MacroMapReader(MacroTexels, MacroDrainage), Macro, Params, Surface, Root, Lattice,
                                                    Node.Quad, x0 + i, y0 + j);
                known[at] = true;
            }
            return sites[at];
        }
    }
}
