using System;
using System.Collections.Generic;
using System.Diagnostics;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Profiling.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.Rendering;
using Sonoma.Core.CoordinateSpace;
using Sonoma.Core.Generation;
using Sonoma.Core.Quadtree;
using Sonoma.Core.Rendering;
using Sonoma.Core.Surface;
using Sonoma.Systems.Configuration;
using Debug = UnityEngine.Debug;

namespace Sonoma.Core.Content
{
    // The rocks on the terrain (Docs/M7_Content_Plan.md, M7d): placed a chunk at a time by jobs of their
    // own, kept in one buffer on the GPU, culled together and drawn by two indirect calls. The same jobs
    // place its trees (M7e), which TerrainForest keeps and draws, and copy the ground that TerrainGrass
    // stands its grass on (M7g).
    //
    // A chunk that carries any has a slot, which holds its anchor and its range of the buffer. Everything
    // about a slot follows the chunk through IChunkContent, so rocks have no selection, eviction or
    // origin of their own. All memory is allocated here or while the pools warm; a frame allocates none.
    public sealed class TerrainScatter : IChunkContent, IDisposable
    {
        public const int MaxLods = 4;

        static readonly int InstancesId = Shader.PropertyToID("_ScatterInstances");
        static readonly int VisibleId   = Shader.PropertyToID("_ScatterVisible");
        static readonly int ChunksId    = Shader.PropertyToID("_ScatterChunks");
        static readonly int LayersId    = Shader.PropertyToID("_ScatterLayers");

        static readonly ProfilerMarker s_Take    = new ProfilerMarker("TerrainScatter.Take");
        static readonly ProfilerMarker s_Collect = new ProfilerMarker("TerrainScatter.Collect");
        static readonly ProfilerMarker s_Upload  = new ProfilerMarker("TerrainScatter.Upload");
        static readonly ProfilerMarker s_Cull    = new ProfilerMarker("TerrainScatter.Cull");
        static readonly ProfilerMarker s_Draw    = new ProfilerMarker("TerrainScatter.Draw");

        struct Slot
        {
            public double3 Anchor;
            public int     DrawnAt;      // its place in _drawn, or -1
            public uint    Ticket;       // moves when the slot is released, so a job's result for a chunk
                                         // that has gone is not taken for the one that has come
            public bool    Placing, Shown;
        }

        // Room for one chunk's results, reused.
        sealed class Output
        {
            public NativeArray<ScatterInstance>     Instances;
            public NativeArray<ScatterCullInstance> Cull;
            public NativeArray<ScatterPlaced>       Placed;
            public NativeArray<ForestTree>          Trees;         // one of each where there is no forest
            public NativeArray<ForestTile>          Tiles;
            public NativeArray<ForestCullTile>      TileCull;
            public NativeArray<ForestPlaced>        Planted;
            public NativeArray<GrassGround>         Ground;        // one of each where there is no grass
            public NativeArray<float4>              GrassBlocks;
            public NativeArray<GrassCopied>         Copied;
            public NativeArray<SolidThing>          Solid;         // one where nothing is
            public NativeArray<SolidPlaced>         Solids;

            public Output(int things, int tiles, int ground, int solid)
            {
                Instances = new NativeArray<ScatterInstance>(things, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                Cull      = new NativeArray<ScatterCullInstance>(things, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                Placed    = new NativeArray<ScatterPlaced>(1, Allocator.Persistent);
                Trees     = new NativeArray<ForestTree>(tiles * ForestTile.Trees, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                Tiles     = new NativeArray<ForestTile>(tiles, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                TileCull  = new NativeArray<ForestCullTile>(tiles, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                Planted   = new NativeArray<ForestPlaced>(1, Allocator.Persistent);
                Ground      = new NativeArray<GrassGround>(math.max(ground, 1), Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                GrassBlocks = new NativeArray<float4>(GrassParams.Blocks * GrassParams.Blocks, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                Copied      = new NativeArray<GrassCopied>(1, Allocator.Persistent);
                Solid       = new NativeArray<SolidThing>(math.max(solid, 1), Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                Solids      = new NativeArray<SolidPlaced>(1, Allocator.Persistent);
            }

            public void Dispose()
            {
                Instances.Dispose(); Cull.Dispose(); Placed.Dispose();
                Trees.Dispose(); Tiles.Dispose(); TileCull.Dispose(); Planted.Dispose();
                Ground.Dispose(); GrassBlocks.Dispose(); Copied.Dispose();
                Solid.Dispose(); Solids.Dispose();
            }
        }

        struct Placing
        {
            public JobHandle    Handle;
            public ChunkSamples Samples;
            public Output       Output;
            public NodeId       Node;
            public int          Slot;
            public uint         Ticket;
        }

        readonly SurfaceDef     _surface;
        readonly HeightParams   _params;
        readonly MacroMaps      _macro;
        readonly ScatterLattice _lattice;
        readonly ScatterSettings _settings;
        readonly int            _minDepth, _mostCandidates, _groups;
        readonly float          _drawDistance, _largest;
        readonly int            _mostTiles = 1;
        readonly TerrainForest  _forest;      // null for none
        readonly ForestParams   _forestParams;
        readonly TerrainGrass   _grass;       // null for none
        readonly GrassParams    _grassParams;
        readonly TerrainSolids  _solids;      // null for nothing to walk into
        readonly SolidParams    _solidParams;
        readonly int            _mostSolid;

        // Not readonly: Dispose on a readonly struct field frees a copy (GenerationScheduler).
        NativeArray<ScatterLayer>        _layers;
        NativeArray<RootQuad>            _rootQuads;
        NativeArray<ScatterCullLayer>    _cullLayers;
        NativeArray<SolidShape>          _solidShapes;      // TerrainSolids', or one of our own for none
        NativeArray<ScatterCullInstance> _cull;
        NativeArray<ScatterRange>        _ranges;
        NativeArray<float4>              _positions, _planes;
        NativeArray<int>                 _drawn, _total;
        NativeArray<uint>                _picked, _visible;
        NativeArray<ushort>              _pickedGroup;
        NativeArray<GraphicsBuffer.IndirectDrawIndexedArgs> _args;

        readonly RangeAllocator _allocator;
        readonly Slot[]         _slots;
        readonly Stack<int>     _freeSlots;
        readonly List<Placing>  _placing = new List<Placing>(64);
        readonly Stack<Output>  _outputs = new Stack<Output>();
        readonly Plane[]        _cameraPlanes = new Plane[6];
        readonly MaterialPropertyBlock _properties = new MaterialPropertyBlock();
        readonly Mesh           _mesh;
        readonly GraphicsBuffer _instanceBuffer, _visibleBuffer, _chunkBuffer, _argsBuffer;
        int  _drawnCount, _dirtyFrom = int.MaxValue, _dirtyTo = -1;
        long _frameTicks;            // the main thread's since the last Draw ended
        bool _fullWarned;

        // For the overlay, the frame log and the tests.
        public int    Resident     { get; private set; }   // things on resident chunks
        public int    Drawn        => _total.IsCreated ? _total[0] : 0;
        public int    Capacity     => _allocator.Capacity;
        public int    BufferUsed   => _allocator.Used;
        public int    BufferPeak   => _allocator.Peak;
        public int    PlacingCount => _placing.Count;
        public long   PlacedChunks { get; private set; }
        public double PlaceMilliseconds { get; private set; }     // workers' time in them
        public long   LateChunks   { get; private set; }          // shown before their rocks were there
        public long   RefusedChunks { get; private set; }         // for which there was no room
        public float  LastFrameMs  { get; private set; }          // the main thread's, over a whole frame
        public int    MinDepth     => _minDepth;
        public ScatterLattice Lattice => _lattice;
        public ScatterLayer   Layer(int i) => _layers[i];
        public int    LayerCount   => _layers.Length;
        public TerrainForest  Forest => _forest;
        public TerrainGrass   Grass  => _grass;
        public TerrainSolids  Solids => _solids;

        // For the test of what is drawn meanwhile: no job's result lands until it is off again.
        public bool   PauseLanding;

        // Throws, naming the layer, what it could not draw or place. slots is how many chunks can carry
        // content at once. A forest or grass that cannot be drawn is an error naming its settings, and the rocks do
        // without it; trees is what each biome makes of them, and biomes what grass each has and its own colour.
        // colliderDepth is the shallowest whose ground collides, and so the shallowest whose trunks and rocks may.
        public TerrainScatter(ScatterSettings settings, in SurfaceDef surface, RootQuad[] roots, in HeightParams p,
                              LodMath lod, int maxDepth, MacroMaps macro, int slots, ForestSettings forest = null, ForestBiome[] trees = null,
                              GrassSettings grass = null, BiomeDefinition[] biomes = null, int colliderDepth = int.MaxValue)
        {
            int n = settings.Layers != null ? settings.Layers.Length : 0;
            if (settings.Material == null) throw new ArgumentException($"ScatterSettings '{settings.name}' has no material.");
            if (n < 1 || n > ScatterInstance.MaxLayers)
                throw new ArgumentException($"ScatterSettings '{settings.name}' needs one to {ScatterInstance.MaxLayers} layers.");
            if (!macro.Params.Cover.Enabled)
                throw new ArgumentException($"ScatterSettings '{settings.name}' needs biomes and CoverSettings to grow by.");

            var layers = new ScatterLayer[n];
            var culls  = new ScatterCullLayer[n];
            for (int l = 0; l < n; l++)
            {
                var s = settings.Layers[l];
                Check(settings, s, l);
                try
                {
                    layers[l] = ScatterLayer.Create(s.ToConfig(), p.S0, maxDepth, lod.SplitDistance, p.Seed, s.Variants.Length, settings.AroundOf(l));
                }
                catch (ArgumentOutOfRangeException e) { throw new ArgumentException($"Scatter layer '{s.name}': {e.Message}"); }

                int lods = s.Variants[0].Lods.Length;
                float3 at = float.MaxValue;
                for (int i = 0; i < lods - 1; i++) at[i] = s.LodAtSizes[i];
                culls[l] = new ScatterCullLayer { DrawPerSize = layers[l].DrawPerSize, LodPerSize = at, Lods = lods, FirstGroup = _groups };
                _groups += s.Variants.Length * lods;
                _drawDistance = math.max(_drawDistance, layers[l].DrawDistance);
                _largest      = math.max(_largest, s.SizeMax);
            }

            _settings = settings;
            _surface  = surface;
            _params   = p;
            _macro    = macro;
            try { _lattice = ScatterLattice.Create(p, macro.Params.Cover, maxDepth, settings.ToConfig()); }
            catch (ArgumentOutOfRangeException e) { throw new ArgumentException($"ScatterSettings '{settings.name}': {e.Message}"); }
            slots     = math.clamp(slots, 1, ScatterInstance.MaxSlots);
            _minDepth = maxDepth;
            foreach (var l in layers) _minDepth = math.min(_minDepth, l.MinDepth);
            if (forest != null)
            {
                try { _forest = new TerrainForest(forest, trees, surface, roots, p, _lattice, maxDepth, lod.SplitDistance, slots); }
                catch (ArgumentException e) { Debug.LogError($"[TerrainScatter] No forest: {e.Message}"); }
                if (_forest != null)
                {
                    _forestParams = _forest.Params;
                    _minDepth     = math.min(_minDepth, _forestParams.MinDepth);
                    _mostTiles    = _forestParams.Tiles(_forestParams.MinDepth);
                }
            }
            if (grass != null)
            {
                try
                {
                    _grass = new TerrainGrass(grass, grass.ToBiomes(biomes), Array.ConvertAll(biomes, b => GrassSettings.Linear(b.Color)), surface, roots, p,
                                              macro.Params, maxDepth, lod.SplitDistance, slots);
                    _grassParams = _grass.Params;
                    _minDepth    = math.min(_minDepth, _grassParams.MinDepth);
                }
                catch (ArgumentException e) { Debug.LogError($"[TerrainScatter] No grass: {e.Message}"); }
            }
            for (int d = _minDepth; d <= maxDepth; d++)
            {
                int sum = 0;
                foreach (var l in layers) sum += l.Candidates(d);
                _mostCandidates = math.max(_mostCandidates, sum);
                if (d >= colliderDepth) _mostSolid = math.max(_mostSolid, sum + ForestTile.Trees * _forestParams.Tiles(d));
            }

            _allocator = new RangeAllocator(Mathf.NextPowerOfTwo(math.clamp(settings.Capacity, 1024, 1 << ScatterCullJob.IndexBits)), 4);
            _slots     = new Slot[slots];
            _freeSlots = new Stack<int>(slots);
            for (int i = slots - 1; i >= 0; i--) { _slots[i].DrawnAt = -1; _freeSlots.Push(i); }

            _mesh = Combine(settings, out var args);
            int capacity = _allocator.Capacity;
            _layers      = new NativeArray<ScatterLayer>(layers, Allocator.Persistent);
            _rootQuads   = new NativeArray<RootQuad>(roots, Allocator.Persistent);
            _cullLayers  = new NativeArray<ScatterCullLayer>(culls, Allocator.Persistent);
            _args        = new NativeArray<GraphicsBuffer.IndirectDrawIndexedArgs>(args, Allocator.Persistent);
            _cull        = new NativeArray<ScatterCullInstance>(capacity, Allocator.Persistent);
            _ranges      = new NativeArray<ScatterRange>(slots, Allocator.Persistent);
            _positions   = new NativeArray<float4>(slots, Allocator.Persistent);
            _planes      = new NativeArray<float4>(6, Allocator.Persistent);
            _drawn       = new NativeArray<int>(slots, Allocator.Persistent);
            _total       = new NativeArray<int>(1, Allocator.Persistent);
            _picked      = new NativeArray<uint>(capacity, Allocator.Persistent);
            _visible     = new NativeArray<uint>(capacity, Allocator.Persistent);
            _pickedGroup = new NativeArray<ushort>(capacity, Allocator.Persistent);

            _instanceBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, ScatterInstance.Stride);
            _visibleBuffer  = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, sizeof(uint));
            _chunkBuffer    = new GraphicsBuffer(GraphicsBuffer.Target.Structured, slots, 16);
            _argsBuffer     = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments, 2 * _groups, GraphicsBuffer.IndirectDrawIndexedArgs.size);
            var shape = new Vector4[ScatterInstance.MaxLayers];
            for (int l = 0; l < n; l++) shape[l] = new Vector4(layers[l].Align, layers[l].Sink, 1f / layers[l].DrawPerSize, 0f);
            _properties.SetBuffer(InstancesId, _instanceBuffer);
            _properties.SetBuffer(VisibleId, _visibleBuffer);
            _properties.SetBuffer(ChunksId, _chunkBuffer);
            _properties.SetVectorArray(LayersId, shape);
            _forest?.UseChunks(_chunkBuffer);
            _grass?.UseChunks(_chunkBuffer);

            _solids = TerrainSolids.Create(settings, _forest != null && forest.SolidTrunks ? forest.Canopy.Trunks : null, colliderDepth, slots, _mostSolid);
            if (_solids != null) _solidParams = _solids.Params;
            _solidShapes = _solids != null ? _solids.Shapes : new NativeArray<SolidShape>(1, Allocator.Persistent);

            WorldOriginSystem.OriginShifted += OnOriginShifted;
        }

        static void Check(ScatterSettings settings, ScatterLayerSettings s, int l)
        {
            if (s == null) throw new ArgumentException($"ScatterSettings '{settings.name}': layer {l} is empty.");
            if (s.Around != null && settings.AroundOf(l) < 0)
                throw new ArgumentException($"Scatter layer '{s.name}' gathers round '{s.Around.name}', which has to come before it in '{settings.name}'.");
            if (s.Variants == null || s.Variants.Length < 1 || s.Variants.Length > 256)
                throw new ArgumentException($"Scatter layer '{s.name}' needs one to 256 variants.");
            int lods = s.Variants[0]?.Lods?.Length ?? 0;
            if (lods < 1 || lods > MaxLods || (s.LodAtSizes?.Length ?? 0) < lods - 1)
                throw new ArgumentException($"Scatter layer '{s.name}' needs one to {MaxLods} levels to a variant, and a LodAtSizes between each.");
            foreach (var v in s.Variants)
            {
                if (v == null || v.Lods == null || v.Lods.Length != lods)
                    throw new ArgumentException($"Scatter layer '{s.name}': every variant needs {lods} levels, as the first has.");
                foreach (var m in v.Lods)
                    if (m == null || !m.isReadable || m.normals.Length != m.vertexCount)
                        throw new ArgumentException($"Scatter layer '{s.name}': a mesh is missing, unreadable or has no normals.");
            }
        }

        // Every level of every variant in one mesh, so that one call draws them all, and the arguments of
        // each group: twice over, the groups that cast shadows and then the same that do not.
        static Mesh Combine(ScatterSettings settings, out GraphicsBuffer.IndirectDrawIndexedArgs[] args)
        {
            var positions = new List<Vector3>();
            var normals   = new List<Vector3>();
            var colors    = new List<Color32>();
            var indices   = new List<int>();
            var groups    = new List<GraphicsBuffer.IndirectDrawIndexedArgs>();
            foreach (var layer in settings.Layers)
            foreach (var variant in layer.Variants)
            foreach (var m in variant.Lods)
            {
                int first = positions.Count, from = indices.Count;
                positions.AddRange(m.vertices);
                normals.AddRange(m.normals);
                var c = m.colors32;
                for (int i = 0; i < m.vertexCount; i++) colors.Add(c.Length > 0 ? c[i] : new Color32(255, 255, 255, 255));
                foreach (int i in m.triangles) indices.Add(first + i);
                groups.Add(new GraphicsBuffer.IndirectDrawIndexedArgs { indexCountPerInstance = (uint)(indices.Count - from), startIndex = (uint)from });
            }
            groups.AddRange(groups.ToArray());
            args = groups.ToArray();

            var mesh = new Mesh { name = "Scatter", hideFlags = HideFlags.HideAndDontSave, indexFormat = IndexFormat.UInt32 };
            mesh.SetVertices(positions);
            mesh.SetNormals(normals);
            mesh.SetColors(colors);
            mesh.SetIndices(indices, MeshTopology.Triangles, 0, false);
            mesh.UploadMeshData(false);
            return mesh;
        }

        // -- The chunk's life ------------------------------------------------

        public bool Take(NodeId node, TerrainChunk chunk, in ChunkSamples samples)
        {
            // An Ocean chunk is all under water that nothing shows through.
            if (node.Depth < _minDepth || chunk.Kind == ChunkKind.Ocean) return false;
            if (_freeSlots.Count == 0) { Refuse("chunks"); return false; }
            long started = Stopwatch.GetTimestamp();
            using var marker = s_Take.Auto();

            int slot = _freeSlots.Pop();
            ref var s = ref _slots[slot];
            s.Anchor  = chunk.Anchor;
            s.Placing = true;
            s.Shown   = false;
            chunk.ContentSlot = slot;
            _ranges[slot] = default;
            Place(slot, node.Depth);
            if (node.Depth >= _forestParams.MinDepth) _forest?.Take(slot, node);
            if (node.Depth >= _grassParams.MinDepth)  _grass?.Take(slot, node);
            _solids?.Take(slot, chunk);

            var output = _outputs.Count > 0 ? _outputs.Pop() : new Output(_mostCandidates, _mostTiles, _grass != null ? _params.Resolution * _params.Resolution : 0, _mostSolid);
            var handle = new ScatterPlaceJob
            {
                Surface = _surface, Roots = _rootQuads, Node = node, Anchor = chunk.Anchor, Params = _params,
                Macro = _macro.Params, Lattice = _lattice, Resolution = _params.Resolution, Slot = slot,
                MacroTexels = _macro.Texels, MacroDrainage = _macro.Drainage, Layers = _layers,
                BasePoints = samples.BasePoints, BaseNormals = samples.BaseNormals, Heights = samples.Heights,
                CoarsePoints = samples.CoarsePoints, CoarseNormals = samples.CoarseNormals, CoarseHeights = samples.CoarseHeights,
                Climates = samples.Climates, Covers = samples.Covers,
                Instances = output.Instances, Cull = output.Cull, Placed = output.Placed,
                Forest = _forestParams, Trees = output.Trees, Tiles = output.Tiles, TileCull = output.TileCull, Planted = output.Planted,
                Grass = _grassParams, GrassCopy = output.Ground, GrassBlocks = output.GrassBlocks, Copied = output.Copied,
                Solid = _solidParams, Shapes = _solidShapes, Things = output.Solid, Solids = output.Solids,
            }.Schedule();
            JobHandle.ScheduleBatchedJobs();
            _placing.Add(new Placing { Handle = handle, Samples = samples, Output = output, Node = node, Slot = slot, Ticket = s.Ticket });
            _frameTicks += Stopwatch.GetTimestamp() - started;
            return true;
        }

        public void Show(TerrainChunk chunk)
        {
            int slot = chunk.ContentSlot;
            if (slot < 0) return;
            _slots[slot].Shown = true;
            if (_slots[slot].Placing) LateChunks++;
            Draw(slot, true);
            _forest?.Show(slot, true);
            _grass?.Show(slot, true);
            _solids?.Show(slot, true);
        }

        public void Hide(TerrainChunk chunk)
        {
            int slot = chunk.ContentSlot;
            if (slot < 0) return;
            _slots[slot].Shown = false;
            Draw(slot, false);
            _forest?.Show(slot, false);
            _grass?.Show(slot, false);
            _solids?.Show(slot, false);
        }

        public void Release(TerrainChunk chunk)
        {
            int slot = chunk.ContentSlot;
            if (slot < 0) return;
            chunk.ContentSlot = -1;
            FreeSlot(slot);
        }

        void FreeSlot(int slot)
        {
            Draw(slot, false);
            _forest?.Release(slot);
            _grass?.Release(slot);
            _solids?.Release(slot);
            var r = _ranges[slot];
            if (r.Count > 0)
            {
                _allocator.Free(r.Start, r.Count);
                Resident -= r.Count;
            }
            _ranges[slot] = default;
            ref var s = ref _slots[slot];
            s.Shown = s.Placing = false;
            s.Ticket++;
            _freeSlots.Push(slot);
        }

        // Keeps the list of slots to draw: those shown and with something on them.
        void Draw(int slot, bool on)
        {
            ref var s = ref _slots[slot];
            on &= s.Shown && _ranges[slot].Count > 0;
            if (on == s.DrawnAt >= 0) return;
            if (on)
            {
                s.DrawnAt = _drawnCount;
                _drawn[_drawnCount++] = slot;
                return;
            }
            int last = _drawn[--_drawnCount];
            _drawn[s.DrawnAt] = last;
            _slots[last].DrawnAt = s.DrawnAt;
            s.DrawnAt = -1;
        }

        // Where the chunk is in render space, from its anchor as its transform is (TerrainChunk.Rebase).
        void Place(int slot, float depth)
        {
            _positions[slot] = new float4((float3)(_slots[slot].Anchor - WorldOriginSystem.WorldOrigin), depth);
            _dirtyFrom = math.min(_dirtyFrom, slot);
            _dirtyTo   = math.max(_dirtyTo, slot);
        }

        // A rebase moves the chunks, and rocks are drawn from where their chunks are. Uploaded at once, so
        // that it holds whether or not this frame's draw has been issued.
        void OnOriginShifted()
        {
            for (int i = 0; i < _slots.Length; i++) Place(i, _positions[i].w);
            UploadPositions();
        }

        void UploadPositions()
        {
            if (_dirtyTo < _dirtyFrom) return;
            _chunkBuffer.SetData(_positions, _dirtyFrom, _dirtyFrom, _dirtyTo - _dirtyFrom + 1);
            _dirtyFrom = int.MaxValue;
            _dirtyTo   = -1;
        }

        // -- The frame -------------------------------------------------------

        // Lands what the jobs have finished. Once a frame, after the selector and the scheduler.
        void Collect(bool wait)
        {
            if (PauseLanding && !wait) return;
            for (int i = _placing.Count - 1; i >= 0; i--)
            {
                var p = _placing[i];
                if (!wait && !p.Handle.IsCompleted) continue;
                p.Handle.Complete();
                _placing[i] = _placing[_placing.Count - 1];
                _placing.RemoveAt(_placing.Count - 1);
                p.Samples.Dispose();
                Land(p);
                _outputs.Push(p.Output);
            }
        }

        void Land(in Placing p)
        {
            var placed = p.Output.Placed[0];
            PlacedChunks++;
            var ratio = ProfilerUnsafeUtility.TimestampToNanosecondsConversionRatio;
            PlaceMilliseconds += placed.Ticks * (double)ratio.Numerator / ratio.Denominator * 1e-6;
            bool trees = _forest != null && p.Node.Depth >= _forestParams.MinDepth;
            var  planted = p.Output.Planted[0];
            if (trees) _forest.Count(planted);
            bool grass = _grass != null && p.Node.Depth >= _grassParams.MinDepth;
            if (grass) _grass.Count(p.Output.Copied[0]);
            // The chunk may have gone while the job ran.
            if (_slots[p.Slot].Ticket != p.Ticket) return;
            _slots[p.Slot].Placing = false;
            if (trees) _forest.Land(p.Slot, p.Output.Trees, p.Output.Tiles, p.Output.TileCull, planted);
            if (grass) _grass.Land(p.Slot, p.Output.Ground, p.Output.GrassBlocks, p.Output.Copied[0]);
            if (_solidParams.Carries(p.Node.Depth)) _solids.Land(p.Slot, p.Output.Solid, p.Output.Solids[0]);
            if (placed.Count == 0) return;

            int start = _allocator.Allocate(placed.Count);
            if (start < 0) { Refuse("things"); return; }
            using (s_Upload.Auto()) _instanceBuffer.SetData(p.Output.Instances, 0, start, placed.Count);
            NativeArray<ScatterCullInstance>.Copy(p.Output.Cull, 0, _cull, start, placed.Count);
            _ranges[p.Slot] = new ScatterRange { Start = start, Count = placed.Count, Centre = placed.Centre, Radius = placed.Radius };
            Resident += placed.Count;
            Draw(p.Slot, true);
        }

        void Refuse(string what)
        {
            RefusedChunks++;
            if (_fullWarned) return;
            _fullWarned = true;
            Debug.LogWarning($"[TerrainScatter] No room for more {what}: a chunk comes up bare. Raise the Capacity of " +
                             $"'{_settings.name}' ({_allocator.Capacity:N0}), or thin or shorten its layers.");
        }

        // Culls for the camera and draws, for every camera. After any rebase of the frame, so that the
        // bounds it gives are round the camera (WorldOriginSystem runs first in LateUpdate).
        public void Draw(Camera camera)
        {
            long started = Stopwatch.GetTimestamp();
            using (s_Collect.Auto()) Collect(false);
            UploadPositions();
            _total[0] = 0;
            float3 at = 0f;
            if (camera != null)
            {
                at = camera.transform.position;
                GeometryUtility.CalculateFrustumPlanes(camera, _cameraPlanes);
                for (int i = 0; i < 6; i++) _planes[i] = new float4(_cameraPlanes[i].normal, _cameraPlanes[i].distance);
            }
            if (camera != null && _drawnCount > 0)
            {
                using (s_Cull.Auto())
                {
                    new ScatterCullJob
                    {
                        Camera = at, ShadowDistance = _settings.ShadowDistance, Drawn = _drawnCount, Groups = _groups,
                        Planes = _planes, DrawnSlots = _drawn, Positions = _positions, Ranges = _ranges, Instances = _cull,
                        Layers = _cullLayers, Picked = _picked, PickedGroup = _pickedGroup, Visible = _visible, Args = _args, Total = _total,
                    }.Run();
                }
                using (s_Draw.Auto())
                    if (_total[0] > 0)
                    {
                        _visibleBuffer.SetData(_visible, 0, 0, _total[0]);
                        _argsBuffer.SetData(_args);
                        Issue(at, 0, ShadowCastingMode.On, _settings.ShadowDistance + 3f * _largest);
                        Issue(at, _groups, ShadowCastingMode.Off, _drawDistance);
                    }
            }
            _forest?.Begin();
            _grass?.Begin();
            for (int i = 0; i < _placing.Count; i++)
            {
                var p = _placing[i];
                if (_slots[p.Slot].Ticket != p.Ticket || !_slots[p.Slot].Shown) continue;
                _forest?.Hold(p.Node);
                _grass?.Hold(p.Node);
            }
            if (camera != null)
            {
                _forest?.Draw(at, _planes, _positions, _settings.ShadowDistance);
                _grass?.Draw(camera, _planes, _positions);
                _solids?.Frame(at, _positions);
            }
            else
            {
                _forest?.DrawNothing();
                _grass?.DrawNothing();
            }
            _frameTicks += Stopwatch.GetTimestamp() - started;
            LastFrameMs  = (float)(_frameTicks * 1000.0 / Stopwatch.Frequency);
            _frameTicks  = 0;
        }

        void Issue(float3 camera, int firstGroup, ShadowCastingMode shadows, float reach)
        {
            uint any = 0;
            for (int g = firstGroup; g < firstGroup + _groups; g++) any |= _args[g].instanceCount;
            if (any == 0) return;
            var rp = new RenderParams(_settings.Material)
            {
                matProps = _properties, worldBounds = new Bounds(camera, Vector3.one * (2f * reach)),
                shadowCastingMode = shadows, receiveShadows = true,
            };
            Graphics.RenderMeshIndirect(rp, _mesh, _argsBuffer, _groups, firstGroup);
        }

        // -- For tests and tools ---------------------------------------------

        // Waits for every job and lands it.
        public void CompletePlacing() => Collect(true);

        // Makes everything in range of the camera solid at once.
        public void SettleSolids(Camera camera) => _solids?.Settle(camera.transform.position, _positions);

        // The rocks a chunk carries, as the GPU has them. Allocates.
        public ScatterInstance[] InstancesOf(TerrainChunk chunk)
        {
            if (chunk.ContentSlot < 0 || _ranges[chunk.ContentSlot].Count == 0) return Array.Empty<ScatterInstance>();
            var r = _ranges[chunk.ContentSlot];
            var a = new ScatterInstance[r.Count];
            _instanceBuffer.GetData(a, 0, r.Start, r.Count);
            return a;
        }

        // Every tuft of the chunks in the picture (TerrainGrass.StandAll).
        public List<TerrainGrass.Probed> StandAllGrass(Camera camera) => _grass.StandAll(camera, _positions);

        public float3 RenderPosition(TerrainChunk chunk) => _positions[chunk.ContentSlot].xyz;

        // After the selector and scheduler, which let go of every chunk, and before the macro maps, which
        // the jobs read.
        public void Dispose()
        {
            WorldOriginSystem.OriginShifted -= OnOriginShifted;
            foreach (var p in _placing)
            {
                p.Handle.Complete();
                p.Samples.Dispose();
                p.Output.Dispose();
            }
            _placing.Clear();
            foreach (var o in _outputs) o.Dispose();
            _outputs.Clear();
            _forest?.Dispose();
            _grass?.Dispose();
            if (_solids != null) _solids.Dispose(); else _solidShapes.Dispose();
            if (PlacedChunks > 0)
                Debug.Log($"[TerrainScatter] Peak buffer use {_allocator.Peak:N0} of {_allocator.Capacity:N0}; {PlacedChunks:N0} chunks placed at " +
                          $"{PlaceMilliseconds / PlacedChunks:F3} ms each, {LateChunks:N0} shown before their rocks, {RefusedChunks:N0} refused.");
            _layers.Dispose(); _rootQuads.Dispose(); _cullLayers.Dispose(); _args.Dispose(); _cull.Dispose(); _ranges.Dispose(); _positions.Dispose();
            _planes.Dispose(); _drawn.Dispose(); _total.Dispose(); _picked.Dispose(); _visible.Dispose(); _pickedGroup.Dispose();
            _instanceBuffer.Dispose(); _visibleBuffer.Dispose(); _chunkBuffer.Dispose(); _argsBuffer.Dispose();
            if (Application.isPlaying) UnityEngine.Object.Destroy(_mesh); else UnityEngine.Object.DestroyImmediate(_mesh);
        }
    }
}
