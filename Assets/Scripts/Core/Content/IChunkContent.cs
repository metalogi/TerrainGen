using Unity.Collections;
using Unity.Mathematics;
using Sonoma.Core.Rendering;
using Sonoma.Core.Surface;

namespace Sonoma.Core.Content
{
    // The samples a chunk was built from (HeightSampleJob, CoarseHeightSampleJob), handed on once its
    // mesh is applied.
    public struct ChunkSamples
    {
        public NativeArray<double3> BasePoints,  CoarsePoints;
        public NativeArray<float3>  BaseNormals, CoarseNormals;
        public NativeArray<float>   Heights,     CoarseHeights;
        public NativeArray<uint>    Climates;       // Biomes.PackClimate
        public NativeArray<ushort>  Covers;         // CoverFields.Pack

        public void Dispose()
        {
            BasePoints.Dispose();  BaseNormals.Dispose();   Heights.Dispose();
            CoarsePoints.Dispose(); CoarseNormals.Dispose(); CoarseHeights.Dispose();
            Climates.Dispose(); Covers.Dispose();
        }
    }

    // What travels with the terrain's chunks (M7d). A chunk's content comes and goes with it, and is
    // told of it rather than asked every frame: a walk over the visible chunks was half a millisecond in
    // M7a's spike, for the few that had changed.
    public interface IChunkContent
    {
        // A chunk is built, still hidden. True takes the samples, which are then the content's to
        // dispose. The chunk does not wait for whatever is made of them.
        bool Take(NodeId node, TerrainChunk chunk, in ChunkSamples samples);

        // The selector drew the chunk, or stopped drawing it.
        void Show(TerrainChunk chunk);
        void Hide(TerrainChunk chunk);

        // The chunk went back to the pool, drawn or not, and is no node's any more.
        void Release(TerrainChunk chunk);
    }
}
