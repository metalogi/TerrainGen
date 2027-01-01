using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.Rendering;
using Sonoma.Core.Generation;
using Sonoma.Core.Rendering;
using Sonoma.Systems.Configuration;
using Debug = UnityEngine.Debug;

namespace Sonoma.Core.Content
{
    // What can be walked into near the camera: trunks, rocks and boulders (Docs/M7_Content_Plan.md, M7g, H6). It is
    // TerrainScatter's, which owns the chunks' slots and tells this of them.
    //
    // A chunk at a collider depth keeps the list its placement job made of what is solid on it. When it is shown and
    // within SolidRange of the camera, the nearest first, a job makes one mesh of the list, another cooks it, and it is
    // attached to one of a pool of colliders, a child of the chunk: it is placed, moved by a rebase and hidden with it.
    // At most one is begun and one attached a frame, and the chunk never waits, so in fast flight some things near the
    // camera are not yet solid.
    public sealed class TerrainSolids : IDisposable
    {
        public const int   Bodies = 320;           // colliders in all: dense forest wants about 200 standing still, more on the move
        public const float Leave = 1.15f;          // times the range: where one is given up again
        const float        Roomy = 2.5f;           // metres across: a boulder an agent could stand in
        const float        Inside = 0.8f;          // of its size, the box inside it where none may
        const int          Busy = 4;               // in the making at once
        const int          Room = 1 << 16;         // things on resident chunks

        static readonly ProfilerMarker s_Frame  = new ProfilerMarker("TerrainSolids.Frame");
        static readonly ProfilerMarker s_Attach = new ProfilerMarker("TerrainSolids.Attach");

        struct Slot
        {
            public TerrainChunk Chunk;
            public int          First, Count;
            public int          At;                // its place in _chunks, or -1
            public float3       Centre;
            public float        Radius;
            public bool         Shown;
        }

        sealed class Body
        {
            public GameObject   Object;
            public Transform    At;                // Unity makes it when it is first asked for, which allocates
            public MeshCollider Collider;
            public Mesh         Mesh;
            public int          Slot = -1;         // whose, while it is made and while it collides
        }

        // One being made. Its things are its own copy, since the chunk may go and its room be given to another.
        sealed class Work
        {
            public NativeArray<SolidThing> Things;
            public NativeArray<float3>     Bounds;
            public Mesh.MeshDataArray      Data;
            public JobHandle               Handle;
            public int                     Body = -1;     // -1 while idle
            public bool                    Cooking, Dropped;
        }

        readonly ScatterSettings _settings;
        readonly SolidParams     _params;
        readonly RangeAllocator  _room;
        readonly Slot[]          _slots;
        readonly Body[]          _bodies = new Body[Bodies];
        readonly Stack<int>      _free   = new Stack<int>(Bodies);
        readonly Work[]          _work   = new Work[Busy];
        int  _chunkCount;
        bool _fullWarned;

        // Not readonly: Dispose on a readonly struct field frees a copy (GenerationScheduler).
        NativeArray<SolidThing> _things;
        NativeArray<SolidShape> _shapes;
        NativeArray<float3>     _shapeVertices;
        NativeArray<ushort>     _shapeIndices;
        NativeArray<SolidChunk> _chunks;           // those shown with something solid on them
        NativeArray<int>        _left;
        NativeArray<int3>       _picked;
        NativeArray<VertexAttributeDescriptor> _attributes;

        public SolidParams Params => _params;
        public NativeArray<SolidShape> Shapes => _shapes;
        public int  Things   { get; private set; }         // on resident chunks
        public int  Solid    { get; private set; }         // chunks whose things collide
        public int  Making   { get; private set; }
        public int  Waiting  { get; private set; }         // 1 while a chunk in range is not yet solid
        public long Attached { get; private set; }
        public float LastFrameMs { get; private set; }     // the main thread's, part of the scatter's

        // trunks is null for a forest that is not solid, or for none. minDepth is the terrain's shallowest with colliders.
        public static TerrainSolids Create(ScatterSettings settings, ForestTrunk[] trunks, int minDepth, int slots, int most)
        {
            if (!(settings.SolidRange > 0f) || minDepth == int.MaxValue) return null;
            var vertices = new List<float3>(); var indices = new List<ushort>(); var shapes = new List<SolidShape>();
            var p = SolidShapes.Build(settings, trunks, minDepth, vertices, indices, shapes);
            return p.Enabled ? new TerrainSolids(settings, p, vertices, indices, shapes, slots, most) : null;
        }

        TerrainSolids(ScatterSettings settings, in SolidParams p, List<float3> vertices, List<ushort> indices, List<SolidShape> shapes, int slots, int most)
        {
            _settings = settings;
            _params   = p;
            _room     = new RangeAllocator(Room, 4);
            _slots    = new Slot[slots];
            for (int i = 0; i < slots; i++) _slots[i].At = -1;
            _things        = new NativeArray<SolidThing>(Room, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _shapes        = new NativeArray<SolidShape>(shapes.ToArray(), Allocator.Persistent);
            _shapeVertices = new NativeArray<float3>(vertices.ToArray(), Allocator.Persistent);
            _shapeIndices  = new NativeArray<ushort>(indices.ToArray(), Allocator.Persistent);
            _chunks        = new NativeArray<SolidChunk>(slots, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _left          = new NativeArray<int>(slots, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _picked        = new NativeArray<int3>(1, Allocator.Persistent);
            _attributes    = new NativeArray<VertexAttributeDescriptor>(ChunkColliderJob.ColliderAttributes(), Allocator.Persistent);
            for (int i = 0; i < Busy; i++)
                _work[i] = new Work { Things = new NativeArray<SolidThing>(most, Allocator.Persistent, NativeArrayOptions.UninitializedMemory),
                                      Bounds = new NativeArray<float3>(2, Allocator.Persistent) };
            // All now, so that a warm frame makes none.
            for (int i = Bodies - 1; i >= 0; i--)
            {
                var go   = new GameObject("Solid") { hideFlags = HideFlags.HideAndDontSave };
                var body = new Body { Object = go, At = go.transform, Collider = go.AddComponent<MeshCollider>(), Mesh = new Mesh { name = "Solid", hideFlags = HideFlags.HideAndDontSave } };
                body.Collider.enabled = false;
                body.Collider.cookingOptions = ColliderBakeJob.Options;
                body.Mesh.MarkDynamic();
                var tag = go.AddComponent<TerrainSolid>();
                tag.Owner = this; tag.Body = i;
                _bodies[i] = body;
                _free.Push(i);
            }
        }

        // -- The chunk's life, from TerrainScatter -----------------------------

        public void Take(int slot, TerrainChunk chunk) => _slots[slot].Chunk = chunk;

        public void Land(int slot, NativeArray<SolidThing> things, in SolidPlaced placed)
        {
            if (placed.Count == 0) return;
            int first = _room.Allocate(placed.Count);
            if (first < 0)
            {
                if (!_fullWarned) Debug.LogWarning($"[TerrainSolids] No room for more than {Room:N0} trunks and rocks that can be walked into: a chunk's are not solid.");
                _fullWarned = true;
                return;
            }
            NativeArray<SolidThing>.Copy(things, 0, _things, first, placed.Count);
            ref var s = ref _slots[slot];
            s.First = first; s.Count = placed.Count; s.Centre = placed.Centre; s.Radius = placed.Radius;
            Things += placed.Count;
            List(slot);
        }

        public void Show(int slot, bool on)
        {
            _slots[slot].Shown = on;
            if (on) List(slot); else Unlist(slot);
        }

        public void Release(int slot)
        {
            Unlist(slot);
            ref var s = ref _slots[slot];
            if (s.Count > 0)
            {
                _room.Free(s.First, s.Count);
                Things -= s.Count;
            }
            s = new Slot { At = -1 };
        }

        void List(int slot)
        {
            ref var s = ref _slots[slot];
            if (!s.Shown || s.Count == 0 || s.At >= 0) return;
            s.At = _chunkCount;
            _chunks[_chunkCount++] = new SolidChunk { Slot = slot, Centre = s.Centre, Radius = s.Radius, Body = -1 };
        }

        void Unlist(int slot)
        {
            int at = _slots[slot].At;
            if (at < 0) return;
            Drop(at);
            var last = _chunks[--_chunkCount];
            _chunks[at] = last;
            _slots[last.Slot].At = at;
            _slots[slot].At = -1;
        }

        // Takes a listed chunk's collider from it, or stops the one being made for it.
        void Drop(int at)
        {
            var c = _chunks[at];
            if (c.Body < 0) return;
            var body = _bodies[c.Body];
            bool made = true;
            foreach (var w in _work)
                if (w.Body == c.Body) { w.Dropped = true; made = false; }
            if (made)
            {
                // Disabled and never emptied, as a chunk's own (TerrainChunk.DetachCollider).
                body.Collider.enabled = false;
                _free.Push(c.Body);
                Solid--;
                TerrainChunk.CollidersChanged();
            }
            body.Slot = -1;
            c.Body = -1;
            _chunks[at] = c;
        }

        // -- The frame ---------------------------------------------------------

        // After any rebase of the frame. positions are the chunks' in render space, by slot.
        public void Frame(float3 camera, NativeArray<float4> positions)
        {
            using var marker = s_Frame.Auto();
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            Step(camera, positions);
            LastFrameMs = (float)((System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
        }

        void Step(float3 camera, NativeArray<float4> positions)
        {
            Advance(false);
            Waiting = 0;
            if (_chunkCount == 0) return;
            float range = _settings.SolidRange;
            new SolidPickJob { Camera = camera, Range = range, Leave = range * Leave, Count = _chunkCount, Chunks = _chunks, Positions = positions,
                               Left = _left, Result = _picked }.Run();
            int3 picked = _picked[0];
            for (int i = 0; i < picked.y; i++) Drop(_left[i]);
            if (picked.x < 0) return;
            Waiting = 1;
            // With none to spare the farthest gives its own up to the nearest, which is what may be walked into.
            if (_free.Count == 0 && picked.z >= 0) Drop(picked.z);
            if (_free.Count == 0) return;
            foreach (var w in _work)
                if (w.Body < 0) { Begin(w, picked.x); break; }
        }

        void Begin(Work w, int at)
        {
            var c = _chunks[at];
            ref var s = ref _slots[c.Slot];
            w.Body = c.Body = _free.Pop();
            _chunks[at] = c;
            _bodies[w.Body].Slot = c.Slot;
            w.Cooking = w.Dropped = false;
            NativeArray<SolidThing>.Copy(_things, s.First, w.Things, 0, s.Count);
            w.Data   = Mesh.AllocateWritableMeshData(1);
            w.Handle = new SolidMeshJob { Count = s.Count, Things = w.Things, Shapes = _shapes, ShapeVertices = _shapeVertices, ShapeIndices = _shapeIndices,
                                          VertexAttributes = _attributes, Mesh = w.Data[0], Bounds = w.Bounds }.Schedule();
            JobHandle.ScheduleBatchedJobs();
            Making++;
        }

        // Each that is being made, a step on if its job is done. One is attached at the most.
        void Advance(bool wait)
        {
            bool attached = false;
            foreach (var w in _work)
            {
                if (w.Body < 0 || !wait && !w.Handle.IsCompleted) continue;
                var body = _bodies[w.Body];
                if (!w.Cooking)
                {
                    w.Handle.Complete();
                    if (w.Dropped) { w.Data.Dispose(); End(w, true); continue; }
                    Mesh.ApplyAndDisposeWritableMeshData(w.Data, body.Mesh, MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices);
                    body.Mesh.bounds = new Bounds(0.5f * (w.Bounds[0] + w.Bounds[1]), w.Bounds[1] - w.Bounds[0]);
                    w.Cooking = true;
                    w.Handle  = new ColliderBakeJob { MeshId = body.Mesh.GetEntityId() }.Schedule();
                    JobHandle.ScheduleBatchedJobs();
                    if (!wait) continue;
                }
                if (w.Dropped) { w.Handle.Complete(); End(w, true); continue; }
                if (attached && !wait) continue;
                w.Handle.Complete();
                using (s_Attach.Auto())
                {
                    body.At.SetParent(_slots[body.Slot].Chunk.transform, false);
                    body.Collider.sharedMesh = body.Mesh;
                    body.Collider.enabled    = true;
                }
                TerrainChunk.CollidersChanged();
                Solid++;
                Attached++;
                attached = true;
                End(w, false);
            }
        }

        void End(Work w, bool free)
        {
            if (free) _free.Push(w.Body);
            w.Body = -1;
            Making--;
        }

        // -- What asks ---------------------------------------------------------

        // Whose a triangle of a collider is.
        internal bool TryGet(int body, int triangle, out SolidHit hit)
        {
            hit = default;
            int slot = _bodies[body].Slot;
            if (slot < 0) return false;
            var s = _slots[slot];
            for (int i = s.First; i < s.First + s.Count; i++)
            {
                var t = _things[i];
                triangle -= _shapes[t.Shape].Indices / 3;
                if (triangle >= 0) continue;
                hit = new SolidHit { Layer = -1, Position = s.Chunk.Anchor + (double3)t.At, Up = t.Up, Size = t.Size };
                hit.IsTree = _params.FirstTrunk >= 0 && t.Shape >= _params.FirstTrunk;
                if (hit.IsTree) { hit.Variant = t.Shape - _params.FirstTrunk; return true; }
                for (int l = 0; l < _settings.Layers.Length; l++)
                {
                    int first = _params.RocksOf(l);
                    if (first >= 0 && t.Shape >= first && t.Shape < first + _settings.Layers[l].Variants.Length) { hit.Layer = l; hit.Variant = t.Shape - first; }
                }
                return true;
            }
            return false;
        }

        // What collides near a point, both in render space, for a NavMesh to go round. Returns how many it added.
        public int CollectNavMeshSources(Vector3 centre, float radius, List<NavMeshBuildSource> sources, int area)
        {
            int added = 0;
            for (int i = 0; i < _chunkCount; i++)
            {
                int at = _chunks[i].Body;
                if (at < 0 || !_bodies[at].Collider.enabled) continue;
                var    body = _bodies[at];
                var    to   = body.At.localToWorldMatrix;
                Bounds b    = body.Mesh.bounds;
                b.center = to.MultiplyPoint3x4(b.center);
                if (b.SqrDistance(centre) > radius * radius) continue;
                sources.Add(new NavMeshBuildSource { shape = NavMeshBuildSourceShape.Mesh, sourceObject = body.Mesh, transform = to, area = area });
                added++;
                // A boulder is hollow, and the ground inside a large one has room to stand on.
                ref var s = ref _slots[body.Slot];
                for (int k = s.First; k < s.First + s.Count; k++)
                {
                    var t = _things[k];
                    if (_params.FirstTrunk >= 0 && t.Shape >= _params.FirstTrunk || t.Size < Roomy) continue;
                    var stands = Matrix4x4.TRS(t.At, Quaternion.LookRotation(math.cross(t.X, t.Up), t.Up), Vector3.one);
                    sources.Add(new NavMeshBuildSource { shape = NavMeshBuildSourceShape.ModifierBox, size = Vector3.one * (Inside * t.Size), transform = to * stands, area = area });
                    added++;
                }
            }
            return added;
        }

        // The list a chunk's collider is made from: for tests. Allocates.
        public SolidThing[] ThingsOf(int slot) => _things.GetSubArray(_slots[slot].First, _slots[slot].Count).ToArray();

        // Makes everything in range solid at once: for tests, and for standing somewhere new.
        public void Settle(float3 camera, NativeArray<float4> positions)
        {
            for (int i = 0; i < 2 * Bodies; i++)
            {
                Frame(camera, positions);
                Advance(true);
                if (Waiting == 0 || _free.Count == 0) break;
            }
        }

        // Before the chunks' pool, which would take the colliders under its chunks with it.
        public void Dispose()
        {
            foreach (var w in _work)
            {
                if (w.Body >= 0)
                {
                    w.Handle.Complete();
                    if (!w.Cooking) w.Data.Dispose();
                }
                w.Things.Dispose();
                w.Bounds.Dispose();
            }
            foreach (var b in _bodies) { Destroy(b.Object); Destroy(b.Mesh); }
            if (Solid > 0) TerrainChunk.CollidersChanged();
            _things.Dispose(); _shapes.Dispose(); _shapeVertices.Dispose(); _shapeIndices.Dispose();
            _chunks.Dispose(); _left.Dispose(); _picked.Dispose(); _attributes.Dispose();
        }

        static void Destroy(UnityEngine.Object o)
        {
            if (o == null) return;
            if (Application.isPlaying) UnityEngine.Object.Destroy(o); else UnityEngine.Object.DestroyImmediate(o);
        }
    }
}
