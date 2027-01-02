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
using Sonoma.Core.Generation;
using Sonoma.Core.Surface;
using Sonoma.Systems.Configuration;
using Debug = UnityEngine.Debug;

namespace Sonoma.Core.Content
{
    // The trees on the terrain (Docs/M7_Content_Plan.md, M7e): the forest's part of TerrainScatter, which
    // owns the chunks' slots, their places and the jobs, and tells this of them. It keeps the tiles, culls
    // them and draws them, by two indirect calls: one for the shadow map and one for the picture.
    //
    // A parent's trees stay until its children's are there. A chunk is shown whether or not its trees have
    // landed, and one that is still waiting for its own has its share of its nearest ancestor's drawn in
    // their place (Hold). At a split that is the same picture, since a child starts out fully morphed.
    public sealed class TerrainForest : IDisposable
    {
        static readonly int TreesId   = Shader.PropertyToID("_ForestTrees");
        static readonly int TilesId   = Shader.PropertyToID("_ForestTiles");
        static readonly int VisibleId = Shader.PropertyToID("_ForestVisible");
        static readonly int ChunksId  = Shader.PropertyToID("_ForestChunks");
        static readonly int CanopyId  = Shader.PropertyToID("_SonomaForestCanopy");
        static readonly int CrownsId  = Shader.PropertyToID("_SonomaForestCrowns");
        static readonly int ParamsId  = Shader.PropertyToID("_SonomaForestParams");
        static readonly int ShadeId   = Shader.PropertyToID("_SonomaForestShade");
        static readonly int EyeId     = Shader.PropertyToID("_SonomaForestEye");
        static readonly int CrownId   = Shader.PropertyToID("_SonomaForestCrown");
        static readonly int BiomesId  = Shader.PropertyToID("_SonomaForestBiomes");
        static readonly int ColorId   = Shader.PropertyToID("_Color");
        static readonly int BarkId     = Shader.PropertyToID("_ForestBark");
        static readonly int BarkFadeId = Shader.PropertyToID("_ForestBarkFade");
        static readonly int LodsId    = Shader.PropertyToID("_ForestLods");
        static readonly int WidenId   = Shader.PropertyToID("_ForestWiden");
        static readonly int CastId    = Shader.PropertyToID("_ForestCastFrom");

        public const int CrownSteps = 8;           // SONOMA_CROWN_STEPS

        static readonly ProfilerMarker s_Upload = new ProfilerMarker("TerrainForest.Upload");
        static readonly ProfilerMarker s_Cull   = new ProfilerMarker("TerrainForest.Cull");
        static readonly ProfilerMarker s_Draw   = new ProfilerMarker("TerrainForest.Draw");

        struct Slot
        {
            public NodeId Node;
            public int    DrawnAt;           // its place in _drawn, or -1
            public int    Trees;
            public bool   Shown, Landed;
        }

        readonly ForestSettings _settings;
        readonly ForestParams   _params;
        readonly int            _levels;
        readonly float          _mostRadius;       // of a tile's sphere
        readonly float4         _lodDistances;

        // Not readonly: Dispose on a readonly struct field frees a copy (GenerationScheduler).
        NativeArray<ForestCullTile> _cull;
        NativeArray<ScatterRange>   _ranges;       // in tiles, by slot
        NativeArray<uint>           _regions;      // which of a slot's sixteenths are drawn
        NativeArray<int>            _drawn, _total;
        NativeArray<uint>           _picked, _visible;
        NativeArray<byte>           _pickedGroup;
        NativeArray<GraphicsBuffer.IndirectDrawIndexedArgs> _args;

        readonly RangeAllocator _allocator;
        readonly Slot[]         _slots;
        readonly int[]          _held;             // the slots whose trees are drawn for a descendant's
        readonly Dictionary<NodeId, int> _slotOf;
        readonly MaterialPropertyBlock   _properties = new MaterialPropertyBlock();
        readonly Mesh           _mesh;
        readonly GraphicsBuffer _treeBuffer, _tileBuffer, _visibleBuffer, _argsBuffer;
        readonly Texture2D      _canopy;
        readonly Texture3D      _crowns;
        readonly Vector4[]      _crown = new Vector4[CrownSteps], _tinted = new Vector4[CrownSteps], _biomes = new Vector4[Biomes.MaxBiomes];
        readonly float          _crownUp;
        readonly TerrainNeedles _needles;          // null for none
        int  _drawnCount, _heldCount;
        long _frameTicks;
        bool _fullWarned;

        // For the overlay, the frame log and the tests.
        public int    Resident     { get; private set; }     // tiles on resident chunks, and the trees on them
        public int    Trees        { get; private set; }
        public int    Drawn        => _total[0];             // tiles, once for each level its trees are at, and again for the shadow map
        public int    HeldCount    => _heldCount;
        public int    Needled      => _needles?.Drawn ?? 0;  // cushions of foliage with their needles drawn
        public int    Capacity     => _allocator.Capacity;
        public int    BufferUsed   => _allocator.Used;
        public int    BufferPeak   => _allocator.Peak;
        public long   PlacedChunks { get; private set; }     // of a depth that carries trees
        public double PlaceMilliseconds { get; private set; }
        public long   RefusedChunks { get; private set; }
        public float  LastFrameMs  { get; private set; }     // the main thread's, and part of TerrainScatter's
        public ref readonly ForestParams Params => ref _params;

        // For the test that a swap bares the ground without it.
        public bool   HoldsParents = true;
        // Off, every tree near enough casts, as they must for a test that turns the sun after they are drawn.
        public bool   CullsShadows = true;
        // How far the wind may move any part of a tree, in metres, which culling allows for. TerrainRoot sets it.
        public float  Sway;

        // Throws, naming the settings, what it could not draw or place. slots is the scatter's.
        public TerrainForest(ForestSettings settings, ForestBiome[] biomes, in SurfaceDef surface, RootQuad[] roots, in HeightParams hp,
                             in ScatterLattice lattice, int maxDepth, Func<int, double> splitDistance, int slots)
        {
            ForestMesh.Check(settings);
            float2 extent = ForestMesh.Extent(settings.Levels, settings.Canopy.Widen);
            try { _params = ForestParams.Create(settings.ToConfig(), surface, roots[0], hp, lattice, maxDepth, splitDistance, biomes, extent.x, extent.y); }
            catch (ArgumentOutOfRangeException e) { throw new ArgumentException($"ForestSettings '{settings.name}': {e.Message}"); }
            _settings = settings;
            _levels   = settings.Levels.Length;
            _lodDistances = float.MaxValue;
            for (int l = 0; l < _levels - 1; l++) _lodDistances[l] = settings.LodDistances[l];
            // A tile is up to 1.4 of its width across and its trees within its corners, with room for the relief.
            _mostRadius = 2f * settings.TileWidth + ForestTree.MostSize * math.cmax(extent);

            _allocator = new RangeAllocator(Mathf.NextPowerOfTwo(math.clamp(settings.Capacity, 64, 1 << ForestCullJob.IndexBits)), 1);
            _slots     = new Slot[slots];
            _held      = new int[slots];
            _slotOf    = new Dictionary<NodeId, int>(slots);
            for (int i = 0; i < slots; i++) _slots[i].DrawnAt = -1;

            (ForestTuft[] tufts, int[] tuftOf)[] needled = null;
            int[] firstTuft = null;
            if (settings.NeedleMaterial != null)
            {
                needled = new (ForestTuft[], int[])[math.min(ForestMesh.CushionLevels, _levels)];
                for (int l = needled.Length - 1; l >= 0; l--) needled[l].tufts = ForestNeedles.Measure(settings.Levels[l], out firstTuft, out needled[l].tuftOf);
            }
            _mesh = ForestMesh.Combine(settings.Levels, out var args, needled, settings.Bark != null);
            _properties.SetTexture(BarkId, settings.Bark != null ? settings.Bark : Texture2D.grayTexture);
            int capacity = _allocator.Capacity;
            if (needled != null) _needles = new TerrainNeedles(settings, needled[0].tufts, firstTuft, capacity, _properties);
            _args        = new NativeArray<GraphicsBuffer.IndirectDrawIndexedArgs>(args, Allocator.Persistent);
            _cull        = new NativeArray<ForestCullTile>(capacity, Allocator.Persistent);
            _ranges      = new NativeArray<ScatterRange>(slots, Allocator.Persistent);
            _regions     = new NativeArray<uint>(slots, Allocator.Persistent);
            _drawn       = new NativeArray<int>(slots, Allocator.Persistent);
            _total       = new NativeArray<int>(1, Allocator.Persistent);
            // Room for every tile twice, though few are at two levels or cast a shadow.
            _picked      = new NativeArray<uint>(2 * capacity, Allocator.Persistent);
            _visible     = new NativeArray<uint>(2 * capacity, Allocator.Persistent);
            _pickedGroup = new NativeArray<byte>(2 * capacity, Allocator.Persistent);

            _treeBuffer    = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity * ForestTile.Trees, ForestTree.Stride);
            _tileBuffer    = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, ForestTile.Stride);
            _visibleBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 2 * capacity, sizeof(uint));
            _argsBuffer    = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments, args.Length, GraphicsBuffer.IndirectDrawIndexedArgs.size);
            _properties.SetBuffer(TreesId, _treeBuffer);
            _properties.SetBuffer(TilesId, _tileBuffer);
            _properties.SetBuffer(VisibleId, _visibleBuffer);
            _properties.SetVector(LodsId, _lodDistances);
            var widen = Vector4.zero;
            for (int l = 1; l < _levels; l++) widen[l - 1] = settings.Canopy.Widen[l];
            _properties.SetVector(WidenId, widen);

            _canopy = new Texture2D(ForestCanopy.Densities, ForestCanopy.Elevations, TextureFormat.RGBAFloat, false, true)
                { name = "Sonoma forest canopy", hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            _canopy.SetPixelData(Array.ConvertAll(settings.Canopy.Values, v => (Vector4)v), 0);
            _canopy.Apply(false, true);
            _crowns = ForestCrownJob.Bake();
            _crownUp = ForestMesh.Crown(settings.Levels[_levels - 1], settings.Canopy.Widen[_levels - 1], _crown);
            for (int b = 0; b < biomes.Length; b++) _biomes[b] = new Vector4(biomes[b].Tint.x, biomes[b].Tint.y, biomes[b].Tint.z, biomes[b].Size);
        }

        // What the terrain and the rocks need to know of the forest on them, and the trees of each other
        // (SonomaForest.hlsl). Every frame, as TerrainRoot's other globals are.
        public void Push()
        {
            Vector4 colour = _settings.Material.GetColor(ColorId).linear;
            for (int k = 0; k < CrownSteps; k++) _tinted[k] = Vector4.Scale(_crown[k], colour);
            float start = ForestParams.FarBand * _params.Range;
            Shader.SetGlobalTexture(CanopyId, _canopy);
            Shader.SetGlobalTexture(CrownsId, _crowns);
            Shader.SetGlobalVectorArray(CrownId, _tinted);
            Shader.SetGlobalVectorArray(BiomesId, _biomes);
            // A sun that casts none has no shadow map to agree with, and the forest keeps its whole shade.
            Light sun     = RenderSettings.sun;
            float through = sun != null && sun.shadows != LightShadows.None ? 1f - sun.shadowStrength : 0f;
            Shader.SetGlobalVector(ShadeId, new Vector4(_settings.OwnShade, _settings.ShadowBlend, 1f - _settings.ShadowStrength, through));
            Shader.SetGlobalVector(ParamsId, new Vector4(_params.Canopy, start, 1f / (_params.Range - start), _crownUp));
        }

        // No forest: 0 trees to a cell, which is what an unset global reads as.
        public static void PushNone()
        {
            Shader.SetGlobalTexture(CanopyId, Texture2D.blackTexture);
            Shader.SetGlobalTexture(CrownsId, null);
            Shader.SetGlobalVector(ShadeId, Vector4.zero);
            Shader.SetGlobalVector(ParamsId, Vector4.zero);
        }

        // The scatter's, by slot: where each chunk is in render space, and its depth.
        public void UseChunks(GraphicsBuffer chunks) => _properties.SetBuffer(ChunksId, chunks);

        // -- The chunk's life ------------------------------------------------

        public void Take(int slot, in NodeId node)
        {
            _slots[slot] = new Slot { Node = node, DrawnAt = -1 };
            _slotOf[node] = slot;
        }

        // What a job cost, whether or not its chunk is still there.
        public void Count(in ForestPlaced placed)
        {
            PlacedChunks++;
            var ratio = ProfilerUnsafeUtility.TimestampToNanosecondsConversionRatio;
            PlaceMilliseconds += placed.Ticks * (double)ratio.Numerator / ratio.Denominator * 1e-6;
        }

        public void Land(int slot, NativeArray<ForestTree> trees, NativeArray<ForestTile> tiles, NativeArray<ForestCullTile> cull, in ForestPlaced placed)
        {
            _slots[slot].Landed = true;
            if (placed.Tiles == 0) return;
            long started = Stopwatch.GetTimestamp();
            int  start   = _allocator.Allocate(placed.Tiles);
            if (start < 0) { Refuse(); return; }
            using (s_Upload.Auto())
            {
                _treeBuffer.SetData(trees, 0, start * ForestTile.Trees, placed.Tiles * ForestTile.Trees);
                _tileBuffer.SetData(tiles, 0, start, placed.Tiles);
            }
            _needles?.Land(start, placed.Tiles, trees, tiles);
            NativeArray<ForestCullTile>.Copy(cull, 0, _cull, start, placed.Tiles);
            _ranges[slot] = new ScatterRange { Start = start, Count = placed.Tiles, Centre = placed.Centre, Radius = placed.Radius };
            _slots[slot].Trees = placed.Trees;
            Resident += placed.Tiles;
            Trees    += placed.Trees;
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
            var r = _ranges[slot];
            if (r.Count == 0) return;
            _allocator.Free(r.Start, r.Count);
            Resident -= r.Count;
            Trees    -= s.Trees;
            _ranges[slot] = default;
        }

        // Keeps the list of slots to draw: those shown and with trees on them.
        void Draw(int slot)
        {
            ref var s = ref _slots[slot];
            bool on = s.Shown && _ranges[slot].Count > 0;
            _regions[slot] = on ? ForestPlacement.AllRegions : 0u;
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
            Debug.LogWarning($"[TerrainForest] No room for more trees: a chunk comes up bare. Raise the Capacity of " +
                             $"'{_settings.name}' ({_allocator.Capacity:N0} tiles), or lower its DepthsUp.");
        }

        // -- The frame -------------------------------------------------------

        // Lets go of what was held for the last frame. Hold follows, for each chunk that is drawn and waits.
        public void Begin()
        {
            for (int i = 0; i < _heldCount; i++)
                if (_slots[_held[i]].DrawnAt < 0) _regions[_held[i]] = 0u;
            _heldCount = 0;
        }

        // This chunk is drawn and its trees have not landed, so its nearest ancestor whose have draws them. The
        // ancestors of a drawn chunk are resident (LodSelector). Two depths up at most: three down, a chunk's
        // share is less than the sixteenth its ancestor's trees are told apart by.
        public void Hold(in NodeId node)
        {
            if (!HoldsParents) return;
            var a = node;
            for (int up = 0; up < 2 && a.Depth > _params.MinDepth; up++)
            {
                a = a.Parent;
                if (!_slotOf.TryGetValue(a, out int slot) || !_slots[slot].Landed) continue;
                if (_ranges[slot].Count == 0 || _slots[slot].DrawnAt >= 0) return;
                if (_regions[slot] == 0u) _held[_heldCount++] = slot;
                _regions[slot] |= ForestPlacement.RegionsUnder(node, a);
                return;
            }
        }

        // Culls and draws, for every camera. planes and positions are the scatter's, for this frame.
        public void Draw(float3 camera, NativeArray<float4> planes, NativeArray<float4> positions, float shadowDistance)
        {
            long started = Stopwatch.GetTimestamp();
            // With nothing to draw too: from orbit the ground asks how far off it is.
            Shader.SetGlobalVector(EyeId, new Vector4(camera.x, camera.y, camera.z, 0f));
            _total[0] = 0;
            if (_drawnCount + _heldCount > 0)
            {
                for (int i = 0; i < _heldCount; i++) _drawn[_drawnCount + i] = _held[i];
                float reach = shadowDistance + _settings.ShadowMargin;
                // Near the camera the first levels have no foliage where there are needles, so they cast no shadow there.
                int   cast  = math.clamp(_settings.ShadowLevel, _needles != null ? math.min(ForestMesh.CushionLevels, _levels - 1) : 0, _levels - 1);
                _properties.SetFloat(CastId, cast);
                _needles?.Push(_properties);
                bool barked = _settings.Bark != null && _settings.BarkReach > 0f;
                _properties.SetVector(BarkFadeId, barked ? new Vector4(_settings.BarkReach, 1f / (0.5f * _settings.BarkReach), _settings.BarkRelief) : Vector4.zero);
                Light sun   = RenderSettings.sun;
                float3 light = CullsShadows && sun != null ? sun.transform.forward : Vector3.zero;
                using (s_Cull.Auto())
                    new ForestCullJob
                    {
                        Camera = camera, Range = _params.Range, ShadowReach = reach, Sway = Sway, Light = light, ShadowDistance = shadowDistance, LodDistances = _lodDistances,
                        Drawn = _drawnCount + _heldCount, Levels = _levels, CastFrom = cast, Planes = planes, DrawnSlots = _drawn, Positions = positions,
                        Ranges = _ranges, Regions = _regions, Tiles = _cull, Picked = _picked, PickedGroup = _pickedGroup,
                        Visible = _visible, Args = _args, Total = _total,
                    }.Run();
                using (s_Draw.Auto())
                    if (_total[0] > 0)
                    {
                        _visibleBuffer.SetData(_visible, 0, 0, _total[0]);
                        _argsBuffer.SetData(_args);
                        Issue(camera, 0, ShadowCastingMode.ShadowsOnly, math.min(reach, _params.Range) + 2f * _mostRadius + Sway);
                        Issue(camera, _levels, ShadowCastingMode.Off, _params.Range + _mostRadius + Sway);
                    }
                _needles?.Draw(camera, _drawnCount + _heldCount, Sway, _drawn, planes, positions, _ranges, _regions, _cull, _properties);
            }
            _frameTicks += Stopwatch.GetTimestamp() - started;
            LastFrameMs  = (float)(_frameTicks * 1000.0 / Stopwatch.Frequency);
            _frameTicks  = 0;
        }

        // There is no camera.
        public void DrawNothing() => _total[0] = 0;

        void Issue(float3 camera, int firstGroup, ShadowCastingMode shadows, float reach)
        {
            uint any = 0;
            for (int g = firstGroup; g < firstGroup + _levels; g++) any |= _args[g].instanceCount;
            if (any == 0) return;
            var rp = new RenderParams(_settings.Material)
            {
                matProps = _properties, worldBounds = new Bounds(camera, Vector3.one * (2f * reach)),
                shadowCastingMode = shadows, receiveShadows = true,
            };
            Graphics.RenderMeshIndirect(rp, _mesh, _argsBuffer, _levels, firstGroup);
        }

        // -- For tests and tools ---------------------------------------------

        // The trees in the picture, whichever way the camera looks: those of the chunks shown, and those held at
        // the last Draw. As the GPU has them, each with its number in its tile's mesh. Allocates.
        public List<(NodeId carrier, int tree, ForestTree record)> DrawnTrees()
        {
            var all = new List<(NodeId, int, ForestTree)>();
            for (int d = 0; d < _drawnCount + _heldCount; d++)
            {
                int slot = d < _drawnCount ? _drawn[d] : _held[d - _drawnCount];
                var r    = _ranges[slot];
                var a    = new ForestTree[r.Count * ForestTile.Trees];
                _treeBuffer.GetData(a, 0, r.Start * ForestTile.Trees, a.Length);
                for (int i = 0; i < a.Length; i++)
                    if (a[i].Stands && (_regions[slot] >> a[i].Region & 1u) != 0u) all.Add((_slots[slot].Node, i % ForestTile.Trees, a[i]));
            }
            return all;
        }

        public void Dispose()
        {
            if (PlacedChunks > 0)
                Debug.Log($"[TerrainForest] Peak buffer use {_allocator.Peak:N0} of {_allocator.Capacity:N0} tiles; {PlacedChunks:N0} chunks planted at " +
                          $"{PlaceMilliseconds / PlacedChunks:F3} ms each, {RefusedChunks:N0} refused.");
            if (Shader.GetGlobalTexture(CanopyId) == _canopy) PushNone();
            _needles?.Dispose();
            _args.Dispose(); _cull.Dispose(); _ranges.Dispose(); _regions.Dispose(); _drawn.Dispose(); _total.Dispose();
            _picked.Dispose(); _visible.Dispose(); _pickedGroup.Dispose();
            _treeBuffer.Dispose(); _tileBuffer.Dispose(); _visibleBuffer.Dispose(); _argsBuffer.Dispose();
            foreach (var o in new UnityEngine.Object[] { _mesh, _canopy, _crowns })
                if (Application.isPlaying) UnityEngine.Object.Destroy(o); else UnityEngine.Object.DestroyImmediate(o);
        }
    }
}
