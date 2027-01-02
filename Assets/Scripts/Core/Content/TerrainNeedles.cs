using System;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Rendering;
using Sonoma.Systems.Configuration;

namespace Sonoma.Core.Content
{
    // The near trees' needles (Docs/M7_Content_Plan.md, M7g): TerrainForest's, which owns the trees and tells this which
    // are drawn. It picks the cushions near the camera and draws a bunch of sprays on each with one indirect call.
    public sealed class TerrainNeedles : IDisposable
    {
        public const int Most = 32768, MostTrees = 2048;      // cushions drawn, and trees they are on

        static readonly int TuftsId  = Shader.PropertyToID("_ForestTufts");
        static readonly int PickedId = Shader.PropertyToID("_ForestNeedles");
        static readonly int FadeId   = Shader.PropertyToID("_ForestNeedleFade");
        static readonly int WideId   = Shader.PropertyToID("_ForestNeedleWide");

        static readonly ProfilerMarker s_Cull = new ProfilerMarker("TerrainNeedles.Cull");

        readonly ForestSettings _settings;
        readonly Mesh           _mesh;
        readonly GraphicsBuffer _tuftBuffer, _visibleBuffer, _argsBuffer;

        // Not readonly: Dispose on a readonly struct field frees a copy (GenerationScheduler).
        NativeArray<ForestTree> _trees;           // the GPU's own, for the job
        NativeArray<ForestTile> _tiles;
        NativeArray<ForestTuft> _tufts;
        NativeArray<int>        _first, _total;
        NativeArray<float4>     _balls;
        NativeArray<uint>       _picked, _visible;
        NativeArray<byte>       _pickedGroup;
        NativeArray<ForestNeedleJob.Near> _nearest;
        NativeArray<GraphicsBuffer.IndirectDrawIndexedArgs> _args;

        public int Drawn => _total[0];            // cushions

        // In the forest's own properties, which the cushions' shader reads the fade from.
        public TerrainNeedles(ForestSettings settings, ForestTuft[] tufts, int[] first, int capacity, MaterialPropertyBlock properties)
        {
            _settings = settings;
            _mesh     = ForestNeedles.Bunch(out var args);
            _trees    = new NativeArray<ForestTree>(capacity * ForestTile.Trees, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _tiles    = new NativeArray<ForestTile>(capacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _tufts    = new NativeArray<ForestTuft>(tufts, Allocator.Persistent);
            _first    = new NativeArray<int>(first, Allocator.Persistent);
            _balls    = new NativeArray<float4>(ForestNeedles.Balls(tufts, first), Allocator.Persistent);
            _total    = new NativeArray<int>(1, Allocator.Persistent);
            _picked   = new NativeArray<uint>(Most, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _visible  = new NativeArray<uint>(Most, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _pickedGroup = new NativeArray<byte>(Most, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _nearest  = new NativeArray<ForestNeedleJob.Near>(MostTrees, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            _args     = new NativeArray<GraphicsBuffer.IndirectDrawIndexedArgs>(args, Allocator.Persistent);
            _tuftBuffer    = new GraphicsBuffer(GraphicsBuffer.Target.Structured, tufts.Length, ForestTuft.Stride);
            _visibleBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Most, sizeof(uint));
            _argsBuffer    = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments, args.Length, GraphicsBuffer.IndirectDrawIndexedArgs.size);
            _tuftBuffer.SetData(_tufts);
            properties.SetBuffer(TuftsId, _tuftBuffer);
            properties.SetBuffer(PickedId, _visibleBuffer);
            properties.SetFloatArray(WideId, ForestNeedles.Wide());
        }

        public void Land(int start, int tiles, NativeArray<ForestTree> trees, NativeArray<ForestTile> places)
        {
            NativeArray<ForestTree>.Copy(trees, 0, _trees, start * ForestTile.Trees, tiles * ForestTile.Trees);
            NativeArray<ForestTile>.Copy(places, 0, _tiles, start, tiles);
        }

        // Before the cushions are drawn, which shrink where the needles are.
        public void Push(MaterialPropertyBlock properties)
        {
            float reach = _settings.NeedleReach;
            properties.SetVector(FadeId, reach > 0f ? new Vector4(reach, 1f / (ForestNeedles.Fade * reach)) : Vector4.zero);
        }

        public void Draw(float3 camera, int drawn, float sway, NativeArray<int> slots, NativeArray<float4> planes, NativeArray<float4> positions,
                         NativeArray<ScatterRange> ranges, NativeArray<uint> regions, NativeArray<ForestCullTile> cull, MaterialPropertyBlock properties)
        {
            _total[0] = 0;
            float reach = _settings.NeedleReach;
            if (!(reach > 0f) || drawn == 0) return;
            using (s_Cull.Auto())
                new ForestNeedleJob
                {
                    Camera = camera, Reach = reach, Sway = sway, Drawn = drawn, Planes = planes, DrawnSlots = slots, Positions = positions, Ranges = ranges, Regions = regions,
                    CullTiles = cull, Tiles = _tiles, Trees = _trees, Tufts = _tufts, First = _first, Balls = _balls, Nearest = _nearest,
                    Picked = _picked, PickedGroup = _pickedGroup, Visible = _visible, Args = _args, Total = _total,
                }.Run();
            if (_total[0] == 0) return;
            _visibleBuffer.SetData(_visible, 0, 0, _total[0]);
            _argsBuffer.SetData(_args);
            var rp = new RenderParams(_settings.NeedleMaterial)
            {
                matProps = properties, worldBounds = new Bounds(camera, Vector3.one * (2f * (reach + 4f + sway))),
                shadowCastingMode = ShadowCastingMode.Off, receiveShadows = true,
            };
            Graphics.RenderMeshIndirect(rp, _mesh, _argsBuffer, ForestNeedles.Groups);
        }

        public void Dispose()
        {
            _trees.Dispose(); _tiles.Dispose(); _tufts.Dispose(); _first.Dispose(); _balls.Dispose(); _total.Dispose(); _picked.Dispose();
            _visible.Dispose(); _pickedGroup.Dispose(); _nearest.Dispose(); _args.Dispose();
            _tuftBuffer.Dispose(); _visibleBuffer.Dispose(); _argsBuffer.Dispose();
            if (Application.isPlaying) UnityEngine.Object.Destroy(_mesh); else UnityEngine.Object.DestroyImmediate(_mesh);
        }
    }
}
