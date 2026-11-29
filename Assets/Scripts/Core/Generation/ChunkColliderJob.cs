using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace Sonoma.Core.Generation
{
    // A chunk's collider mesh (M6c, step 2): positions only, the R x R grid and nothing else, written
    // straight into a MeshData from the fine samples, beside ChunkMeshJob.
    //
    // No skirts, which hang a wall under every edge, and no water, which would make the sea a floor.
    // The indices are the grid's, the prefix of the shared index buffer, so the collider winds as the
    // drawn terrain does and a raycast, which ignores back faces, hits it from the side it is seen
    // from, on every topology. Each position is ChunkMeshJob's expression for the same sample, so the
    // collider's vertices are the drawn grid's to the bit (ColliderTests.ColliderIsTheDrawnGrid).
    //
    // Every kind gets one, Ocean included: an Ocean chunk draws no terrain, but the sea floor under it
    // is still a heightfield, and something that sinks has to land on it.
    [BurstCompile(CompileSynchronously = true)]
    public struct ChunkColliderJob : IJob
    {
        public int     Resolution;
        public double3 Anchor;

        [ReadOnly] public NativeArray<double3> BasePoints;
        [ReadOnly] public NativeArray<float3>  BaseNormals;
        [ReadOnly] public NativeArray<float>   Heights;

        // ColliderAttributes, one float3 position, and the scheduler's single index buffer, whose
        // first GridIndexCount indices are the grid.
        [ReadOnly] public NativeArray<VertexAttributeDescriptor> VertexAttributes;
        [ReadOnly] public NativeArray<ushort> Indices;

        public Mesh.MeshData Mesh;

        // The box round every vertex, chunk-local: [0] = min, [1] = max. The collider mesh's bounds,
        // which the NavMesh hook culls its sources by.
        [WriteOnly] public NativeArray<float3> Bounds;

        public void Execute()
        {
            int R = Resolution;
            int g = ChunkMeshLayout.SampleGridSize(R);
            int indexCount = ChunkMeshLayout.GridIndexCount(R);

            Mesh.SetVertexBufferParams(R * R, VertexAttributes);
            Mesh.SetIndexBufferParams(indexCount, IndexFormat.UInt16);
            Mesh.GetIndexData<ushort>().CopyFrom(Indices.GetSubArray(0, indexCount));
            Mesh.subMeshCount = 1;
            Mesh.SetSubMesh(0, new SubMeshDescriptor(0, indexCount), MeshUpdateFlags.DontRecalculateBounds);

            var verts = Mesh.GetVertexData<float3>();
            float3 lo = float.MaxValue, hi = float.MinValue;
            for (int j = 0; j < R; j++)
            for (int i = 0; i < R; i++)
            {
                int s = (j + 1) * g + (i + 1);
                // ChunkMeshJob.Local, the same expression in the same order, so the same bits.
                float3 p = (float3)(BasePoints[s] + (double3)(BaseNormals[s] * Heights[s]) - Anchor);
                verts[j * R + i] = p;
                lo = math.min(lo, p);
                hi = math.max(hi, p);
            }

            Bounds[0] = lo;
            Bounds[1] = hi;
        }

        public static VertexAttributeDescriptor[] ColliderAttributes() => new[]
        {
            new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 3),
        };
    }

    // Cooks a collider mesh on a worker (M6c, step 3), so that attaching it to a MeshCollider on the
    // main thread finds the cooked data and only creates the shape: 0.016 ms against 0.57 ms for a
    // mesh nobody baked, measured on a 33 x 33 grid. The options must be the collider's, or the
    // collider cooks again. Not Burst: BakeMesh is a call into the engine.
    public struct ColliderBakeJob : IJob
    {
        public EntityId MeshId;

        // One sample per bake, on the worker that ran it, for a capture or a ProfilerRecorder.
        static readonly Unity.Profiling.ProfilerMarker s_Bake = new Unity.Profiling.ProfilerMarker("ColliderBakeJob.Bake");

        public void Execute()
        {
            using (s_Bake.Auto()) Physics.BakeMesh(MeshId, false, Options);
        }

        // MeshCollider's own default, spelled out so the bake and the collider cannot drift apart.
        // The spike measured CookForFasterSimulation at no cost to the bake.
        public const MeshColliderCookingOptions Options =
            MeshColliderCookingOptions.CookForFasterSimulation | MeshColliderCookingOptions.EnableMeshCleaning |
            MeshColliderCookingOptions.WeldColocatedVertices   | MeshColliderCookingOptions.UseFastMidphase;
    }
}
