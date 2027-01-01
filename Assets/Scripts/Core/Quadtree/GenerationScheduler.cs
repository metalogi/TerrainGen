using System;
using System.Collections.Generic;
using System.Diagnostics;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Rendering;
using Sonoma.Core.Content;
using Sonoma.Core.CoordinateSpace;
using Sonoma.Core.Generation;
using Sonoma.Core.Rendering;
using Sonoma.Core.Surface;

namespace Sonoma.Core.Quadtree
{
    // Owns chunk generation: what to build, in what order, how many at once, and how much of
    // the main thread to spend landing the results.
    //
    // The prototype ran a plain FIFO queue and built whatever it dequeued. Moving the camera
    // quickly enqueued nodes that were collapsed before they generated; the collapse disposed
    // the node but left it queued, and the queue later built a chunk for a node nothing
    // referenced, registered it, and leaked the GameObject forever
    // (SonomaRevisedPlan.md section 2.4). The fix here is that "wanted" is checked twice --
    // before scheduling and again on completion -- and a result nobody wants is disposed
    // rather than shown.
    public class GenerationScheduler
    {
        public struct Request : IComparable<Request>
        {
            public NodeId Node;
            public double Priority;         // distance / node size; smaller is more urgent
            public int CompareTo(Request o) => Priority.CompareTo(o.Priority);
        }

        struct Pending
        {
            public NodeId  Node;
            public double3 Anchor;
            public JobHandle Handle;
            public Mesh.MeshDataArray MeshData;

            public NativeArray<double3> BasePoints,  CoarsePoints;
            public NativeArray<float3>  BaseNormals, CoarseNormals;
            public NativeArray<float>   Heights,     CoarseHeights;
            public NativeArray<uint>    Climates,    CoarseClimates;
            public NativeArray<ushort>  Covers,      CoarseCovers;
            public NativeArray<float>   HeightBounds;
            public NativeArray<float3>  VertexBounds;

            // A collider depth's second mesh (M6c), written by ChunkColliderJob beside the mesh job;
            // not created elsewhere.
            public bool                 Collides;
            public Mesh.MeshDataArray   ColliderData;
            public NativeArray<float3>  ColliderBounds;

            // The writable mesh data nobody applied, for a result thrown away.
            public void DisposeMeshData()
            {
                MeshData.Dispose();
                if (Collides) ColliderData.Dispose();
            }

            public void DisposeBuffers()
            {
                if (ColliderBounds.IsCreated) ColliderBounds.Dispose();
                if (BasePoints.IsCreated)    BasePoints.Dispose();
                if (BaseNormals.IsCreated)   BaseNormals.Dispose();
                if (Heights.IsCreated)       Heights.Dispose();
                if (CoarsePoints.IsCreated)  CoarsePoints.Dispose();
                if (CoarseNormals.IsCreated) CoarseNormals.Dispose();
                if (CoarseHeights.IsCreated) CoarseHeights.Dispose();
                if (Climates.IsCreated)       Climates.Dispose();
                if (CoarseClimates.IsCreated) CoarseClimates.Dispose();
                if (Covers.IsCreated)         Covers.Dispose();
                if (CoarseCovers.IsCreated)   CoarseCovers.Dispose();
                if (HeightBounds.IsCreated)  HeightBounds.Dispose();
                if (VertexBounds.IsCreated)  VertexBounds.Dispose();
            }
        }

        readonly SurfaceDef   _surface;
        readonly RootQuad[]   _roots;
        readonly HeightParams _params;
        readonly ChunkPool    _pool;
        readonly int          _resolution;
        readonly float        _skirtDepth;
        readonly float        _skirtFraction;
        readonly int          _maxInFlight;
        readonly float        _uploadBudgetMs;
        readonly bool         _flipWinding;
        readonly MacroMaps    _macro;
        readonly bool         _ownsMacro;
        readonly OceanParams  _ocean;
        readonly bool         _skirts;
        readonly int          _colliderMinDepth;

        // What the mesh job sizes its buffers with (S1): the vertex layout, allocated once for the
        // scheduler's life rather than a Temp per chunk, and the index buffers for this resolution
        // and winding, single and doubled. All read [ReadOnly] by every job in flight.
        //
        // The scheduler owns all three. The index buffers used to be ChunkMeshBuffers' static
        // cache, which TerrainRoot.OnDestroy freed whole: a second TerrainRoot destroyed while
        // this one lived, in an additive scene, would free arrays this scheduler still hands to
        // every job. Not readonly: Dispose on a readonly field frees a copy, and a second Dispose
        // would free the array again.
        NativeArray<VertexAttributeDescriptor> _attributes;
        NativeArray<ushort> _indices, _doubledIndices;
        // The collider mesh's one position attribute (M6c), made only with collider depths.
        NativeArray<VertexAttributeDescriptor> _colliderAttributes;

        // A chunk uploaded at a collider depth whose collider mesh is being cooked on a worker
        // (M6c, step 3). It is held here, hidden, and handed to the selector only once its collider
        // is attached, so nothing at a collider depth is ever drawn without collision.
        struct Baking
        {
            public TerrainChunk Chunk;
            public JobHandle    Handle;
            public float        MinHeight, MaxHeight;
        }

        // Room from the start: grown on demand, a frame long after start-up allocates when more bakes
        // wait or land at once than ever before.
        const int BakeRoom = 256;
        readonly Dictionary<NodeId, Baking> _baking      = new Dictionary<NodeId, Baking>(BakeRoom);
        readonly List<NodeId>               _bakesLanded = new List<NodeId>(BakeRoom);

        readonly List<Request>                _heap     = new List<Request>();
        // Where each queued node sits in _heap, maintained by every swap. It is what makes
        // Enqueue able to re-price a node already in the queue in O(log n) instead of
        // dropping the new priority on the floor; see Enqueue.
        readonly Dictionary<NodeId, int>      _heapAt   = new Dictionary<NodeId, int>();
        readonly HashSet<NodeId>              _wanted   = new HashSet<NodeId>();
        readonly Dictionary<NodeId, Pending>  _inFlight = new Dictionary<NodeId, Pending>();
        readonly List<NodeId>                 _finished = new List<NodeId>();
        readonly Stopwatch                    _clock    = new Stopwatch();

        // One sample per chunk landed, so the Profiler (and a ProfilerRecorder) gives the main
        // thread's cost per upload directly, against the UploadBudgetMs it is bounded by.
        static readonly ProfilerMarker s_Upload = new ProfilerMarker("GenerationScheduler.Upload");

        // The two halves of Update (M6a, step 1). Collect is inclusive of the uploads inside it,
        // so its excess over Upload is the completion polling and the "still wanted" checks.
        static readonly ProfilerMarker s_Schedule = new ProfilerMarker("GenerationScheduler.ScheduleWork");
        static readonly ProfilerMarker s_Collect  = new ProfilerMarker("GenerationScheduler.CollectResults");
        // One sample per baked collider attached (M6c), inside CollectResults.
        static readonly ProfilerMarker s_Attach   = new ProfilerMarker("GenerationScheduler.AttachCollider");

        // What the mesh job measured, handed on with the chunk. The selector needs the
        // height bounds for its bounding sphere and would otherwise have to walk the mesh
        // again on the main thread to get numbers the job already had.
        public readonly struct Result
        {
            public readonly NodeId       Node;
            public readonly TerrainChunk Chunk;
            public readonly float        MinHeight, MaxHeight;

            // What the chunk draws (ocean-a, A9) is the chunk's own Kind, set before it is handed
            // over. It does not enter selection.
            public Result(NodeId node, TerrainChunk chunk, float minHeight, float maxHeight)
            {
                Node = node; Chunk = chunk; MinHeight = minHeight; MaxHeight = maxHeight;
            }
        }

        public event Action<Result> ChunkReady;

        // What travels with the chunks (M7d), offered each one's samples as it is uploaded; null for
        // none.
        public IChunkContent Content { get; set; }

        // Whether Upload names each chunk's GameObject after its node (M6a, step 4). The name is an
        // interpolated string, a managed allocation per chunk built, for the Editor's Hierarchy
        // alone, so it is on only in the Editor and a build leaves every chunk "Chunk", the name
        // ChunkPool gives it. LodSelectorTests turns it off to measure the rest of the upload.
        public bool NameChunks { get; set; } = Application.isEditor;

        public int QueuedCount   => _heap.Count;
        public int InFlightCount => _inFlight.Count;
        // Collider bakes on workers, whose chunks are uploaded and not yet handed over (M6c).
        public int BakingCount   => _baking.Count;
        // The shallowest depth with colliders, int.MaxValue for none.
        public int ColliderMinDepth => _colliderMinDepth;

        // Every chunk uploaded since this scheduler was made, and the main thread's time in them,
        // for the debug overlay (M6b, step 1), which turns the difference over its window into a
        // rate and a time per chunk. Timed by Stopwatch timestamps, so they run in a release build
        // too, where the Upload marker records nothing.
        public long   UploadCount        { get; private set; }
        public double UploadMilliseconds { get; private set; }

        // macro is the terrain's macro maps, which must outlive this scheduler: Dispose
        // completes every job that reads them, and only then may they be freed. Null means no
        // macro layer, and the scheduler then makes and owns a disabled one-texel map, because
        // the sample jobs need a constructed array either way.
        //
        // ocean is the sea, default for none (ocean-a). With one the mesh job decides each chunk's
        // kind and the pool must have been given the ocean material.
        //
        // skirts is TerrainSettings.SkirtsEnabled, and the one way to turn skirts off: the scheduler
        // then zeroes skirtDepth and skirtFraction itself, and hangs no water skirt either. It is
        // required, because a zero depth and fraction alone no longer mean skirts off: the water's
        // chord sag hangs whenever skirts are on (ChunkMeshLayout.WaterChordSag), so with skirts
        // defaulting on, a caller turning them off the old way would get a water skirt kilometres
        // long at coarse depths while the terrain hung none.
        //
        // colliderMinDepth is the shallowest depth whose chunks collide (M6c), from
        // ColliderMinDepthFor; int.MaxValue, the default, gives no chunk a collider.
        public GenerationScheduler(in SurfaceDef surface, RootQuad[] roots, in HeightParams p,
                                   ChunkPool pool, bool skirts, float skirtDepth, float skirtFraction,
                                   int maxInFlight, float uploadBudgetMs, MacroMaps macro = null,
                                   OceanParams ocean = default, int colliderMinDepth = int.MaxValue)
        {
            _colliderMinDepth = colliderMinDepth;
            if (colliderMinDepth != int.MaxValue)
                _colliderAttributes = new NativeArray<VertexAttributeDescriptor>(
                                          ChunkColliderJob.ColliderAttributes(), Allocator.Persistent);
            _surface        = surface;
            _roots          = roots;
            _params         = p;
            _pool           = pool;
            _resolution     = p.Resolution;
            _skirtDepth     = skirts ? skirtDepth    : 0f;
            _skirtFraction  = skirts ? skirtFraction : 0f;
            _maxInFlight    = math.max(1, maxInFlight);
            _uploadBudgetMs = math.max(0.1f, uploadBudgetMs);
            _flipWinding    = SurfaceMath.UvFrameIsRightHanded(surface);
            _ownsMacro      = macro == null;
            _macro          = macro ?? MacroMaps.Disabled();
            _ocean          = ocean;
            _skirts         = skirts;
            _attributes     = new NativeArray<VertexAttributeDescriptor>(
                                  ChunkMeshBuffers.VertexAttributes(), Allocator.Persistent);
            _indices        = new NativeArray<ushort>(ChunkMeshLayout.BuildIndices(_resolution, _flipWinding),
                                                      Allocator.Persistent);
            // Without an ocean no chunk is Coast and the doubled buffer is never read, so it is not
            // built: at R above 179 it cannot be. The job still needs a constructed array, so it
            // gets the single one again.
            _doubledIndices = ocean.Enabled
                ? new NativeArray<ushort>(ChunkMeshLayout.BuildIndices(_resolution, _flipWinding, true),
                                          Allocator.Persistent)
                : _indices;
        }

        // TerrainSettings.ColliderDepths as the shallowest depth with colliders: the finest
        // colliderDepths depths of maxDepth, and int.MaxValue for none.
        public static int ColliderMinDepthFor(int maxDepth, int colliderDepths) =>
            colliderDepths <= 0 ? int.MaxValue : math.max(0, maxDepth - colliderDepths + 1);

        // Requests a node, or re-prices one already queued.
        //
        // The re-pricing is not an optimisation. Priority is distance / node size and the
        // camera moves, so the number a node was first sighted with goes stale immediately:
        // the preload margin enters a node at PreloadFactor * SplitFactor node sizes, and by
        // the time the camera arrives that same node is the one the tree is waiting on to
        // split. Keeping the first-sighting value left it behind every entry whose own stale
        // priority happened to be smaller -- including nodes the camera had since flown away
        // from -- so the atomic swap held the parent at coarse LOD exactly as it did before
        // preload existed. LodSelector.Want calls this every frame for a node that has no
        // chunk yet, which is what keeps the queue ordered by where the camera is now.
        public void Enqueue(NodeId node, double priority)
        {
            _wanted.Add(node);
            // A node whose collider is baking is built already: it lands when the bake does.
            if (_inFlight.ContainsKey(node) || _baking.ContainsKey(node)) return;

            if (_heapAt.TryGetValue(node, out int at))
            {
                if (_heap[at].Priority == priority) return;
                var repriced = _heap[at];
                repriced.Priority = priority;
                _heap[at] = repriced;
                // The priority can move either way -- a node the camera is leaving gets less
                // urgent -- so sift both directions. Exactly one of them does anything.
                SiftDown(SiftUp(at));
                return;
            }

            _heap.Add(new Request { Node = node, Priority = priority });
            _heapAt[node] = _heap.Count - 1;
            SiftUp(_heap.Count - 1);
        }

        // Drops a node from the wanted set. Anything already in flight for it finishes on the
        // worker thread -- there is no way to interrupt a running job -- but its result is
        // thrown away rather than turned into a chunk.
        public void Cancel(NodeId node) => _wanted.Remove(node);

        public void Update()
        {
            using (s_Schedule.Auto()) ScheduleWork();
            using (s_Collect.Auto())  CollectResults();
        }

        void ScheduleWork()
        {
            while (_inFlight.Count < _maxInFlight && _heap.Count > 0)
            {
                var req = HeapPop();

                // First "still wanted?" check: nodes cancelled while queued never start.
                if (!_wanted.Contains(req.Node)) continue;
                if (_inFlight.ContainsKey(req.Node) || _baking.ContainsKey(req.Node)) continue;

                _inFlight[req.Node] = Schedule(req.Node);
            }
        }

        Pending Schedule(NodeId node)
        {
            var root  = _roots[node.Quad];
            int R     = _resolution;
            int oct   = _params.MaxOctave(node.Depth);
            int coarseOct = _params.MaxOctave(node.Depth - 1);

            int samples = ChunkMeshLayout.SampleCount(R);
            int coarse  = ChunkMeshLayout.CoarseCount(R);

            var p = new Pending
            {
                Node          = node,
                Anchor        = SurfaceMath.SurfacePoint(_surface, root,
                                    0.5 * (node.UMin + node.UMax), 0.5 * (node.VMin + node.VMax)),
                BasePoints    = new NativeArray<double3>(samples, Allocator.Persistent, NativeArrayOptions.UninitializedMemory),
                BaseNormals   = new NativeArray<float3>(samples,  Allocator.Persistent, NativeArrayOptions.UninitializedMemory),
                Heights       = new NativeArray<float>(samples,   Allocator.Persistent, NativeArrayOptions.UninitializedMemory),
                CoarsePoints  = new NativeArray<double3>(coarse,  Allocator.Persistent, NativeArrayOptions.UninitializedMemory),
                CoarseNormals = new NativeArray<float3>(coarse,   Allocator.Persistent, NativeArrayOptions.UninitializedMemory),
                CoarseHeights = new NativeArray<float>(coarse,    Allocator.Persistent, NativeArrayOptions.UninitializedMemory),
                Climates       = new NativeArray<uint>(samples,   Allocator.Persistent, NativeArrayOptions.UninitializedMemory),
                CoarseClimates = new NativeArray<uint>(coarse,    Allocator.Persistent, NativeArrayOptions.UninitializedMemory),
                Covers         = new NativeArray<ushort>(samples, Allocator.Persistent, NativeArrayOptions.UninitializedMemory),
                CoarseCovers   = new NativeArray<ushort>(coarse,  Allocator.Persistent, NativeArrayOptions.UninitializedMemory),
                HeightBounds  = new NativeArray<float>(ChunkMeshJob.HeightBoundsCount, Allocator.Persistent),
                VertexBounds  = new NativeArray<float3>(2,        Allocator.Persistent),
                MeshData      = Mesh.AllocateWritableMeshData(1),
            };

            // The mesh job sets the buffer parameters, the index data and the submeshes itself,
            // since the chunk's kind, and so its size, is known only once its heights are (S1).
            var data = p.MeshData[0];

            // Each job reads the macro at its own band's level, as it takes its own octaves --
            // the fine one at this depth's, the coarse one at the parent's -- and derives that
            // level from its node itself.
            var fine = new HeightSampleJob
            {
                Surface = _surface, Root = root, Node = node, Params = _params,
                MaxOctave = oct, Resolution = R,
                Macro = _macro.Params, MacroTexels = _macro.Texels, MacroDrainage = _macro.Drainage,
                BasePoints = p.BasePoints, BaseNormals = p.BaseNormals, Heights = p.Heights,
                Climates = p.Climates, Covers = p.Covers,
            }.Schedule(samples, 64);

            var coarseJob = new CoarseHeightSampleJob
            {
                Surface = _surface, Root = root, Node = node, Params = _params,
                MaxOctave = coarseOct, Resolution = R,
                Macro = _macro.Params, MacroTexels = _macro.Texels, MacroDrainage = _macro.Drainage,
                BasePoints = p.CoarsePoints, BaseNormals = p.CoarseNormals, Heights = p.CoarseHeights,
                Climates = p.CoarseClimates, Covers = p.CoarseCovers,
            }.Schedule(coarse, 64);

            double nominal  = LodMath.NominalSize(_params.S0, node.Depth);
            float  sag      = ChunkMeshLayout.SkirtChordSag(_surface, _skirtFraction, nominal, R);
            float  waterSag = _ocean.Enabled ? ChunkMeshLayout.WaterChordSag(_surface, _skirts, nominal, R) : 0f;
            var mesh = new ChunkMeshJob
            {
                Resolution = R, Anchor = p.Anchor, Depth = node.Depth,
                SkirtDepth = _skirtDepth, SkirtFraction = _skirtFraction, ChordSag = sag,
                Ocean = _ocean, WaterSkirtDrop = ChunkMeshLayout.WaterSkirtDrop(_skirtDepth, _skirtFraction, waterSag,
                                                     _skirts ? _ocean.WaveAmplitude : 0f),
                BasePoints = p.BasePoints, BaseNormals = p.BaseNormals, Heights = p.Heights,
                Climates = p.Climates, Covers = p.Covers,
                CoarseBasePoints = p.CoarsePoints, CoarseBaseNormals = p.CoarseNormals,
                CoarseHeights = p.CoarseHeights, CoarseClimates = p.CoarseClimates, CoarseCovers = p.CoarseCovers,
                VertexAttributes = _attributes, Indices = _indices, DoubledIndices = _doubledIndices,
                Mesh = data, HeightBounds = p.HeightBounds, VertexBounds = p.VertexBounds,
            }.Schedule(JobHandle.CombineDependencies(fine, coarseJob));

            // A collider depth's collider mesh, from the fine samples alone, beside the mesh job:
            // both only read them (M6c, step 2).
            if (node.Depth >= _colliderMinDepth)
            {
                p.Collides       = true;
                p.ColliderData   = Mesh.AllocateWritableMeshData(1);
                p.ColliderBounds = new NativeArray<float3>(2, Allocator.Persistent);
                var collider = new ChunkColliderJob
                {
                    Resolution = R, Anchor = p.Anchor,
                    BasePoints = p.BasePoints, BaseNormals = p.BaseNormals, Heights = p.Heights,
                    VertexAttributes = _colliderAttributes, Indices = _indices,
                    Mesh = p.ColliderData[0], Bounds = p.ColliderBounds,
                }.Schedule(fine);
                mesh = JobHandle.CombineDependencies(mesh, collider);
            }

            p.Handle = mesh;
            JobHandle.ScheduleBatchedJobs();
            return p;
        }

        void CollectResults()
        {
            _clock.Restart();
            // Bakes first: their chunks were built a frame or more ago, and are what the tree waits on.
            if (_baking.Count > 0) CollectBakes();
            _finished.Clear();

            foreach (var kv in _inFlight)
                if (kv.Value.Handle.IsCompleted)
                    _finished.Add(kv.Key);

            foreach (var node in _finished)
            {
                // Uploads are bounded by wall-clock time, not by a chunk count: a 129-vertex
                // chunk costs an order of magnitude more to upload than a 33-vertex one, so a
                // fixed count is a budget for the wrong thing.
                if (_clock.Elapsed.TotalMilliseconds > _uploadBudgetMs) break;

                var p = _inFlight[node];
                _inFlight.Remove(node);
                p.Handle.Complete();          // already true; makes the safety system happy

                // Second "still wanted?" check. Between scheduling and now the node may have
                // been collapsed; if so its buffers go back and nothing is ever shown.
                if (!_wanted.Contains(node))
                {
                    p.DisposeMeshData();
                    p.DisposeBuffers();
                    continue;
                }

                Upload(p);
            }
        }

        // Hands over each chunk whose collider has cooked (M6c, step 3), under the same budget as
        // the uploads: attaching is main-thread work, if a small one once the mesh is baked.
        void CollectBakes()
        {
            _bakesLanded.Clear();
            foreach (var kv in _baking)
                if (kv.Value.Handle.IsCompleted)
                    _bakesLanded.Add(kv.Key);

            foreach (var node in _bakesLanded)
            {
                if (_clock.Elapsed.TotalMilliseconds > _uploadBudgetMs) break;

                var b = _baking[node];
                _baking.Remove(node);
                b.Handle.Complete();

                // The third "still wanted?" check, for a node collapsed while its collider cooked.
                if (!_wanted.Contains(node))
                {
                    _pool.Release(b.Chunk);
                    continue;
                }

                long started = Stopwatch.GetTimestamp();
                using (s_Attach.Auto()) b.Chunk.AttachCollider(ColliderBakeJob.Options);
                UploadMilliseconds += (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
                ChunkReady?.Invoke(new Result(node, b.Chunk, b.MinHeight, b.MaxHeight));
            }
        }

        void Upload(Pending p)
        {
            using var marker = s_Upload.Auto();
            long started = Stopwatch.GetTimestamp();

            // The job wrote the indices and submeshes, for the kind it decided (S1); the chunk
            // takes that kind's materials, one per submesh.
            var kind  = (ChunkKind)(int)p.HeightBounds[ChunkMeshJob.KindSlot];
            var chunk = _pool.Acquire();
            var mesh  = chunk.Mesh;

            Mesh.ApplyAndDisposeWritableMeshData(p.MeshData, mesh, MeshUpdateFlags.DontRecalculateBounds);
            chunk.SetKind(kind, _pool.Materials(kind));

            // Bounds are the box the job drew round every vertex and morph target, skirts
            // included, so no recalculation pass walks the mesh again on the main thread. They
            // used to be a cube round the base anchor padded by the absolute elevation: kilometres
            // of pad on a 20 m chunk, which made the deepest chunks' bounds hundreds of times
            // their size.
            float minH = p.HeightBounds[ChunkMeshJob.MinHeightSlot], maxH = p.HeightBounds[ChunkMeshJob.MaxHeightSlot];
            float3 lo = p.VertexBounds[0], hi = p.VertexBounds[1];
            mesh.bounds = new Bounds((Vector3)(0.5f * (lo + hi)), (Vector3)(hi - lo));

            chunk.Anchor = p.Anchor;
            chunk.Rebase(WorldOriginSystem.WorldOrigin);
            if (NameChunks) chunk.gameObject.name = $"Chunk_q{p.Node.Quad}_d{p.Node.Depth}_{p.Node.X}_{p.Node.Y}";

            // The collider (M6c). Disabled first in either case: a chunk from the pool may still
            // carry the collider of the node it last drew, which must not collide while its mesh is
            // rewritten, or at all at a depth without colliders (TerrainChunk.DetachCollider).
            chunk.DetachCollider();
            if (p.Collides)
            {
                var colliderMesh = chunk.EnsureColliderMesh();
                Mesh.ApplyAndDisposeWritableMeshData(p.ColliderData, colliderMesh, MeshUpdateFlags.DontRecalculateBounds);
                float3 clo = p.ColliderBounds[0], chi = p.ColliderBounds[1];
                colliderMesh.bounds = new Bounds((Vector3)(0.5f * (clo + chi)), (Vector3)(chi - clo));

                // Hidden while it cooks: the pool handed it over active, and the selector, which
                // hides what it is given, will not see it until the bake lands.
                chunk.gameObject.SetActive(false);
                var handle = new ColliderBakeJob { MeshId = colliderMesh.GetEntityId() }.Schedule();
                JobHandle.ScheduleBatchedJobs();
                _baking.Add(p.Node, new Baking { Chunk = chunk, Handle = handle, MinHeight = minH, MaxHeight = maxH });
            }

            // After everything the chunk itself needs, so its content never holds it back. The content's
            // jobs own the samples if it takes them.
            if (Content != null)
            {
                var samples = new ChunkSamples
                {
                    BasePoints = p.BasePoints, BaseNormals = p.BaseNormals, Heights = p.Heights,
                    CoarsePoints = p.CoarsePoints, CoarseNormals = p.CoarseNormals, CoarseHeights = p.CoarseHeights,
                    Climates = p.Climates, Covers = p.Covers,
                };
                if (Content.Take(p.Node, chunk, samples))
                {
                    p.BasePoints  = p.CoarsePoints  = default;
                    p.BaseNormals = p.CoarseNormals = default;
                    p.Heights     = p.CoarseHeights = default;
                    p.Climates    = default;
                    p.Covers      = default;
                }
            }

            p.DisposeBuffers();
            UploadCount++;
            UploadMilliseconds += (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
            if (!p.Collides) ChunkReady?.Invoke(new Result(p.Node, chunk, minH, maxH));
        }

        // Play-mode teardown. Every in-flight job must be completed before its buffers are
        // freed, or the job system logs a leak for each one -- and before the macro maps they
        // read are, which is why TerrainRoot disposes those after this.
        public void Dispose()
        {
            foreach (var kv in _inFlight)
            {
                var p = kv.Value;
                p.Handle.Complete();
                p.DisposeMeshData();
                p.DisposeBuffers();
            }
            _inFlight.Clear();
            // A bake reads its chunk's collider mesh, which the pool destroys after this; the chunks
            // themselves are the pool's.
            foreach (var kv in _baking) kv.Value.Handle.Complete();
            _baking.Clear();
            if (_colliderAttributes.IsCreated) _colliderAttributes.Dispose();
            _heap.Clear();
            _heapAt.Clear();
            _wanted.Clear();

            // After the jobs above, never before: they read them. Without an ocean the doubled
            // buffer is the single one, freed once.
            if (_ownsMacro) _macro.Dispose();
            if (_attributes.IsCreated) _attributes.Dispose();
            if (_ocean.Enabled && _doubledIndices.IsCreated) _doubledIndices.Dispose();
            if (_indices.IsCreated) _indices.Dispose();
        }

        // ── Indexed binary min-heap ──────────────────────────────────────────
        //
        // A List-backed heap rather than SortedSet or a sorted insert: the queue is touched
        // every frame and must not allocate.
        //
        // Indexed because Enqueue re-prices queued nodes. The alternative -- pushing a second
        // entry and discarding stale pops -- grows the heap by the whole wanted set every
        // frame, which is the wrong trade in a class whose per-frame allocation budget is
        // zero. _heapAt is the node's current slot and every swap below maintains it, so it
        // is the one invariant to preserve when touching this code.

        Request HeapPop()
        {
            var top = _heap[0];
            _heapAt.Remove(top.Node);

            int last = _heap.Count - 1;
            if (last == 0)
            {
                _heap.RemoveAt(0);
                return top;
            }

            _heap[0] = _heap[last];
            _heapAt[_heap[0].Node] = 0;
            _heap.RemoveAt(last);
            SiftDown(0);
            return top;
        }

        // Both return the slot the entry came to rest in, so a re-price can chain them.
        int SiftUp(int i)
        {
            while (i > 0)
            {
                int parent = (i - 1) / 2;
                if (_heap[parent].CompareTo(_heap[i]) <= 0) break;
                Swap(parent, i);
                i = parent;
            }
            return i;
        }

        int SiftDown(int i)
        {
            int n = _heap.Count;
            while (true)
            {
                int l = 2 * i + 1, r = l + 1, best = i;
                if (l < n && _heap[l].CompareTo(_heap[best]) < 0) best = l;
                if (r < n && _heap[r].CompareTo(_heap[best]) < 0) best = r;
                if (best == i) return i;
                Swap(best, i);
                i = best;
            }
        }

        void Swap(int a, int b)
        {
            (_heap[a], _heap[b]) = (_heap[b], _heap[a]);
            _heapAt[_heap[a].Node] = a;
            _heapAt[_heap[b].Node] = b;
        }
    }
}
