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

    // Stands every layer's rocks on one chunk (Docs/M7_Content_Plan.md, M7d), and then its trees (M7e), and copies its
    // ground for the grass (M7g). It runs after the chunk is
    // uploaded, over the samples the chunk was built from, so it never holds the chunk back.
    [BurstCompile(CompileSynchronously = true)]
    public struct ScatterPlaceJob : IJob
    {
        public const string MarkerName = "ScatterPlaceJob.Execute";
        static readonly ProfilerMarker s_Marker = new ProfilerMarker(MarkerName);

        public SurfaceDef     Surface;
        public NodeId         Node;
        public double3        Anchor;
        public HeightParams   Params;
        public MacroParams    Macro;
        public ScatterLattice Lattice;
        public int            Resolution;
        public int            Slot;

        [ReadOnly] public NativeArray<float4>       MacroTexels;
        [ReadOnly] public NativeArray<float2>       MacroDrainage;
        [ReadOnly] public NativeArray<RootQuad>     Roots;
        [ReadOnly] public NativeArray<ScatterLayer> Layers;      // each after the one it gathers round

        // The chunk's samples (HeightSampleJob, CoarseHeightSampleJob).
        [ReadOnly] public NativeArray<double3> BasePoints,  CoarsePoints;
        [ReadOnly] public NativeArray<float3>  BaseNormals, CoarseNormals;
        [ReadOnly] public NativeArray<float>   Heights,     CoarseHeights;
        [ReadOnly] public NativeArray<uint>    Climates;
        [ReadOnly] public NativeArray<ushort>  Covers;

        // Room for a candidate from every cell the chunk covers. In both, what is seen from furthest away
        // comes first, which is where the culling stops (ScatterCullJob).
        public NativeArray<ScatterInstance>     Instances;
        public NativeArray<ScatterCullInstance> Cull;
        [WriteOnly] public NativeArray<ScatterPlaced>       Placed;

        // The trees, with room for Forest.Tiles of them. Nothing is read or written without a forest.
        public ForestParams                            Forest;
        public NativeArray<ForestTree>                 Trees;       // 64 to a tile, by the mesh's own number
        public NativeArray<ForestTile>                 Tiles;
        public NativeArray<ForestCullTile>             TileCull;
        [WriteOnly] public NativeArray<ForestPlaced>   Planted;

        // The ground that grass stands on (M7g), for the finest depths. Nothing is read or written without grass.
        public GrassParams                             Grass;
        public NativeArray<GrassGround>                GrassCopy;   // Resolution x Resolution
        public NativeArray<float4>                     GrassBlocks; // GrassParams.Blocks x Blocks
        [WriteOnly] public NativeArray<GrassCopied>    Copied;

        // What of all that can be walked into (M7g, H6), for the collider depths. Nothing is written without.
        public SolidParams                             Solid;
        [ReadOnly] public NativeArray<SolidShape>      Shapes;
        public NativeArray<SolidThing>                 Things;
        [WriteOnly] public NativeArray<SolidPlaced>    Solids;

        // What one layer has to be known over, for the chunk's own things and for the company of those that
        // reach into it from outside.
        struct Need
        {
            public bool    Carried, Any;       // whether the chunk carries the layer; whether it is wanted at all
            public double4 Box;                // (u, v) from, then to, on the chunk's quad and past its edges
            public bool    Centres;            // whether another layer gathers round it,
            public float   Reach;              // how many sizes away at most it tells,
            public double4 Serves;             // and where that one has to be known
            public int     First, Count;       // its standing things, among the centres
        }

        // A cell of the layer in hand. Quad is -1 where it holds nothing that could stand.
        struct Cell
        {
            public int              Quad;
            public float            Near;
            public ScatterCandidate Thing;
        }

        // The lattice under the chunk, each point evaluated the first time something asks for it, and the
        // few that are wanted outside it.
        struct Sites
        {
            public int X0, Y0, Side;
            public NativeArray<ScatterSite> Under;
            public NativeArray<bool>        Known;
            public NativeHashMap<int3, ScatterSite> Outside;
        }

        public void Execute()
        {
            using var marker = s_Marker.Auto();
            long started = ProfilerUnsafeUtility.Timestamp;

            int down  = Node.Depth - Lattice.Depth;
            var sites = new Sites
            {
                Side = down >= 0 ? 1 : 1 << -down,
                X0   = down >= 0 ? Node.X >> down : Node.X << -down, Y0 = down >= 0 ? Node.Y >> down : Node.Y << -down,
            };
            sites.Under   = new NativeArray<ScatterSite>((sites.Side + 1) * (sites.Side + 1), Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            sites.Known   = new NativeArray<bool>(sites.Under.Length, Allocator.Temp);
            sites.Outside = new NativeHashMap<int3, ScatterSite>(64, Allocator.Temp);

            var needs   = Needs(out double3 du, out double3 dv);
            var centres = new NativeList<ScatterCentre>(64, Allocator.Temp);
            var seen    = new NativeArray<Seen>(Cull.Length, Allocator.Temp, NativeArrayOptions.UninitializedMemory);

            int    count = 0;
            float3 lo = float.MaxValue, hi = float.MinValue;
            for (int l = 0; l < Layers.Length; l++)
            {
                var need = needs[l];
                if (!need.Any) continue;
                var layer = Layers[l];
                need.First = centres.Length;

                double span = 1L << layer.CellDepth;
                int2 at   = (int2)math.floor(need.Box.xy * span);
                int2 size = math.max((int2)math.ceil(need.Box.zw * span) - at, 1);
                var cells = Cells(layer, at, size, out bool beyond);
                if (layer.Around >= 0)
                    Gather(cells, layer, at, size, beyond, centres.AsArray().GetSubArray(needs[layer.Around].First, needs[layer.Around].Count));

                for (int k = 0; k < cells.Length; k++)
                {
                    var cell = cells[k];
                    var c    = cell.Thing;
                    if (cell.Quad < 0 || cell.Near >= ScatterPlacement.Buried || c.Threshold >= ScatterPlacement.MostChance(layer, cell.Near)) continue;
                    // A chunk deeper than the cell has the candidate only if it stands inside it.
                    bool mine = cell.Quad == Node.Quad && need.Carried &&
                                c.U >= Node.UMin && c.U < Node.UMax && c.V >= Node.VMin && c.V < Node.VMax;
                    if (!mine)
                    {
                        if (!need.Centres) continue;
                        // Too far off for its company to come this way, however large the ground lets it be.
                        double2 reach = ScatterPlacement.Extent(du, dv, 1.1 * need.Reach * ScatterPlacement.MostSize(layer, c));
                        if (cell.Quad == Node.Quad && (c.U + reach.x < need.Serves.x || c.V + reach.y < need.Serves.y ||
                                                       c.U - reach.x > need.Serves.z || c.V - reach.y > need.Serves.w)) continue;
                    }

                    double3 point = SurfaceMath.SurfacePoint(Surface, Roots[cell.Quad], c.U, c.V);
                    var     site  = SiteAt(ref sites, cell.Quad, c.U, c.V);
                    if (!ScatterPlacement.Stands(layer, Lattice, site, point, cell.Near, c.Threshold)) continue;
                    float across = ScatterPlacement.Size(layer, c, site, cell.Near);
                    if (need.Centres) centres.Add(ScatterPlacement.Centre(Surface, cell.Quad, c, point, across));
                    if (!mine) continue;

                    double gx = (c.U * Node.Span - Node.X) * (Resolution - 1), gy = (c.V * Node.Span - Node.Y) * (Resolution - 1);
                    ScatterPlacement.Ground(BasePoints, BaseNormals, Heights, Anchor, Resolution + 2, gx, gy,
                                            out float3 fine, out float elevation, out float3 fineNormal);
                    ScatterPlacement.Ground(CoarsePoints, CoarseNormals, CoarseHeights, Anchor, ChunkMeshLayout.CoarseGridSize(Resolution),
                                            0.5 * gx, 0.5 * gy, out float3 coarse, out _, out float3 coarseNormal);

                    Instances[count] = new ScatterInstance
                    {
                        Fine = fine, Elevation = elevation, Coarse = coarse, Size = across,
                        FineNormal = ScatterPlacement.PackNormal(fineNormal), CoarseNormal = ScatterPlacement.PackNormal(coarseNormal),
                        Climate = Biomes.PackClimate(site.Climate.x, site.Climate.y),
                        Bits = ScatterInstance.Pack(Slot, l, c.Turn, Forest.Enabled ? site.Cover.x : 0f),
                    };
                    float3 centre = 0.5f * (fine + coarse);
                    // A mesh is about a unit across; its furthest point is within 1.5 of its base, sunk
                    // or stood on its slope.
                    float  outer  = 0.5f * math.distance(fine, coarse) + 1.5f * across;
                    Cull[count] = new ScatterCullInstance { Centre = centre, Reach = outer, Size = across, LayerVariant = l * 256 + c.Variant };
                    lo = math.min(lo, centre - outer);
                    hi = math.max(hi, centre + outer);
                    seen[count] = new Seen { From = layer.DrawPerSize * across, At = count };
                    count++;
                }
                need.Count = centres.Length - need.First;
                needs[l]   = need;
                cells.Dispose();
            }

            Order(seen.GetSubArray(0, count));

            Placed[0] = new ScatterPlaced
            {
                Count = count, Centre = count > 0 ? 0.5f * (lo + hi) : 0f, Radius = count > 0 ? 0.5f * math.distance(lo, hi) : 0f,
                Ticks = ProfilerUnsafeUtility.Timestamp - started,
            };
            var planted = Forest.Enabled ? Plant(ref sites, needs, centres.AsArray()) : default;
            Planted[0]  = planted;
            if (Solid.Carries(Node.Depth))
                Solids[0] = SolidShapes.Collect(Solid, Surface, Anchor, Shapes, Layers, Instances, Cull, count, Tiles, Trees, planted.Tiles, Things);
            if (Grass.Enabled && Node.Depth >= Grass.MinDepth)
            {
                long from  = ProfilerUnsafeUtility.Timestamp;
                bool grows = GrassPlacement.Copy(BasePoints, BaseNormals, Heights, Climates, Covers, CoarsePoints, CoarseNormals, CoarseHeights,
                                                 Anchor, Resolution, Macro, Grass, GrassCopy, GrassBlocks);
                Copied[0]  = new GrassCopied { Grows = grows, Ticks = ProfilerUnsafeUtility.Timestamp - from };
            }
        }

        // How far round the chunk each layer has to be known. A stone stands because of a rock that may lie
        // on the next chunk, and that rock because of a boulder beyond it, so a layer is wanted over all the
        // ground of the one that gathers round it and as far again as its largest reaches. The answers are
        // each cell's own, so every chunk that asks about a rock gets the same one.
        NativeArray<Need> Needs(out double3 du, out double3 dv)
        {
            var needs = new NativeArray<Need>(Layers.Length, Allocator.Temp);
            double2 middle = 0.5 * new double2(Node.UMin + Node.UMax, Node.VMin + Node.VMax);
            SurfaceMath.SurfaceTangents(Surface, Node.Quad, SurfaceMath.SurfacePoint(Surface, Roots[Node.Quad], middle.x, middle.y), out du, out dv);
            bool trees = Forest.Tiles(Node.Depth) > 0;
            for (int l = Layers.Length - 1; l >= 0; l--)
            {
                var layer = Layers[l];
                // No tree stands in a boulder, which may lie on the next chunk.
                if (trees && layer.SizeMax > Forest.ClearOf)
                    needs[l] = Known(needs[l], new double4(Node.UMin, Node.VMin, Node.UMax, Node.VMax), ScatterPlacement.BuriedWithin,
                                     ScatterPlacement.BuriedWithin * layer.SizeMax, du, dv);
                var need  = needs[l];
                need.Carried = Node.Depth >= layer.MinDepth;
                if (need.Carried)
                {
                    var own = new double4(Node.UMin, Node.VMin, Node.UMax, Node.VMax);
                    need.Box = need.Any ? Union(need.Box, own) : own;
                    need.Any = true;
                }
                needs[l] = need;
                if (!need.Any || layer.Around < 0) continue;

                // As far as company goes, or as far as a rock buries what is under it if that is further.
                float  most  = Layers[layer.Around].SizeMax;
                double reach = math.max(ScatterPlacement.Reach(layer, most, 1f), (double)ScatterPlacement.BuriedWithin * most);
                needs[layer.Around] = Known(needs[layer.Around], need.Box, math.max(layer.GroupReach, ScatterPlacement.BuriedWithin), reach, du, dv);
            }
            return needs;
        }

        // The need of a layer that something over this box asks after, from metres away at most, which is
        // that many of the largest one's sizes. A tenth over, for how the grid's scale changes from the
        // chunk's middle to its edge.
        static Need Known(Need centre, double4 over, float sizes, double metres, in double3 du, in double3 dv)
        {
            double2 out2 = 1.1 * ScatterPlacement.Extent(du, dv, metres);
            var box = new double4(over.xy - out2, over.zw + out2);
            centre.Box    = centre.Any     ? Union(centre.Box, box)     : box;
            centre.Serves = centre.Centres ? Union(centre.Serves, over) : over;
            centre.Reach  = math.max(centre.Reach, sizes);
            centre.Any    = centre.Centres = true;
            return centre;
        }

        static double4 Union(double4 a, double4 b) => new double4(math.min(a.xy, b.xy), math.max(a.zw, b.zw));

        // The layer's candidates over a block of its cells, some of which may lie past the quad's edges.
        NativeArray<Cell> Cells(in ScatterLayer layer, int2 at, int2 size, out bool beyond)
        {
            var    cells = new NativeArray<Cell>(size.x * size.y, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            double most  = ScatterPlacement.MostChance(layer, 1f);
            int    span  = 1 << layer.CellDepth;
            beyond = math.any(at < 0) || math.any(at + size > span);
            for (int y = 0; y < size.y; y++)
            for (int x = 0; x < size.x; x++)
            {
                var cell = new Cell { Quad = -1 };
                int i = at.x + x, j = at.y + y;
                NodeId node = default;
                bool there = !beyond || ((uint)i < (uint)span && (uint)j < (uint)span);
                if (there) node = new NodeId(Node.Quad, layer.CellDepth, i, j);
                else there = SurfaceMath.NodeBeyond(Surface, Node.Quad, layer.CellDepth, i, j, out node);
                if (there)
                {
                    cell.Thing = ScatterPlacement.Candidate(node, layer);
                    if (cell.Thing.Threshold < most) cell.Quad = node.Quad;
                }
                cells[y * size.x + x] = cell;
            }
            return cells;
        }

        // How near each cell's candidate is to the nearest of what its layer gathers round. The nearest and
        // not a sum, so that the order they come in, which is the chunk's, does not matter.
        void Gather(NativeArray<Cell> cells, in ScatterLayer layer, int2 at, int2 size, bool beyond, NativeArray<ScatterCentre> centres)
        {
            double span = 1L << layer.CellDepth;
            bool across = beyond;
            for (int g = 0; g < centres.Length; g++)
            {
                var c = centres[g];
                if (c.Quad != Node.Quad) { across = true; continue; }
                double2 reach = 1.01 * ScatterPlacement.Extent(c.Du, c.Dv, math.max(ScatterPlacement.Reach(layer, c.Size, c.Company),
                                                                                      (double)ScatterPlacement.BuriedWithin * c.Size));
                int2 lo = math.max((int2)math.floor((new double2(c.U, c.V) - reach) * span) - at, 0);
                int2 hi = math.min((int2)math.floor((new double2(c.U, c.V) + reach) * span) - at, size - 1);
                for (int y = lo.y; y <= hi.y; y++)
                for (int x = lo.x; x <= hi.x; x++)
                {
                    var cell = cells[y * size.x + x];
                    if (cell.Quad != Node.Quad) continue;
                    cell.Near = math.max(cell.Near, ScatterPlacement.Near(layer, c, ScatterPlacement.Distance(c, cell.Quad, cell.Thing.U, cell.Thing.V, default)));
                    cells[y * size.x + x] = cell;
                }
            }
            if (!across) return;

            // By a root quad's edge: every pair the pass above left out.
            for (int k = 0; k < cells.Length; k++)
            {
                var cell = cells[k];
                if (cell.Quad < 0) continue;
                double3 point = SurfaceMath.SurfacePoint(Surface, Roots[cell.Quad], cell.Thing.U, cell.Thing.V);
                for (int g = 0; g < centres.Length; g++)
                    if (cell.Quad != Node.Quad || centres[g].Quad != Node.Quad)
                        cell.Near = math.max(cell.Near, ScatterPlacement.Near(layer, centres[g],
                                                 ScatterPlacement.Distance(centres[g], cell.Quad, cell.Thing.U, cell.Thing.V, point)));
                cells[k] = cell;
            }
        }

        // -- The trees -------------------------------------------------------

        // Stands the chunk's trees, a tile at a time (ForestPlacement). A chunk of the tile's depth or
        // above holds whole tiles; a deeper one holds its own cells of one.
        ForestPlaced Plant(ref Sites sites, NativeArray<Need> needs, NativeArray<ScatterCentre> centres)
        {
            long started = ProfilerUnsafeUtility.Timestamp;
            var  planted = new ForestPlaced();
            if (Forest.Tiles(Node.Depth) == 0 || !MayHoldTrees(ref sites)) { planted.Ticks = ProfilerUnsafeUtility.Timestamp - started; return planted; }

            // The chunk's cells, and the corners of the blocks of 4 x 4 that the stands are read at.
            int down  = Forest.CellDepth - Node.Depth, side = down >= 0 ? 1 << down : 1;
            var first = down >= 0 ? new int2(Node.X, Node.Y) << down : new int2(Node.X, Node.Y) >> -down;
            int2 block = first >> 2;
            int  blocks = math.max(side >> 2, 1);
            var stands = new NativeArray<double>((blocks + 1) * (blocks + 1), Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            for (int k = 0; k < stands.Length; k++) stands[k] = double.NaN;
            var buried = Buried(needs, centres, first, side);

            float3 lo = float.MaxValue, hi = float.MinValue;
            int2 fromTile = first >> 3, toTile = (first + side - 1) >> 3;
            for (int ty = fromTile.y; ty <= toTile.y; ty++)
            for (int tx = fromTile.x; tx <= toTile.x; tx++)
            {
                var tile = new NodeId(Node.Quad, Forest.TileDepth, tx, ty);
                int stood = PlantTile(ref sites, tile, first, side, block, blocks, stands, buried, planted.Tiles);
                if (stood == 0) continue;
                var c = TileCull[planted.Tiles];
                lo = math.min(lo, c.Centre - c.Radius);
                hi = math.max(hi, c.Centre + c.Radius);
                planted.Trees += stood;
                planted.Tiles++;
            }
            if (planted.Tiles > 0) { planted.Centre = 0.5f * (lo + hi); planted.Radius = 0.5f * math.distance(lo, hi); }
            planted.Ticks = ProfilerUnsafeUtility.Timestamp - started;
            return planted;
        }

        // Whether any lattice point under the chunk has forest, or lies where a tree looks for itself.
        bool MayHoldTrees(ref Sites sites)
        {
            float low = float.MaxValue, high = float.MinValue;
            for (int y = 0; y <= sites.Side; y++)
            for (int x = 0; x <= sites.Side; x++)
            {
                var s = Point(ref sites, Node.Quad, sites.X0 + x, sites.Y0 + y);
                if (s.Cover.x > 0f) return true;
                low  = math.min(low, s.Height);
                high = math.max(high, s.Height);
            }
            ShoreBand(out double from, out double to);
            return high > from && low < to;
        }

        // The heights between which the lattice, wider apart than a beach, cannot say what grows.
        void ShoreBand(out double from, out double to)
        {
            from = Macro.Cover.SeaLevel + Macro.Cover.ForestShoreClear - Forest.ShoreBand;
            to   = Macro.Cover.SeaLevel + Macro.Cover.ForestShoreFull  + Forest.ShoreBand;
        }

        int PlantTile(ref Sites sites, in NodeId tile, int2 first, int side, int2 block, int blocks, NativeArray<double> stands,
                      NativeArray<bool> buried, int index)
        {
            var root = Roots[Node.Quad];
            int from = index * ForestTile.Trees;
            for (int k = 0; k < ForestTile.Trees; k++) Trees[from + k] = default;

            // About the middle of what the chunk has of it.
            double2 a = math.max(new double2(tile.UMin, tile.VMin), new double2(Node.UMin, Node.VMin));
            double2 b = math.min(new double2(tile.UMax, tile.VMax), new double2(Node.UMax, Node.VMax));
            double2 mid = 0.5 * (a + b);
            SurfaceMath.SurfaceFrame(Surface, root, mid.x, mid.y, out double3 middle, out float3 up);
            SurfaceMath.SurfaceTangents(Surface, Node.Quad, middle, out double3 du, out _);
            float3 along = (float3)math.normalize(du);
            var header = new ForestTile { Up = up, East = math.normalize(along - up * math.dot(along, up)), Slot = (uint)Slot };
            Ground(mid.x, mid.y, out header.Origin, out header.Elevation, out _, out _);
            float3 north = header.North;
            double area  = ForestPlacement.TileArea(Surface, root, tile, Forest);
            ShoreBand(out double shoreFrom, out double shoreTo);

            int    stood = 0;
            uint   regions = 0u;
            float  largest = 0f;
            float3 lo = float.MaxValue, hi = float.MinValue;
            int2 c0 = math.max(new int2(tile.X, tile.Y) << 3, first), c1 = math.min(new int2(tile.X + 1, tile.Y + 1) << 3, first + side);
            for (int y = c0.y; y < c1.y; y++)
            for (int x = c0.x; x < c1.x; x++)
            {
                if (buried[(y - first.y) * side + x - first.x]) continue;
                var t = ForestPlacement.Candidate(new NodeId(Node.Quad, Forest.CellDepth, x, y), Forest);
                if (side == 1 && !(t.U >= Node.UMin && t.U < Node.UMax && t.V >= Node.VMin && t.V < Node.VMax)) continue;

                var   site    = SiteAt(ref sites, Node.Quad, t.U, t.V);
                float density = site.Cover.x;
                if (site.Height <= shoreFrom) continue;
                if (site.Height < shoreTo)
                {
                    // By the sea a tree goes by its own ground. First what could stand here at the most.
                    double most = math.saturate(Biomes.Classify(site.Climate.x, site.Climate.y, Macro).Blend(Macro.Cover.Forest) * (1.0 + Macro.Cover.WetForest));
                    if (!(most > 0.0) || t.Threshold >= area * math.saturate(most + Forest.StandStrength + Macro.Cover.ClearingStrength)) continue;
                    var own = SurfaceSite.At(new MacroMapReader(MacroTexels, MacroDrainage), Macro, Params, Node.Quad, t.U, t.V,
                                             SurfaceMath.SurfacePoint(Surface, root, t.U, t.V), Forest.MaxDepth, Params.MaxOctave(Forest.MaxDepth), false);
                    density = own.Cover.x;
                }
                if (!(density > 0f) || t.Threshold >= ForestPlacement.MostChance(density, area, Forest)) continue;
                double noise = Forest.StandOctaves > 0 ? Stand(root, x, y, t, block, blocks, stands) : 0.0;
                if (t.Threshold >= ForestPlacement.Chance(density, noise, area, Forest)) continue;

                Ground(t.U, t.V, out float3 fine, out _, out float3 normal, out float3 coarse);
                float3 away  = fine - header.Origin, n = new float3(math.dot(normal, header.East), math.dot(normal, north), math.dot(normal, up));
                float3 at    = new float3(math.dot(away, header.East), math.dot(away, north), math.dot(away, up));
                float  rise  = math.dot(coarse - fine, up);
                float4 look  = Forest.Look(Biomes.Classify(site.Climate.x, site.Climate.y, Macro));
                float  size  = math.min(t.Size * look.w, ForestTree.MostSize);
                int    region = ForestPlacement.Region(Node, t.U, t.V);
                Trees[from + ForestPlacement.MeshTree(tile, x, y, Forest)] =
                    ForestTree.Pack(at, rise, t.Turn, size, Forest.CanopyDensity(density, look.w), region, look.xyz * (1f + Forest.Vary * (2f * t.Shade - 1f)), -n.xy / math.max(n.z, 0.2f));
                regions |= 1u << region;
                largest  = math.max(largest, size);
                lo = math.min(lo, new float3(at.xy, at.z + math.min(rise, 0f)));
                hi = math.max(hi, new float3(at.xy, at.z + math.max(rise, 0f)));
                stood++;
            }
            if (stood == 0) return 0;

            Tiles[index] = header;
            float half = 0.5f * Forest.Top * largest;
            TileCull[index] = new ForestCullTile
            {
                Centre = header.Local(0.5f * (lo + hi) + new float3(0f, 0f, half)), Regions = regions,
                Radius = 0.5f * math.distance(lo, hi) + math.length(new float2(Forest.Reach * largest, half)),
            };
            return stood;
        }

        // The stands' noise at a tree, between the corners of its block of cells.
        double Stand(in RootQuad root, int x, int y, in ForestCandidate t, int2 block, int blocks, NativeArray<double> stands)
        {
            double  span = 1L << (Forest.CellDepth - 2);
            int2    at   = new int2(x, y) >> 2, i = at - block;
            double2 f    = new double2(t.U, t.V) * span - at;
            double  s    = math.lerp(Corner(root, at, i, blocks, stands),                  Corner(root, at + new int2(1, 0), i + new int2(1, 0), blocks, stands), f.x);
            double  n    = math.lerp(Corner(root, at + new int2(0, 1), i + new int2(0, 1), blocks, stands), Corner(root, at + 1, i + 1, blocks, stands), f.x);
            return math.lerp(s, n, f.y);
        }

        double Corner(in RootQuad root, int2 at, int2 i, int blocks, NativeArray<double> stands)
        {
            int k = i.y * (blocks + 1) + i.x;
            if (double.IsNaN(stands[k]))
            {
                double span = 1L << (Forest.CellDepth - 2);
                stands[k] = ForestPlacement.Stands(SurfaceMath.SurfacePoint(Surface, root, at.x / span, at.y / span), Forest);
            }
            return stands[k];
        }

        // Which of the chunk's cells have their tree in a boulder.
        NativeArray<bool> Buried(NativeArray<Need> needs, NativeArray<ScatterCentre> centres, int2 first, int side)
        {
            var    buried = new NativeArray<bool>(side * side, Allocator.Temp);
            double span   = 1L << Forest.CellDepth;
            for (int l = 0; l < Layers.Length; l++)
            {
                if (!(Layers[l].SizeMax > Forest.ClearOf)) continue;
                for (int g = needs[l].First; g < needs[l].First + needs[l].Count; g++)
                {
                    var    c      = centres[g];
                    double within = (double)ScatterPlacement.BuriedWithin * c.Size;
                    int2   lo = 0, hi = side - 1;
                    if (c.Quad == Node.Quad)
                    {
                        double2 reach = 1.01 * ScatterPlacement.Extent(c.Du, c.Dv, within), at = new double2(c.U, c.V);
                        lo = math.max((int2)math.floor((at - reach) * span) - first, 0);
                        hi = math.min((int2)math.floor((at + reach) * span) - first, side - 1);
                    }
                    for (int y = lo.y; y <= hi.y; y++)
                    for (int x = lo.x; x <= hi.x; x++)
                    {
                        var t = ForestPlacement.Candidate(new NodeId(Node.Quad, Forest.CellDepth, first.x + x, first.y + y), Forest);
                        double3 point = c.Quad == Node.Quad ? default : SurfaceMath.SurfacePoint(Surface, Roots[Node.Quad], t.U, t.V);
                        if (ScatterPlacement.Distance(c, Node.Quad, t.U, t.V, point) < within) buried[y * side + x] = true;
                    }
                }
            }
            return buried;
        }

        // The ground this chunk draws at a place, and what its parent does.
        void Ground(double u, double v, out float3 fine, out float elevation, out float3 normal, out float3 coarse)
        {
            double gx = (u * Node.Span - Node.X) * (Resolution - 1), gy = (v * Node.Span - Node.Y) * (Resolution - 1);
            ScatterPlacement.Ground(BasePoints, BaseNormals, Heights, Anchor, Resolution + 2, gx, gy, out fine, out elevation, out normal);
            ScatterPlacement.Ground(CoarsePoints, CoarseNormals, CoarseHeights, Anchor, ChunkMeshLayout.CoarseGridSize(Resolution),
                                    0.5 * gx, 0.5 * gy, out coarse, out _, out _);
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

        // Between the four lattice points round a place, whichever quad it is on.
        ScatterSite SiteAt(ref Sites sites, int quad, double u, double v)
        {
            double span = 1L << Lattice.Depth, x = u * span, y = v * span;
            int i = math.clamp((int)math.floor(x), 0, (int)span - 1), j = math.clamp((int)math.floor(y), 0, (int)span - 1);
            var south = ScatterSite.Lerp(Point(ref sites, quad, i, j),     Point(ref sites, quad, i + 1, j),     (float)(x - i));
            var north = ScatterSite.Lerp(Point(ref sites, quad, i, j + 1), Point(ref sites, quad, i + 1, j + 1), (float)(x - i));
            return ScatterSite.Lerp(south, north, (float)(y - j));
        }

        ScatterSite Point(ref Sites sites, int quad, int i, int j)
        {
            int x = i - sites.X0, y = j - sites.Y0;
            if (quad == Node.Quad && (uint)x <= (uint)sites.Side && (uint)y <= (uint)sites.Side)
            {
                int at = y * (sites.Side + 1) + x;
                if (!sites.Known[at])
                {
                    sites.Under[at] = Evaluate(quad, i, j);
                    sites.Known[at] = true;
                }
                return sites.Under[at];
            }
            var key = new int3(quad, i, j);
            if (!sites.Outside.TryGetValue(key, out var site))
            {
                site = Evaluate(quad, i, j);
                sites.Outside.Add(key, site);
            }
            return site;
        }

        ScatterSite Evaluate(int quad, int i, int j) =>
            ScatterPlacement.SiteAt(new MacroMapReader(MacroTexels, MacroDrainage), Macro, Params, Surface, Roots[quad], Lattice, quad, i, j);
    }
}
