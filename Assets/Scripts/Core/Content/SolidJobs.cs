using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace Sonoma.Core.Content
{
    // One mesh of everything solid on a chunk, to be cooked as a collider (Docs/M7_Content_Plan.md, M7g, H6). The
    // things' triangles follow each other in the order of the list, so a triangle's number says whose it is.
    [BurstCompile(CompileSynchronously = true)]
    public struct SolidMeshJob : IJob
    {
        public int Count;
        [ReadOnly] public NativeArray<SolidThing> Things;
        [ReadOnly] public NativeArray<SolidShape> Shapes;
        [ReadOnly] public NativeArray<float3>     ShapeVertices;
        [ReadOnly] public NativeArray<ushort>     ShapeIndices;
        [ReadOnly] public NativeArray<VertexAttributeDescriptor> VertexAttributes;   // ChunkColliderJob.ColliderAttributes

        public Mesh.MeshData Mesh;
        [WriteOnly] public NativeArray<float3> Bounds;     // chunk-local: least, then greatest

        public void Execute()
        {
            int vertices = 0, indices = 0;
            for (int i = 0; i < Count; i++) { var s = Shapes[Things[i].Shape]; vertices += s.Vertices; indices += s.Indices; }
            Mesh.SetVertexBufferParams(vertices, VertexAttributes);
            Mesh.SetIndexBufferParams(indices, IndexFormat.UInt32);
            Mesh.subMeshCount = 1;
            Mesh.SetSubMesh(0, new SubMeshDescriptor(0, indices), MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices);

            var v = Mesh.GetVertexData<float3>();
            var t = Mesh.GetIndexData<uint>();
            float3 lo = float.MaxValue, hi = float.MinValue;
            int atV = 0, atI = 0;
            for (int i = 0; i < Count; i++)
            {
                var thing = Things[i];
                var s     = Shapes[thing.Shape];
                for (int k = 0; k < s.Indices; k++) t[atI++] = (uint)(atV + ShapeIndices[s.FirstIndex + k]);
                for (int k = 0; k < s.Vertices; k++)
                {
                    float3 p = thing.Place(ShapeVertices[s.FirstVertex + k]);
                    v[atV++] = p;
                    lo = math.min(lo, p);
                    hi = math.max(hi, p);
                }
            }
            Bounds[0] = lo;
            Bounds[1] = hi;
        }
    }

    // A shown chunk with something solid on it, as the picking sees it.
    public struct SolidChunk
    {
        public int    Slot;
        public float3 Centre;        // chunk-local
        public float  Radius;
        public int    Body;          // what it collides with or is about to, or -1
    }

    // Which chunk is the next to become solid: the nearest within Range that is not yet. And which are so and have
    // passed Leave.
    [BurstCompile(CompileSynchronously = true)]
    public struct SolidPickJob : IJob
    {
        public float3 Camera;
        public float  Range, Leave;
        public int    Count;
        [ReadOnly]  public NativeArray<SolidChunk> Chunks;
        [ReadOnly]  public NativeArray<float4>     Positions;   // each slot's chunk in render space
        [WriteOnly] public NativeArray<int>        Left;        // places in Chunks, LeftCount of them, the last first
        [WriteOnly] public NativeArray<int3>       Result;      // (the nearest's place or -1, LeftCount, the farthest solid one's or -1)

        public void Execute()
        {
            int nearest = -1, farthest = -1, left = 0;
            float least = Range, most = 0f;
            for (int i = Count - 1; i >= 0; i--)
            {
                var   c = Chunks[i];
                float d = math.max(math.distance(Positions[c.Slot].xyz + c.Centre, Camera) - c.Radius, 0f);
                if (c.Body >= 0)
                {
                    if (d > Leave) Left[left++] = i;
                    else if (d > most) { most = d; farthest = i; }
                }
                else if (d < least) { least = d; nearest = i; }
            }
            // Worth giving up for the nearest only if it is well further off, or the two would change places for ever.
            Result[0] = new int3(nearest, left, most > least + 4f ? farthest : -1);
        }
    }
}
