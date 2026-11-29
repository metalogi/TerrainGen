using NUnit.Framework;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using Sonoma.Core.Generation;
using Sonoma.Core.Surface;

namespace Sonoma.Tests
{
    // The collider mesh (M6c, step 2) against the drawn one, and its winding against a ray, on every
    // topology.
    //
    // Editor-only: it runs the real jobs into a real Mesh.MeshData, bakes with PhysX and casts rays.
    public class ColliderTests
    {
        [TearDown]
        public void TearDown() => ChunkJobRunner.DisposeIndices();

        static readonly (string name, SurfaceDef s, NodeId node)[] Surfaces =
        {
            ("CubeSphere", SurfaceDef.CubeSphere(1000.0),        new NodeId(1, 3, 2, 5)),
            ("PlaneGrid",  SurfaceDef.PlaneGrid(4096.0, 1, 1),   new NodeId(0, 3, 6, 1)),
            ("Cylinder",   SurfaceDef.Cylinder(1000.0, 4000.0, 8), new NodeId(3, 3, 4, 4)),
        };

        struct Collider
        {
            public float3[] Verts;
            public ushort[] Indices;
            public float3[] Bounds;
            public SubMeshDescriptor SubMesh;
        }

        // Runs ChunkColliderJob over the samples the mesh job read, into a MeshData; with mesh set,
        // applies it there too.
        static Collider RunCollider(in ChunkJobRunner.Built b, int R, bool flip, Mesh mesh = null)
        {
            var points  = new NativeArray<double3>(b.BasePoints,  Allocator.TempJob);
            var normals = new NativeArray<float3>(b.BaseNormals,  Allocator.TempJob);
            var heights = new NativeArray<float>(b.Heights,       Allocator.TempJob);
            var attrs   = new NativeArray<VertexAttributeDescriptor>(ChunkColliderJob.ColliderAttributes(), Allocator.TempJob);
            var bounds  = new NativeArray<float3>(2, Allocator.TempJob);
            var data    = Mesh.AllocateWritableMeshData(1);
            try
            {
                new ChunkColliderJob
                {
                    Resolution = R, Anchor = b.Anchor,
                    BasePoints = points, BaseNormals = normals, Heights = heights,
                    VertexAttributes = attrs, Indices = ChunkJobRunner.Indices(R, flip),
                    Mesh = data[0], Bounds = bounds,
                }.Schedule().Complete();

                var c = new Collider
                {
                    Verts   = data[0].GetVertexData<float3>().ToArray(),
                    Indices = data[0].GetIndexData<ushort>().ToArray(),
                    Bounds  = bounds.ToArray(),
                    SubMesh = data[0].GetSubMesh(0),
                };
                if (mesh != null) Mesh.ApplyAndDisposeWritableMeshData(data, mesh);
                else              data.Dispose();
                return c;
            }
            finally
            {
                points.Dispose(); normals.Dispose(); heights.Dispose(); attrs.Dispose(); bounds.Dispose();
            }
        }

        // The collider's vertices are the drawn grid's to the bit, and its triangles are the drawn
        // grid's, index for index, and nothing else: no skirt, no water. Over a Coast chunk too, whose
        // drawn mesh has both, and an Ocean chunk, which draws no terrain and still collides.
        [Test]
        public void ColliderIsTheDrawnGrid()
        {
            using var none = MacroMaps.Disabled();
            foreach (var (name, s, node) in Surfaces)
            {
                var roots = SurfaceMath.BuildRoots(s);
                var hp    = HeightParams.Create(s, 9, 0.0, 12, 20f, 0.5f, 2f, 42u);
                int R     = hp.Resolution;
                bool flip = SurfaceMath.UvFrameIsRightHanded(s);

                var b = ChunkJobRunner.Build(s, roots, hp, node, none, 1f);
                var c = RunCollider(b, R, flip);

                Assert.AreEqual(R * R, c.Verts.Length, name);
                Assert.AreEqual(ChunkMeshLayout.GridIndexCount(R), c.Indices.Length, name);
                Assert.AreEqual(c.Indices.Length, c.SubMesh.indexCount, name);
                float3 lo = float.MaxValue, hi = float.MinValue;
                for (int n = 0; n < R * R; n++)
                {
                    Assert.IsTrue(math.all(c.Verts[n] == b.Verts[n].Position),
                                  $"{name}: collider vertex {n} is {c.Verts[n]}, the drawn one {b.Verts[n].Position}");
                    lo = math.min(lo, c.Verts[n]);
                    hi = math.max(hi, c.Verts[n]);
                }
                for (int k = 0; k < c.Indices.Length; k++)
                    Assert.AreEqual(b.Indices[k], c.Indices[k], $"{name}: index {k}");
                Assert.Less(c.Indices.Length, b.Indices.Length, $"{name}: the drawn mesh has skirts the collider lacks");
                Assert.IsTrue(math.all(c.Bounds[0] == lo) && math.all(c.Bounds[1] == hi), $"{name}: the bounds are not the vertices' box");

                // The sea between the drawn heights makes the chunk Coast, with water the collider
                // must not have; one above them all makes it Ocean, with no terrain drawn.
                float mid = 0.5f * (b.HeightBounds[0] + b.HeightBounds[1]);
                foreach (float sea in new[] { mid, b.HeightBounds[1] + 50f })
                {
                    var ocean = OceanParams.Create(true, sea, 1f, R, 1e4, false, 0.0, 0f, 0f);
                    var bo = ChunkJobRunner.Build(s, roots, hp, node, none, 1f, ocean: ocean);
                    var co = RunCollider(bo, R, flip);
                    Assert.AreNotEqual(ChunkKind.Land, bo.Kind, $"{name}: the sea at {sea} left the chunk Land");
                    Assert.AreEqual(R * R, co.Verts.Length, $"{name}, {bo.Kind}");
                    for (int n = 0; n < R * R; n++)
                        Assert.IsTrue(math.all(co.Verts[n] == c.Verts[n]), $"{name}, {bo.Kind}: the sea moved collider vertex {n}");
                }
            }
        }

        // Baked by the job as the scheduler bakes it, the collider is hit by a ray coming down the
        // surface's up and missed by one going up through it, on every topology: the winding is the
        // drawn one, which faces outward on a sphere and inward inside a cylinder (Physics queries
        // ignore back faces).
        [Test]
        public void ColliderFacesTheSideItIsSeenFrom()
        {
            using var none = MacroMaps.Disabled();
            foreach (var (name, s, node) in Surfaces)
            {
                var roots = SurfaceMath.BuildRoots(s);
                var hp    = HeightParams.Create(s, 9, 0.0, 12, 20f, 0.5f, 2f, 42u);
                var b     = ChunkJobRunner.Build(s, roots, hp, node, none);
                var mesh  = new Mesh();
                var go    = new GameObject("ColliderTestChunk");
                go.SetActive(false);
                try
                {
                    RunCollider(b, hp.Resolution, SurfaceMath.UvFrameIsRightHanded(s), mesh);
                    new ColliderBakeJob { MeshId = mesh.GetEntityId() }.Schedule().Complete();

                    // The chunk placed as the scheduler places it, against a zero origin.
                    go.transform.position = (Vector3)(float3)b.Anchor;
                    var mc = go.AddComponent<MeshCollider>();
                    mc.cookingOptions = ColliderBakeJob.Options;
                    mc.sharedMesh = mesh;
                    go.SetActive(true);
                    Physics.SyncTransforms();

                    int centre = (hp.Resolution / 2) * hp.Resolution + hp.Resolution / 2;
                    int s0     = ChunkJobRunner.Sample(hp.Resolution / 2, hp.Resolution / 2, hp.Resolution);
                    // A little off the vertex, so the ray meets a triangle's interior.
                    Vector3 ground = (Vector3)(float3)b.Anchor + (Vector3)b.Verts[centre].Position + new Vector3(0.37f, 0f, 0.21f);
                    Vector3 up     = (Vector3)b.BaseNormals[s0];

                    Assert.IsTrue(Physics.Raycast(ground + 30f * up, -up, out var hit, 60f), $"{name}: a ray down missed the collider");
                    Assert.AreSame(mc, hit.collider, name);
                    Assert.Greater(Vector3.Dot(hit.normal, up), 0.5f, $"{name}: the hit faces away from the surface's up");
                    Assert.IsFalse(Physics.Raycast(ground - 30f * up, up, 60f), $"{name}: a ray up hit the collider's back");
                }
                finally
                {
                    Object.DestroyImmediate(go);
                    Object.DestroyImmediate(mesh);
                }
            }
        }
    }
}
