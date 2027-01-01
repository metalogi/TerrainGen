using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Profiling.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.Rendering;
using Sonoma.Core.CoordinateSpace;
using Sonoma.Core.Generation;
using Sonoma.Core.Surface;
using Sonoma.Systems.Configuration;
using Debug = UnityEngine.Debug;

namespace Sonoma.Core.Content
{
    // The grass on the terrain (Docs/M7_Content_Plan.md, M7g): the grass's part of TerrainScatter, which owns the chunks'
    // slots, their places and the jobs, and tells this of them. It keeps a copy of the ground of the finest chunks on the
    // GPU. Every frame it picks the cells near enough and in view, and a compute shader stands what grows in them
    // for one indirect draw. Nothing of a tuft is kept from one frame to the next, or known to the CPU.
    //
    // As with the trees, a chunk drawn before its own ground is here has its share of its parent's drawn for it (Hold).
    public sealed class TerrainGrass : IDisposable
    {
        static readonly int CoverId     = Shader.PropertyToID("_SonomaGrassCover");
        static readonly int ParamsId    = Shader.PropertyToID("_SonomaGrassParams");
        static readonly int SlopeId     = Shader.PropertyToID("_SonomaGrassSlope");
        static readonly int ShoreId     = Shader.PropertyToID("_SonomaGrassShore");
        static readonly int ToneId      = Shader.PropertyToID("_SonomaGrassTone");
        static readonly int EyeId       = Shader.PropertyToID("_SonomaGrassEye");
        static readonly int PlantsId    = Shader.PropertyToID("_SonomaGrassPlants");
        static readonly int LeavesId    = Shader.PropertyToID("_SonomaGrassLeaves");
        static readonly int SizesId     = Shader.PropertyToID("_SonomaGrassSizes");
        static readonly int GroundId    = Shader.PropertyToID("_GrassGround");
        static readonly int ChunksId    = Shader.PropertyToID("_GrassChunks");
        static readonly int ChunkAtId   = Shader.PropertyToID("_GrassChunkAt");
        static readonly int GroupsId    = Shader.PropertyToID("_GrassGroups");
        static readonly int TuftsId     = Shader.PropertyToID("_GrassTufts");
        static readonly int TuftsOutId  = Shader.PropertyToID("_GrassTuftsOut");
        static readonly int CountsId    = Shader.PropertyToID("_GrassCounts");
        static readonly int ArgsId      = Shader.PropertyToID("_GrassArgs");
        static readonly int ResolutionId = Shader.PropertyToID("_GrassResolution");
        static readonly int CellDepthId = Shader.PropertyToID("_GrassCellDepth");
        static readonly int SeedId      = Shader.PropertyToID("_GrassSeed");
        static readonly int ReachId     = Shader.PropertyToID("_GrassReach");
        static readonly int VaryId      = Shader.PropertyToID("_GrassVary");
        static readonly int SunId       = Shader.PropertyToID("_GrassSun");
        static readonly int PlanesId    = Shader.PropertyToID("_GrassPlanes");
        static readonly int RoomId      = Shader.PropertyToID("_GrassRoom");

        static readonly ProfilerMarker s_Upload = new ProfilerMarker("TerrainGrass.Upload");
        static readonly ProfilerMarker s_Cull   = new ProfilerMarker("TerrainGrass.Cull");
        static readonly ProfilerMarker s_Draw   = new ProfilerMarker("TerrainGrass.Draw");

        public const int TuftStride = 52;            // GrassTuft's in SonomaGrassTuft.hlsl
        const int Blocks = GrassParams.Blocks * GrassParams.Blocks;
        const uint All = 0xFFFFu;                    // of a chunk's blocks

        // Room for the tufts of each level, both kinds together: over twice what the widest view of full grassland
        // draws. A level that is full draws no more, and nothing else goes wrong.
        static readonly int[] s_room = { 4096, 16384, 77824 };

        // GrassChunk in SonomaGrassPlace.compute.
        [StructLayout(LayoutKind.Sequential)]
        struct Chunk
        {
            public int   Quad, X, Y, Cells, First, Slot;
            public float Most, Spare;
            public const int Stride = 32;
        }

        struct Slot
        {
            public NodeId Node;
            public int    DrawnAt;                   // its place in _drawn, or -1
            public bool   Shown, Landed;
        }

        readonly GrassSettings  _settings;
        readonly GrassParams    _params;
        readonly SurfaceDef     _surface;
        readonly RootQuad[]     _roots;
        readonly ComputeShader  _placer;
        readonly int            _place, _finish, _resolution;
        readonly float          _tall;

        // Not readonly: Dispose on a readonly struct field frees a copy (GenerationScheduler).
        NativeArray<float4> _blocks;                 // Blocks to a chunk's place
        NativeArray<int>    _placeOf, _drawn, _total;
        NativeArray<uint>   _regions, _groups;

        readonly Slot[]     _slots;
        readonly Stack<int> _freePlaces;
        readonly int[]      _held;
        readonly Dictionary<NodeId, int> _slotOf;
        readonly Chunk[]    _chunk  = new Chunk[1];
        readonly uint[]     _counts = new uint[9];
        readonly Vector4[]  _planes = new Vector4[6];
        readonly Mesh       _mesh;
        readonly GraphicsBuffer _groundBuffer, _placeBuffer, _groupBuffer, _tuftBuffer, _countBuffer, _argsBuffer;
        readonly MaterialPropertyBlock _properties = new MaterialPropertyBlock();
        readonly Texture2D  _cover;
        readonly Vector4[]  _plants = new Vector4[Biomes.MaxBiomes], _leaves = new Vector4[Biomes.MaxBiomes], _sizes = new Vector4[Biomes.MaxBiomes];
        readonly Vector4    _tone;
        int  _drawnCount, _heldCount;
        long _frameTicks;
        bool _fullWarned;

        // For the overlay, the frame log and the tests.
        public int    Resident      { get; private set; }    // chunks whose ground is here
        public int    Capacity      { get; }
        public int    Peak          { get; private set; }
        public int    Groups        => _total[0];            // of 8 x 8 cells looked at in the last frame
        public int    HeldCount     => _heldCount;
        public long   PlacedChunks  { get; private set; }    // of a depth that carries grass
        public double PlaceMilliseconds { get; private set; }
        public long   RefusedChunks { get; private set; }
        public float  LastFrameMs   { get; private set; }    // the main thread's, and part of TerrainScatter's
        public ref readonly GrassParams Params => ref _params;

        // For the test that a swap bares the ground without it.
        public bool   HoldsParents = true;

        // Throws, naming the settings, what it could not draw or place. slots is the scatter's, and colors the biomes' own, linear.
        public TerrainGrass(GrassSettings settings, GrassBiome[] biomes, float3[] colors, in SurfaceDef surface, RootQuad[] roots, in HeightParams hp,
                            in MacroParams macro, int maxDepth, Func<int, double> splitDistance, int slots)
        {
            if (!SystemInfo.supportsComputeShaders) throw new ArgumentException("this graphics API has no compute shaders, which stand it.");
            GrassMesh.Check(settings);
            try { _params = GrassParams.Create(settings.ToConfig(), surface, roots[0], hp, maxDepth, splitDistance, macro, biomes); }
            catch (ArgumentOutOfRangeException e) { throw new ArgumentException($"GrassSettings '{settings.name}': {e.Message}"); }
            _settings = settings; _surface = surface; _roots = roots; _resolution = hp.Resolution;
            // A Coast chunk's ground is still one grid of these.
            if ((_resolution - 1) % GrassParams.Blocks != 0) throw new ArgumentException($"GrassSettings '{settings.name}': a chunk of {_resolution} vertices does not come apart into {GrassParams.Blocks} blocks.");

            using (var table = settings.Cover.ToNative(Allocator.Temp))
            {
                float2 root = settings.Roots, over = GrassCover.Overhead(table, root);
                _tone = new Vector4(root.x, root.y, 1f / over.x, 1f / over.y);
                for (int b = 0; b < biomes.Length; b++)
                    if (!SoilExists(table, biomes[b], macro.Cover.Grass[b >> 2][b & 3], colors[b], root, _params, out float3 soil))
                        throw new ArgumentException($"GrassSettings '{settings.name}': no soil under the plants of biome {b} makes the two together its colour. It would have to be " +
                                                    $"({soil.x:F2}, {soil.y:F2}, {soil.z:F2}), linear. The inspector shows which.");
            }
            for (int b = 0; b < biomes.Length; b++)
            {
                var g = biomes[b];
                _plants[b] = new Vector4(g.Grass.x, g.Grass.y, g.Grass.z, macro.Cover.Grass[b >> 2][b & 3]);
                _leaves[b] = new Vector4(g.Under.x, g.Under.y, g.Under.z, g.UnderDensity);
                _sizes[b]  = new Vector4(g.GrassSize * g.GrassSize, g.UnderSize * g.UnderSize, 0f, 0f);
            }

            // An instance of its own: what is set on a compute shader is the asset's, and two terrains would share it.
            _placer = UnityEngine.Object.Instantiate(settings.Placer);
            _placer.hideFlags = HideFlags.HideAndDontSave;
            _place  = _placer.FindKernel("Place");
            _finish = _placer.FindKernel("Finish");

            _tall    = GrassParams.MostSize * (1f + settings.SizeVary) * GrassMesh.Tall(settings) * GrassMesh.BendRoom;
            Capacity = math.min(settings.Capacity, slots);
            _slots   = new Slot[slots];
            _held    = new int[slots];
            _slotOf  = new Dictionary<NodeId, int>(slots);
            _freePlaces = new Stack<int>(Capacity);
            for (int i = 0; i < slots; i++) _slots[i].DrawnAt = -1;
            for (int i = Capacity - 1; i >= 0; i--) _freePlaces.Push(i);

            _mesh    = GrassMesh.Combine(settings, out var args);
            _blocks  = new NativeArray<float4>(Capacity * Blocks, Allocator.Persistent);
            _placeOf = new NativeArray<int>(slots, Allocator.Persistent);
            for (int i = 0; i < slots; i++) _placeOf[i] = -1;
            _drawn   = new NativeArray<int>(slots, Allocator.Persistent);
            _total   = new NativeArray<int>(1, Allocator.Persistent);
            _regions = new NativeArray<uint>(slots, Allocator.Persistent);
            _groups  = new NativeArray<uint>(GrassCullJob.MostGroups, Allocator.Persistent);

            int vertices = _resolution * _resolution;
            _groundBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Capacity * vertices, GrassGround.Stride);
            _placeBuffer  = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Capacity, Chunk.Stride);
            _groupBuffer  = new GraphicsBuffer(GraphicsBuffer.Target.Structured, _groups.Length, sizeof(uint));
            _tuftBuffer   = new GraphicsBuffer(GraphicsBuffer.Target.Structured, s_room[0] + s_room[1] + s_room[2], TuftStride);
            _countBuffer  = new GraphicsBuffer(GraphicsBuffer.Target.Structured, _counts.Length, sizeof(uint));
            _argsBuffer   = new GraphicsBuffer(GraphicsBuffer.Target.Structured | GraphicsBuffer.Target.IndirectArguments, args.Length * 5, sizeof(uint));
            _argsBuffer.SetData(args);

            _placer.SetBuffer(_place, GroundId, _groundBuffer);
            _placer.SetBuffer(_place, ChunksId, _placeBuffer);
            _placer.SetBuffer(_place, GroupsId, _groupBuffer);
            _placer.SetBuffer(_place, TuftsOutId, _tuftBuffer);
            _placer.SetBuffer(_place, CountsId, _countBuffer);
            _placer.SetBuffer(_finish, CountsId, _countBuffer);
            _placer.SetBuffer(_finish, ArgsId, _argsBuffer);
            _placer.SetInt(ResolutionId, _resolution);
            _placer.SetInt(CellDepthId, _params.CellDepth);
            _placer.SetInt(SeedId, unchecked((int)_params.Seed));
            _placer.SetInts(RoomId, s_room[0], s_room[1], s_room[2], 0);
            _properties.SetBuffer(TuftsId, _tuftBuffer);

            _cover = new Texture2D(GrassCover.Densities, GrassCover.Elevations, TextureFormat.RGBAFloat, false, true)
                { name = "Sonoma grass cover", hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            _cover.SetPixelData(settings.Cover.Values, 0);
            _cover.Apply(false, false);
        }

        // Whether plants and soil can make up this biome's colour, wherever in it they are thickest: on open ground and in
        // forest, dry and wet. soil is the worst of them. A shade under black is let pass, since it is drawn as black.
        public static bool SoilExists(NativeArray<float4> table, in GrassBiome biome, float grass, float3 color, float2 root, in GrassParams p, out float3 soil)
        {
            soil = color;
            float worst = float.MaxValue;
            for (int k = 0; k < 4; k++)
            {
                float forest = k & 1, wet = k >> 1;
                float3 s = GrassCover.Soil(table, MeadowOf(biome, grass, forest, wet, p), color, root);
                float inside = math.min(math.cmin(s), math.cmin(1f - s));
                if (inside < worst) { worst = inside; soil = s; }
            }
            return worst >= -0.002f;
        }

        // What grows deep in a biome, on level ground clear of the sea.
        public static GrassCover.Meadow MeadowOf(in GrassBiome biome, float grass, float forest, float wet, in GrassParams p)
        {
            var only = p;
            only.Grass = default; only.Grass.c0.x = grass;
            only.Under = default; only.Under.c0.x = biome.UnderDensity;
            var one = new BiomeWeights(new float4(1f, 0f, 0f, 0f));
            float2 tufts = GrassPlacement.Density(one, forest, wet, p.ShoreFull + 1f, 1f, only);
            return new GrassCover.Meadow
            {
                Density = tufts * new float2(biome.GrassSize * biome.GrassSize, biome.UnderSize * biome.UnderSize), Grass = biome.Grass, Under = biome.Under,
            };
        }

        // What the terrain and the rocks need to know of the grass on them (SonomaGrass.hlsl). Every frame, as
        // TerrainRoot's other globals are.
        public void Push()
        {
            Shader.SetGlobalTexture(CoverId, _cover);
            Shader.SetGlobalVector(ParamsId, new Vector4(1f, _params.FadeStart, 1f / (_params.Reach - _params.FadeStart), _params.ForestShade));
            Shader.SetGlobalVector(SlopeId, new Vector4(_params.SlopeStart, _params.SlopeEnd, _params.CliffStart, 1f / (_params.CliffEnd - _params.CliffStart)));
            Shader.SetGlobalVector(ShoreId, new Vector4(_params.ShoreClear, _params.ShoreFull, _params.UnderOpen, _params.UnderWet));
            Shader.SetGlobalVector(ToneId, _tone);
            Shader.SetGlobalVectorArray(PlantsId, _plants);
            Shader.SetGlobalVectorArray(LeavesId, _leaves);
            Shader.SetGlobalVectorArray(SizesId, _sizes);
        }

        // No grass, which is what an unset global reads as.
        public static void PushNone()
        {
            Shader.SetGlobalTexture(CoverId, Texture2D.blackTexture);
            Shader.SetGlobalVector(ParamsId, Vector4.zero);
        }

        // The scatter's, by slot: where each chunk is in render space, and its depth.
        public void UseChunks(GraphicsBuffer chunks) => _placer.SetBuffer(_place, ChunkAtId, chunks);

        // -- The chunk's life ------------------------------------------------

        public void Take(int slot, in NodeId node)
        {
            _slots[slot] = new Slot { Node = node, DrawnAt = -1 };
            _slotOf[node] = slot;
        }

        // What the copy cost, whether or not its chunk is still there.
        public void Count(in GrassCopied copied)
        {
            PlacedChunks++;
            var ratio = ProfilerUnsafeUtility.TimestampToNanosecondsConversionRatio;
            PlaceMilliseconds += copied.Ticks * (double)ratio.Numerator / ratio.Denominator * 1e-6;
        }

        public void Land(int slot, NativeArray<GrassGround> ground, NativeArray<float4> blocks, in GrassCopied copied)
        {
            _slots[slot].Landed = true;
            if (!copied.Grows) return;
            long started = Stopwatch.GetTimestamp();
            if (_freePlaces.Count == 0) { Refuse(); return; }
            int place = _freePlaces.Pop(), vertices = _resolution * _resolution;
            var node  = _slots[slot].Node;
            int down  = _params.CellDepth - node.Depth;
            float area = GrassPlacement.CellArea(_surface, _roots[node.Quad], node, _params);
            _chunk[0] = new Chunk
            {
                Quad = node.Quad, X = node.X << down, Y = node.Y << down, Cells = 1 << down, First = place * vertices, Slot = slot, Most = _params.TuftsPerMetre * area,
            };
            using (s_Upload.Auto())
            {
                _groundBuffer.SetData(ground, 0, place * vertices, vertices);
                _placeBuffer.SetData(_chunk, 0, place, 1);
            }
            NativeArray<float4>.Copy(blocks, 0, _blocks, place * Blocks, Blocks);
            _placeOf[slot] = place;
            Resident++;
            Peak = math.max(Peak, Resident);
            Draw(slot);
            _frameTicks += Stopwatch.GetTimestamp() - started;
        }

        public void Show(int slot, bool shown)
        {
            _slots[slot].Shown = shown;
            Draw(slot);
        }

        public void Release(int slot)
        {
            ref var s = ref _slots[slot];
            // A chunk built again is in its new slot before the old one goes.
            if (_slotOf.TryGetValue(s.Node, out int at) && at == slot) _slotOf.Remove(s.Node);
            s.Shown = s.Landed = false;
            Draw(slot);
            if (_placeOf[slot] < 0) return;
            _freePlaces.Push(_placeOf[slot]);
            _placeOf[slot] = -1;
            Resident--;
        }

        // Keeps the list of slots to draw: those shown and with something growing.
        void Draw(int slot)
        {
            ref var s = ref _slots[slot];
            bool on = s.Shown && _placeOf[slot] >= 0;
            _regions[slot] = on ? All : 0u;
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

        void Refuse()
        {
            RefusedChunks++;
            if (_fullWarned) return;
            _fullWarned = true;
            Debug.LogWarning($"[TerrainGrass] No room for the ground of more chunks: one comes up without grass. Raise the Capacity of '{_settings.name}' ({Capacity:N0}).");
        }

        // -- The frame -------------------------------------------------------

        // Lets go of what was held for the last frame. Hold follows, for each chunk that is drawn and waits.
        public void Begin()
        {
            for (int i = 0; i < _heldCount; i++)
                if (_slots[_held[i]].DrawnAt < 0) _regions[_held[i]] = 0u;
            _heldCount = 0;
        }

        // This chunk is drawn and its ground has not landed, so its parent stands its grass, which is resident as
        // every ancestor of a drawn chunk is (LodSelector).
        public void Hold(in NodeId node)
        {
            if (!HoldsParents || node.Depth <= _params.MinDepth) return;
            var parent = node.Parent;
            if (!_slotOf.TryGetValue(parent, out int slot) || _placeOf[slot] < 0 || _slots[slot].DrawnAt >= 0) return;
            if (_regions[slot] == 0u) _held[_heldCount++] = slot;
            _regions[slot] |= Under(node);
        }

        // A child's quarter of its parent's blocks.
        static uint Under(in NodeId node)
        {
            const int Half = GrassParams.Blocks / 2;
            uint bits = 0u;
            for (int y = 0; y < Half; y++)
            for (int x = 0; x < Half; x++)
                bits |= 1u << (((node.Y & 1) * Half + y) * GrassParams.Blocks + (node.X & 1) * Half + x);
            return bits;
        }

        // Picks the cells, stands what grows in them and draws it, for every camera. planes and positions are the
        // scatter's, for this frame.
        public void Draw(Camera camera, NativeArray<float4> planes, NativeArray<float4> positions)
        {
            long   started = Stopwatch.GetTimestamp();
            float3 at      = camera.transform.position;
            // With nothing to draw too: the ground asks how far off it is.
            Shader.SetGlobalVector(EyeId, new Vector4(at.x, at.y, at.z, 0f));
            _total[0] = 0;
            if (_drawnCount + _heldCount > 0)
            {
                for (int i = 0; i < _heldCount; i++) _drawn[_drawnCount + i] = _held[i];
                using (s_Cull.Auto()) Cull(at, planes, positions);
                using (s_Draw.Auto())
                    if (_total[0] > 0)
                    {
                        Stand(camera, planes);
                        _placer.Dispatch(_finish, 1, 1, 1);
                        var rp = new RenderParams(_settings.Material)
                        {
                            matProps = _properties, worldBounds = new Bounds(at, Vector3.one * (2f * (_params.Reach + _tall))),
                            shadowCastingMode = ShadowCastingMode.Off, receiveShadows = true,
                        };
                        Graphics.RenderMeshIndirect(rp, _mesh, _argsBuffer, 2 * GrassMesh.Levels);
                    }
            }
            _frameTicks += Stopwatch.GetTimestamp() - started;
            LastFrameMs  = (float)(_frameTicks * 1000.0 / Stopwatch.Frequency);
            _frameTicks  = 0;
        }

        void Cull(float3 at, NativeArray<float4> planes, NativeArray<float4> positions) =>
            new GrassCullJob
            {
                Camera = at, Reach = _params.Reach, Tall = _tall, Drawn = _drawnCount + _heldCount, CellDepth = _params.CellDepth, Planes = planes, Positions = positions,
                DrawnSlots = _drawn, PlaceOf = _placeOf, Regions = _regions, Blocks = _blocks, Groups = _groups, Total = _total,
            }.Run();

        void Stand(Camera camera, NativeArray<float4> planes)
        {
            _groupBuffer.SetData(_groups, 0, 0, _total[0]);
            _countBuffer.SetData(_counts);
            for (int i = 0; i < 6; i++) _planes[i] = planes[i];
            _placer.SetVectorArray(PlanesId, _planes);
            _placer.SetVector(ReachId, new Vector4(_settings.ThinFrom.x, _settings.ThinFrom.y, _settings.LodDistances.x, _settings.LodDistances.y));
            // The pixel by a 1080p picture's height, for the bumps' mips.
            float pixel = 2f * math.tan(0.5f * math.radians(camera.fieldOfView)) / math.max(camera.pixelHeight, 1);
            _placer.SetVector(VaryId, new Vector4(_params.SizeVary, _settings.Vary, _tall, pixel));
            Light sun = RenderSettings.sun;
            _placer.SetVector(SunId, sun != null ? -sun.transform.forward : Vector3.up);
            _placer.Dispatch(_place, _total[0], 1, 1);
        }

        // There is no camera.
        public void DrawNothing() => _total[0] = 0;

        // -- For tests and tools ---------------------------------------------

        // A tuft as the compute shader stood it for a probe, with the C# side's inputs to it.
        public struct Probed
        {
            public float3 Foot;          // chunk-local, on the chunk's own ground
            public float  Rise, Elevation, Size, Turn, Own;
            public int    Kind, X, Y, Slot;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct Tuft
        {
            public float3 At;
            public uint   TurnOwn, Up, Ground, Size, Share, Light0, Light1, Light2, Light3, Light4;
        }

        // Every tuft of the chunks in the picture, whichever way the camera looks and however far off, by the same compute
        // shader. Waits for the GPU and allocates.
        public List<Probed> StandAll(Camera camera, NativeArray<float4> positions)
        {
            var all    = new List<Probed>();
            var planes = new NativeArray<float4>(6, Allocator.Temp);
            int most   = s_room[2];          // a whole chunk, which is more than are ever near
            var read   = new Tuft[most];
            _placer.EnableKeyword("_GRASS_PROBE");
            _placer.SetInts(RoomId, most, 0, 0, 0);
            for (int i = 0; i < 6; i++) planes[i] = new float4(0f, 0f, 0f, 1f);
            for (int d = 0; d < _drawnCount; d++)
            {
                int  slot = _drawn[d], side = (1 << (_params.CellDepth - _slots[slot].Node.Depth)) / GrassParams.Group, n = 0;
                for (int y = 0; y < side; y++)
                for (int x = 0; x < side; x++) _groups[n++] = (uint)_placeOf[slot] | (uint)x << 16 | (uint)y << 24;
                _total[0] = n;
                Stand(camera, planes);
                var counts = new uint[_counts.Length];
                _countBuffer.GetData(counts);
                int stood = (int)math.min(counts[0], (uint)most);
                _tuftBuffer.GetData(read, 0, 0, stood);
                for (int i = 0; i < stood; i++)
                {
                    var t = read[i];
                    all.Add(new Probed
                    {
                        Foot = t.At, Rise = math.asfloat(t.Light2), Elevation = math.asfloat(t.Light3), Size = math.f16tof32(t.Size & 0xFFFFu),
                        Turn = (t.TurnOwn & 0xFFFFu) / 65535f, Own = (t.TurnOwn >> 16) / 65535f, Kind = math.f16tof32(t.Light4 >> 16) > 0.5f ? 1 : 0,
                        X = (int)(t.Light1 & 0xFFFFu), Y = (int)(t.Light1 >> 16), Slot = slot,
                    });
                }
            }
            _placer.DisableKeyword("_GRASS_PROBE");
            _placer.SetInts(RoomId, s_room[0], s_room[1], s_room[2], 0);
            return all;
        }

        public NodeId NodeOf(int slot) => _slots[slot].Node;

        // The ground of a drawn chunk as the GPU has it. Allocates.
        public GrassGround[] GroundOf(int slot)
        {
            var a = new GrassGround[_resolution * _resolution];
            _groundBuffer.GetData(a, 0, _placeOf[slot] * a.Length, a.Length);
            return a;
        }

        // Outside play mode a draw stays queued from one Camera.Render to the next. This empties it, and the ground is left.
        public void Mow()
        {
            var a = new uint[10 * GrassMesh.Levels];
            _argsBuffer.GetData(a);
            for (int i = 1; i < a.Length; i += 5) a[i] = 0u;
            _argsBuffer.SetData(a);
        }

        // How many of each were drawn in the last frame: grass by level, then undergrowth. Waits for the GPU and allocates.
        public int[] Drawn()
        {
            var a = new uint[10 * GrassMesh.Levels];
            if (_total[0] > 0) _argsBuffer.GetData(a);
            var n = new int[2 * GrassMesh.Levels];
            for (int i = 0; i < n.Length; i++) n[i] = (int)a[5 * i + 1];
            return n;
        }

        public void Dispose()
        {
            if (PlacedChunks > 0)
                Debug.Log($"[TerrainGrass] Peak {Peak:N0} of {Capacity:N0} chunks' ground; {PlacedChunks:N0} copied at {PlaceMilliseconds / PlacedChunks:F3} ms each, {RefusedChunks:N0} refused.");
            if (Shader.GetGlobalTexture(CoverId) == _cover) PushNone();
            _blocks.Dispose(); _placeOf.Dispose(); _drawn.Dispose(); _total.Dispose(); _regions.Dispose(); _groups.Dispose();
            _groundBuffer.Dispose(); _placeBuffer.Dispose(); _groupBuffer.Dispose(); _tuftBuffer.Dispose(); _countBuffer.Dispose(); _argsBuffer.Dispose();
            foreach (var o in new UnityEngine.Object[] { _mesh, _cover, _placer })
                if (Application.isPlaying) UnityEngine.Object.Destroy(o); else UnityEngine.Object.DestroyImmediate(o);
        }
    }
}
