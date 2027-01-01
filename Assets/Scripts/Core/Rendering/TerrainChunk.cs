using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;
using Sonoma.Core.Generation;

namespace Sonoma.Core.Rendering
{
    // One rendered chunk. Pooled: ChunkPool creates and reuses these, so Awake/OnDestroy are
    // not the lifecycle that matters -- Acquire/Release are.
    [RequireComponent(typeof(MeshFilter), typeof(MeshRenderer))]
    public class TerrainChunk : MonoBehaviour
    {
        // AllActive: only enabled chunks.
        public static readonly HashSet<TerrainChunk> AllActive = new HashSet<TerrainChunk>();
        // AllChunks: every chunk including hidden ones, so a parent held inactive during
        // subdivision is not missed by an origin rebase.
        public static readonly HashSet<TerrainChunk> AllChunks = new HashSet<TerrainChunk>();

        // The chunk's node centre on the base surface, in absolute world space.
        //
        // Mesh vertices are stored relative to this, and the transform is recomputed from it
        // on every rebase rather than shifted by a delta. Repeated `position -= shift` in
        // float accumulates error over a long session; recomputing from a double anchor does
        // not. WorldOriginTests.RebaseIsExactAfterAThousandShifts holds it to the bit.
        public double3 Anchor;

        // Where the chunk's content is kept (TerrainScatter), or -1 for a chunk with none. The
        // content's own; nothing else sets it.
        public int ContentSlot { get; set; } = -1;

        MeshFilter   _mf;
        MeshRenderer _mr;

        public Mesh Mesh => _mf != null ? _mf.sharedMesh : null;

        void Awake()
        {
            _mf = GetComponent<MeshFilter>();
            _mr = GetComponent<MeshRenderer>();
            AllChunks.Add(this);
        }

        void OnDestroy()  { AllChunks.Remove(this); AllActive.Remove(this); }
        void OnEnable()   { AllActive.Add(this);    if (HasCollider) ColliderVersion++; }
        void OnDisable()  { AllActive.Remove(this); if (HasCollider) ColliderVersion++; }

        // -- The collider (M6c) ----------------------------------------------

        // Moves whenever a chunk with a collider is shown or hidden, or a shown one gains or loses
        // its collider, or its trunks and rocks do (TerrainSolids): a NavMesh builder compares it with the value it last collected at
        // (TerrainRoot.CollectNavMeshSources). It counts across every terrain, which costs a
        // builder at most a spare collection.
        public static int ColliderVersion { get; private set; }

        // For colliders on a chunk that are not its ground's.
        public static void CollidersChanged() => ColliderVersion++;

        MeshCollider _collider;
        Mesh         _colliderMesh;

        // Whether the chunk collides: a collider attached, with its baked mesh, and enabled. It
        // collides only while the GameObject is active too, which is the selector's visibility.
        public bool HasCollider => _collider != null && _collider.enabled;

        // The collider's mesh, made on first use and kept for the chunk's life, as its drawn mesh
        // is; null for a chunk that has never been at a collider depth. ChunkPool destroys it.
        public Mesh ColliderMesh => _colliderMesh;

        // Makes the collider mesh and a disabled MeshCollider now, rather than the first time the
        // chunk lands at a collider depth: ChunkPool does it as it creates a chunk for a terrain with
        // colliders, so creating them stays the pool's cost and a warm frame allocates nothing.
        public void PrepareCollider()
        {
            EnsureColliderMesh();
            if (_collider == null)
            {
                _collider = gameObject.AddComponent<MeshCollider>();
                _collider.enabled = false;
            }
        }

        public Mesh EnsureColliderMesh()
        {
            if (_colliderMesh == null)
            {
                _colliderMesh = new Mesh { name = "ChunkCollider" };
                _colliderMesh.MarkDynamic();
            }
            return _colliderMesh;
        }

        // Disables the collider before its mesh is written again, so nothing collides with a mesh
        // half way to another node's, and nothing cooks it on the main thread meanwhile.
        //
        // Disabled, not emptied: in Unity 6000.4 a MeshCollider that has held a mesh, had sharedMesh
        // set to null, and is then given the same mesh back once it has changed, reads null and
        // collides with nothing, baked or not, active or not (amendment 2). Disabled with the mesh
        // kept, the rewrite cooks nothing (measured: the rewrite costs what the vertex copy does)
        // and AttachCollider's reassignment picks up the new bake.
        public void DetachCollider()
        {
            if (_collider == null) return;
            bool had = HasCollider && gameObject.activeInHierarchy;
            _collider.enabled = false;
            if (had) ColliderVersion++;
        }

        // Attaches the baked collider mesh. The bake used ColliderBakeJob.Options, and so must the
        // collider, or it finds no cooked data to reuse and cooks on the spot.
        public void AttachCollider(MeshColliderCookingOptions options)
        {
            PrepareCollider();
            _collider.cookingOptions = options;
            _collider.sharedMesh     = _colliderMesh;
            _collider.enabled        = true;
            if (gameObject.activeInHierarchy) ColliderVersion++;
        }

        // What the chunk draws (ocean-a, A7): terrain, terrain and water, or water. A chunk the
        // pool creates starts as Land with the terrain material.
        public ChunkKind Kind { get; private set; } = ChunkKind.Land;

        public void SetMaterial(Material mat)
        {
            if (_mr == null) _mr = GetComponent<MeshRenderer>();
            _mr.sharedMaterial = mat;
        }

        // Assigns the kind's materials, one per submesh, only when the kind changes: a recycled
        // chunk of the same kind costs nothing, and nothing allocates per upload. materials is
        // the pool's cached array for the kind, ChunkPool.Materials.
        public void SetKind(ChunkKind kind, Material[] materials)
        {
            if (kind == Kind) return;
            if (_mr == null) _mr = GetComponent<MeshRenderer>();
            _mr.sharedMaterials = materials;
            Kind = kind;
        }

        // Where the chunk comes among the things a camera draws, lowest first
        // (LodSelector.DrawOrder). Unity sorts by this before it sorts by distance or render queue.
        // The renderer is told only of a change.
        int _drawOrder;

        public void SetDrawOrder(int order)
        {
            if (order == _drawOrder) return;
            if (_mr == null) _mr = GetComponent<MeshRenderer>();
            _mr.sortingOrder = order;
            _drawOrder = order;
        }

        public void SetMesh(Mesh mesh)
        {
            if (_mf == null) _mf = GetComponent<MeshFilter>();
            _mf.sharedMesh = mesh;
        }

        public void Rebase(double3 origin)
        {
            double3 local = Anchor - origin;
            transform.position = new Vector3((float)local.x, (float)local.y, (float)local.z);
        }
    }
}
