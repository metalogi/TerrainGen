using Unity.Mathematics;
using Unity.Profiling;
using UnityEngine;
using Sonoma.Core.Content;
using Sonoma.Core.CoordinateSpace;
using Sonoma.Core.Generation;
using Sonoma.Core.Rendering;
using Sonoma.Core.Surface;
using Sonoma.Systems.Configuration;

namespace Sonoma.Core.Quadtree
{
    // The scene's entry point to the terrain: owns the surface definition, the chunk pool,
    // the generation scheduler and the LOD selector, and drives them once per frame.
    //
    // The per-frame order is selector, then scheduler. The selector decides what should be
    // resident and what should be drawn using the chunks that already exist; the scheduler
    // then lands whatever finished, hidden, for the selector to show on the next pass. That
    // costs one frame of latency on a newly generated chunk and buys the guarantee that a
    // child is never drawn over the parent it replaces.
    public class TerrainRoot : MonoBehaviour
    {
        [Header("Settings")]
        public TerrainSettings Settings;
        public Material ChunkMaterial;
        [Tooltip("The water's material, for a TerrainSettings with Ocean on.")]
        public Material OceanMaterial;

        [Header("Topology")]
        public SurfaceType Topology = SurfaceType.CubeSphere;
        public double Radius   = 6371000.0;
        public double TileSize = 1000.0;
        public double Length   = 32000.0;
        public int    Cols     = 8;
        public int    Rows     = 4;
        public bool   TangentAdjust = true;

        [Header("Profiling")]
        [Tooltip("Record the terrain's frame for the whole session and write it to a CSV when the " +
                 "session ends, with a summary in the log (TerrainFrameLog). The Profiler window " +
                 "keeps only its last 2,000 frames; this keeps all of them, without the Profiler " +
                 "attached. A development player writes to persistentDataPath/FrameLogs, the " +
                 "Editor to Logs/FrameLogs.")]
        public FrameLogMode FrameLog = FrameLogMode.DevelopmentBuilds;
        [Tooltip("Frames the log has room for, preallocated: about 110 bytes each. Later frames " +
                 "are dropped, and the summary says how many.")]
        [Min(1)]
        public int FrameLogCapacity = 120000;
        TerrainFrameLog _frameLog;

        public SurfaceDef Surface { get; private set; }
        public RootQuad[] Roots   { get; private set; }

        GenerationScheduler _scheduler;
        LodSelector         _selector;
        ChunkPool           _pool;
        MacroMaps           _macro;
        SurfaceDef          _macroSurface;      // what the kept maps were built for (Rebuild)
        int                 _macroResolution;
        HeightParams        _params;
        OceanParams         _ocean;
        OceanWave[]         _waves;   // null for a flat sea or no ocean
        OceanWaveGlobals    _waveGlobals;
        LodMath             _lod;

        // The time the waves are drawn at, in seconds, in place of Time.timeAsDouble: set it to
        // freeze the sea for a frame capture or a test, clear it to let the sea run. Not serialized.
        public double? WaveTimeOverride { get; set; }

        // The morph ranges the vertex shader reads, one entry per depth. A global array
        // rather than a per-chunk MaterialPropertyBlock: a property block would break SRP
        // batching, which is the whole reason the chunk's depth travels in TEXCOORD2.w
        // instead of as a material property.
        //
        // The size matches SONOMA_MAX_MORPH_DEPTH + 1 in SonomaTerrainTriplanar.shader, and
        // is comfortably above the deepest addressable node: LodMath.Create refuses a
        // MaxDepth above NodeId.MaxAddressableDepth (30), so nothing can reach the shader's
        // clamp. That matters, because the clamp bounds the read but does not degrade
        // gracefully -- slot 31's range is centimetres wide, so a chunk landing there would
        // draw permanently morphed onto its parent rather than unmorphed.
        const  int              MorphRangeCount = 32;
        static readonly int     MorphRangesId   = Shader.PropertyToID("_SonomaMorphRanges");
        static readonly int     ViewPositionId  = Shader.PropertyToID(WorldOriginSystem.ViewPositionGlobal);
        static readonly int     LodVerticalId   = Shader.PropertyToID("_SonomaLodVertical");
        readonly        Vector4[] _morphRanges  = new Vector4[MorphRangeCount];

        // The biome colours the _SONOMA_BIOMES shader path blends by the weights it classifies from
        // the vertex's climate, one per biome slot, and the table it classifies by
        // (SonomaBiomes.hlsl). Globals, like _SonomaMorphRanges, for the same SRP-batcher reason;
        // and written into a material instead they would, in the Editor, permanently edit the
        // .mat asset from play mode. Linear, as the shader works.
        static readonly int     BiomeColorsId   = Shader.PropertyToID("_SonomaBiomeColors");
        static readonly int     BiomeTemperatureId = Shader.PropertyToID("_SonomaBiomeTemperature");
        static readonly int     BiomeMoistureId    = Shader.PropertyToID("_SonomaBiomeMoisture");
        static readonly int     BiomeParamsId      = Shader.PropertyToID("_SonomaBiomeParams");
        readonly        Vector4[] _biomeColors      = new Vector4[Biomes.MaxBiomes];
        readonly        Vector4[] _biomeTemperature = new Vector4[Biomes.MaxBiomes / 4];
        readonly        Vector4[] _biomeMoisture    = new Vector4[Biomes.MaxBiomes / 4];
        Vector4                 _biomeParams;
        // The ground's textures close up (M7c), or null for flat biome colours.
        GroundTextures          _ground;
        // What lies on the ground (M7d), or null for nothing.
        TerrainScatter          _scatter;
        TerrainWind             _wind;                // null for still air

        // The surface the sky's shell is found on: its type, radius and a cylinder's length. A global,
        // with the atmosphere's (AtmosphereLuts.PushModel), because the material is shared by scenes
        // with different skies; pushed in every scene, so none inherits another's sky.
        static readonly int     SurfaceId       = Shader.PropertyToID("_SonomaSurface");

        // The scattering model and its baked tables (Docs/Atmosphere_Plan.md, A3), from the
        // Atmosphere's settings. Baked in Build and again whenever the settings' Version moves, so
        // the sky can be tuned during play; a value the model refuses keeps the last good tables.
        AtmosphereModel         _air;
        bool                    _hasAir;
        AtmosphereLuts          _luts;
        int                     _airVersion = int.MinValue;
        // The asset the tables were baked from: a Version is per asset, so another asset at the same
        // count, or the same one set back after None, must still rebake.
        AtmosphereSettings      _airAsset;
        bool                    _airRefusedWarned;

        // The tables edit mode draws the Scene and Game views' sky with, before play: one pair for
        // the Editor, since every scene's TerrainRoot pushes the same globals.
        static AtmosphereLuts   s_editorLuts;

        // The ocean shader drops the water's skirts wherever the water is shallower than this: only
        // an Ocean chunk, everything deeper than the overlap, draws no terrain for a crack to show,
        // and seen through the shallows' transparent surface a skirt is a wall of water under it.
        // 0 with no ocean, which keeps every skirt.
        public const string OceanOverlapGlobal = "_SonomaOceanOverlap";
        static readonly int     OceanOverlapId  = Shader.PropertyToID(OceanOverlapGlobal);

        // Terrain height above the base surface at a base-surface point, in metres, at full
        // detail. For tools: TopologyFlyCamera scales its speed by clearance above the ground,
        // and at Earth scale the ground is kilometres from the base surface. Zero until the
        // terrain has started.
        //
        // Macro included, read at MaxDepth's level as the finest chunks read it. Without it the
        // ground is understated by the base height, kilometres: the fly camera then believes it
        // is that much higher, flies too fast, and sets its near plane to a hundredth of a
        // clearance it does not have, into the ground. The body is
        // TerrainHeightFunction.HeightAtPoint, which the tests call too.
        public float HeightAt(double3 surfacePoint) =>
            _selector == null || _macro == null ? 0f
            : TerrainHeightFunction.HeightAtPoint(Surface, surfacePoint, Settings.MaxDepth, _params,
                                                  _macro.Params, _macro.Reader);

        // -- The NavMesh hook (M6c, step 5) -----------------------------------

        readonly System.Collections.Generic.List<TerrainChunk> _navChunks =
            new System.Collections.Generic.List<TerrainChunk>();

        // Adds a NavMeshBuildSource to sources for every drawn chunk with a collider whose collider
        // bounds come within radius of centre, both in render space: the collider mesh, which is the
        // drawn grid without skirts or water, placed by the chunk's transform. Then one for the trunks
        // and rocks of each that has any near the camera (M7g, H7). Returns how many it added.
        // A builder collects again when TerrainChunk.ColliderVersion has moved since it last
        // did. Allocates nothing once sources has grown to the set.
        public int CollectNavMeshSources(Vector3 centre, float radius,
                                         System.Collections.Generic.List<UnityEngine.AI.NavMeshBuildSource> sources,
                                         int area = 0)
        {
            if (_selector == null) return 0;
            _navChunks.Clear();
            _selector.GatherDrawnColliders(_navChunks);

            int added = 0;
            float r2 = radius * radius;
            for (int i = 0; i < _navChunks.Count; i++)
            {
                var chunk = _navChunks[i];
                Matrix4x4 toWorld = chunk.transform.localToWorldMatrix;
                // Chunks are placed by translation alone, so the local box moves as a whole.
                Bounds b = chunk.ColliderMesh.bounds;
                b.center = toWorld.MultiplyPoint3x4(b.center);
                if (b.SqrDistance(centre) > r2) continue;

                sources.Add(new UnityEngine.AI.NavMeshBuildSource
                {
                    shape        = UnityEngine.AI.NavMeshBuildSourceShape.Mesh,
                    sourceObject = chunk.ColliderMesh,
                    transform    = toWorld,
                    area         = area,
                });
                added++;
            }
            // Trunks and rocks, which an agent goes round and does not climb: area 1 is Not Walkable.
            if (_scatter?.Solids != null) added += _scatter.Solids.CollectNavMeshSources(centre, radius, sources, 1);
            return added;
        }

        // The surface's up at an absolute point, outward on a sphere, towards the axis inside a
        // cylinder: the frame a NavMesh has to be built in, since world Y is up only at a pole.
        public double3 SurfaceUp(double3 absolutePoint) => SurfaceCoordinates.Up(Surface, absolutePoint);

        // Everything at a base-surface point as the deepest chunks have it: HeightAt's height, and the
        // slope, the climate at the ground, the biome weights and the cover (M7b). Zero until the
        // terrain has started, and nothing but the height without biomes. For tools (the fly camera's
        // readout).
        public SurfaceSite SiteAt(double3 surfacePoint) =>
            _selector == null || _macro == null ? default
            : SurfaceSite.AtPoint(Surface, surfacePoint, Settings.MaxDepth, _params, _macro.Params, _macro.Reader);

        // Whether the scene has biomes to name, and cover to report.
        public bool HasBiomes => _macro != null && _macro.Params.Enabled && _macro.Params.BiomeCount > 0;
        public bool HasCover  => _macro != null && _macro.Params.Cover.Enabled;

        // Biome names in weight order, and whether this scene has continents (so that sea level,
        // 0, divides ocean from land).
        public string BiomeName(int slot)
        {
            var b = Settings.Macro != null ? Settings.Macro.Biomes : null;
            return b != null && slot < b.Length && b[slot] != null ? b[slot].name : "Biome " + slot;
        }
        public bool HasContinents => Settings != null && Settings.Macro != null && Settings.Macro.Continents != null;

        // The sea (ocean-a), once Start has resolved it: whether the scene draws one, and its level
        // above the base surface. The level is the scene's sea level with or without an ocean, the
        // erosion's base level, which is what Land and Ocean mean in the fly camera's readout.
        public bool   HasOcean => _ocean.Enabled;
        public double SeaLevel => Settings != null ? Settings.SeaLevel : 0.0;

        // The largest a wave crest rises above SeaLevel (ocean-b, B6): 0 for a flat sea or none, and
        // until Start has built the waves. The fly camera keeps above it.
        public double WaveAmplitude => _ocean.Enabled ? _ocean.WaveAmplitude : 0.0;

        // The same where the floor is this far under the sea: the shallows damp the waves.
        public double WaveAmplitudeAt(double floorDepth) =>
            _ocean.Enabled ? OceanWaves.MaxAmplitude(_waves, floorDepth) : 0.0;

        // LodSelector.Reach as of the last frame: 1 with the tree caught up, or not built.
        public double Reach => _selector != null ? _selector.Reach : 1.0;

        public int ResidentChunks =>_selector != null ? _selector.ResidentCount : 0;
        public int VisibleChunks  => _selector != null ? _selector.VisibleCount  : 0;
        public int InFlightJobs   => _scheduler != null ? _scheduler.InFlightCount : 0;

        // -- The debug overlay's controls and stats (M6b) ----------------------

        // Whether the terrain is built: Start, or a Rebuild, got as far as the selector.
        public bool IsBuilt => _selector != null;

        // While on, LOD selection and the morph both measure from the absolute point the camera was
        // at when it froze, so the camera can fly out and look at the frozen tree. Both, because a
        // morph measured from somewhere else than the selection cracks every LOD boundary. The point
        // is absolute, so a rebase does not move it: each frame takes it back into render space
        // against the current origin (FrozenRenderPosition).
        public bool FreezeLod
        {
            get => _frozen;
            set
            {
                if (value && !_frozen)
                {
                    Vector3 camera = ViewPositionRenderSpace();
                    _frozenView = WorldOriginSystem.WorldOrigin + new double3(camera.x, camera.y, camera.z);
                }
                _frozen = value;
            }
        }
        bool    _frozen;
        double3 _frozenView;

        // The absolute point the LOD is frozen at; meaningful only while FreezeLod is on.
        public double3 FrozenViewPoint => _frozenView;

        // A frozen absolute point in render space against an origin: what Update measures from
        // while frozen. Narrowed once, from the double difference.
        public static Vector3 FrozenRenderPosition(double3 frozen, double3 origin) => (Vector3)(float3)(frozen - origin);

        long  _updateTicks;
        float _updateMs;

        // Fills the caller's struct; nothing allocates. All zero until the terrain is built.
        public void GetStats(ref TerrainStats stats)
        {
            stats          = default;
            stats.Frozen   = _frozen;
            stats.Rebases  = WorldOriginSystem.ActiveRebaseCount;
            stats.MaxDepth = Settings != null ? Settings.MaxDepth : 0;
            if (_selector == null) return;
            stats.Wanted   = _selector.WantedCount;
            stats.Resident = _selector.ResidentCount;
            stats.Visible  = _selector.VisibleCount;
            stats.Land     = _selector.ResidentLand;
            stats.Coast    = _selector.ResidentCoast;
            stats.Ocean    = _selector.ResidentOcean;
            stats.InFlight = _scheduler.InFlightCount;
            stats.Queued   = _scheduler.QueuedCount;
            stats.UpdateMs = _updateMs;
            stats.Uploads  = _scheduler.UploadCount;
            stats.UploadMs = _scheduler.UploadMilliseconds;
            stats.Baking   = _scheduler.BakingCount;
            stats.ColliderMinDepth = _scheduler.ColliderMinDepth == int.MaxValue ? -1 : _scheduler.ColliderMinDepth;
            stats.Colliders = _selector.CountColliders();
            if (_scatter == null) return;
            stats.Scattered       = _scatter.Resident;
            stats.ScatterDrawn    = _scatter.Drawn;
            stats.ScatterUsed     = _scatter.BufferUsed;
            stats.ScatterCapacity = _scatter.Capacity;
            stats.ScatterPlaced   = _scatter.PlacedChunks;
            stats.ScatterLate     = _scatter.LateChunks;
            stats.ScatterPlaceMs  = _scatter.PlaceMilliseconds;
            stats.ScatterMs       = _scatter.LastFrameMs;
            var solids = _scatter.Solids;
            stats.SolidChunks = solids?.Solid ?? -1;
            stats.SolidThings = solids?.Things ?? 0;
            stats.SolidMaking = solids?.Making ?? 0;
            stats.SolidMs     = solids?.LastFrameMs ?? 0f;
            var grass = _scatter.Grass;
            if (grass != null)
            {
                stats.GrassChunks   = grass.Resident;
                stats.GrassCapacity = grass.Capacity;
                stats.GrassGroups   = grass.Groups;
                stats.GrassPlaced   = grass.PlacedChunks;
                stats.GrassPlaceMs  = grass.PlaceMilliseconds;
                stats.GrassMs       = grass.LastFrameMs;
            }
            if (_scatter.Forest == null) return;
            var forest = _scatter.Forest;
            stats.ForestTiles    = forest.Resident;
            stats.ForestTrees    = forest.Trees;
            stats.ForestDrawn    = forest.Drawn;
            stats.ForestUsed     = forest.BufferUsed;
            stats.ForestCapacity = forest.Capacity;
            stats.ForestPlaced   = forest.PlacedChunks;
            stats.ForestPlaceMs  = forest.PlaceMilliseconds;
            stats.ForestMs       = forest.LastFrameMs;
        }

        // The tree by depth (LodSelector.CountByDepth); each array needs MaxDepth + 1 slots.
        public void CountByDepth(int[] wanted, int[] resident, int[] visible)
        {
            if (_selector != null) _selector.CountByDepth(wanted, resident, visible);
        }

        // For tests and tools: every node wanted this frame. Allocates an iterator.
        public System.Collections.Generic.IEnumerable<NodeId> WantedNodes() =>
            _selector != null ? _selector.WantedNodes() : System.Array.Empty<NodeId>();

        // Tears the terrain down and builds it again from the current settings (M6b, step 5), so
        // a value changed in the inspector during play takes effect. With macro false the macro
        // maps are kept, Earth's 2.2 s of startup; a change to anything they are built from --
        // the macro, continent or erosion settings, or the height parameters erosion reads --
        // needs macro true. A changed surface or chunk resolution rebuilds them either way, since
        // maps laid out for the old one would be read past their end. The frame log carries on
        // across it, and a freeze stays where it was.
        public void Rebuild(bool macro)
        {
            Teardown(keepMacro: !macro);
            enabled = true;
            Build();
        }

        void Start() => Build();

        void Build()
        {
            if (Settings == null)
            {
                Debug.LogError("[TerrainRoot] No TerrainSettings assigned; terrain will not generate.");
                enabled = false;
                return;
            }

            Surface = BuildSurface();
            Roots   = SurfaceMath.BuildRoots(Surface);
            _params = HeightParams.Create(Surface, Settings.ChunkResolution, Settings.OctaveWavelength0,
                                          Settings.OctaveCount, Settings.HeightScale,
                                          Settings.Persistence, Settings.Lacunarity, Settings.Seed);
            // The octave bands biomes scale separately. Without a macro layer every band gain is
            // zero, so where the bands fall changes nothing and they are left unset.
            if (Settings.Macro != null)
                _params = _params.WithBands(Settings.Macro.LowBandEdge, Settings.Macro.MidBandEdge);
            // Close-up roughness, when configured; without it one persistence runs throughout.
            if (Settings.RoughnessCrossover > 0.0)
                _params = _params.WithRoughness(Settings.FinePersistence, Settings.RoughnessCrossover);
            // The continental cutoff, with a continent map: the detail octaves it carries instead
            // are dropped (Docs/Continents_Plan.md, K4). Before LodMath and the scheduler, which
            // copy the parameters.
            ContinentSettings continents = Settings.Macro != null ? Settings.Macro.Continents : null;
            if (continents != null)
                _params = _params.WithContinentalCutoff(continents.DetailCutoff, continents.CoarseOctaveAmplitude);
            // The gully term's slope damping (M5c, E6), when configured. Before the macro build,
            // whose erosion checks it stays out of the octaves it erodes.
            if (Settings.GullyDamping > 0f)
                _params = _params.WithGullies(Settings.GullyDamping, Settings.GullyStartWavelength,
                                              Settings.WetFloorDamping);
            if (Settings.GullyAmplitude > 0f)
                _params = _params.WithSteeredGullies(Settings.GullyAmplitude, Settings.GullyWavelength,
                                                     Settings.GullyOctaves, Settings.GullySlope, Settings.WetGullyFade);
            // The shore rule, with an ocean: coarse vertices take the finer terrain's side of the sea
            // (Docs/Shore_Stability_Plan.md). Only the sample jobs read it.
            if (Settings.Ocean && Settings.ShoreLead > 0)
                _params = _params.WithShore(Settings.SeaLevel, Settings.ShoreLead, Settings.ShoreReferenceSize);
            _lod    = LodMath.Create(Surface, Settings, _params);
            FillBiomeColors();
            _ground = BuildGround();
            // The atmosphere's model and tables, validated and baked. Without one the sky is black
            // and nothing hazes.
            _airVersion = int.MinValue;
            _airAsset   = null;
            RefreshAir();
            if (_hasAir)
                Debug.Log($"[TerrainRoot] Baked the atmosphere's tables in {_luts.LastBakeMs:F1} ms.");

            if (_params.IsOctaveStarved(Settings.MaxDepth))
                Debug.LogWarning(
                    $"[TerrainRoot] OctaveCount {Settings.OctaveCount} runs out at depth " +
                    $"{Settings.OctaveCount - 1 - _params.K0}, so the " +
                    $"{Settings.MaxDepth + _params.K0 - Settings.OctaveCount + 1} deepest depths add " +
                    "vertices but no detail: the ground goes smooth as the camera descends. " +
                    $"Raise OctaveCount to {Settings.MaxDepth + _params.K0 + 1}. " +
                    "See HeightParams.IsOctaveStarved.");

            // The sea level and the erosion's base level are one number in two homes (ocean-a, A3).
            // Refused before the macro build, which a mismatch would otherwise run for seconds first.
            ErosionSettings erosion = Settings.Macro != null ? Settings.Macro.Erosion : null;
            OceanParams.CheckSeaLevel(Settings.SeaLevel, erosion != null, erosion != null ? erosion.BaseLevel : 0.0);
            if (Settings.Ocean && OceanMaterial == null)
            {
                Debug.LogError("[TerrainRoot] The TerrainSettings have Ocean on and there is no OceanMaterial; " +
                               "terrain will not generate.");
                enabled = false;
                return;
            }

            // Before the scheduler, whose jobs read it; built on workers and waited for, once. A
            // Rebuild that keeps the maps finds them here -- unless the surface or the resolution
            // has changed since they were built. The maps are addressed by root quad and laid out
            // by resolution, and MacroLayout.Index does not clamp a quad, so maps built for six
            // quads read past their end on an 8 x 4 cylinder, in every sample job and in HeightAt.
            if (_macro != null && !(_macroSurface.Equals(Surface) && _macroResolution == Settings.ChunkResolution))
            {
                Debug.Log("[TerrainRoot] The surface or the chunk resolution changed since the macro maps " +
                          "were built, so the rebuild builds them again.");
                _macro.Dispose();
                _macro = null;
            }
            if (_macro == null)
            {
                _macro           = BuildMacro();
                _macroSurface    = Surface;
                _macroResolution = Settings.ChunkResolution;
            }
            PushedBiomeTable(_macro.Params, _biomeTemperature, _biomeMoisture, out _biomeParams);

            // The flattened world the LOD measures in, which needs a bound on the terrain's height,
            // and so the macro layer's. Before the selector, which copies the LodMath.
            double envelope = _macro.MaxAbsHeight(_params);
            _lod = _lod.WithVertical(LodVertical.Create(Surface, Settings.LodVerticalScale, envelope));
            if (!_lod.Vertical.IsIdentity)
                Debug.Log($"[TerrainRoot] LOD measures distance with terrain heights scaled by " +
                          $"{_lod.Vertical.Scale:G3}, within a height envelope of " +
                          $"{_lod.Vertical.Envelope / 1000.0:F1} km. See LodVertical.");

            // The sea, after the macro maps, which bound the terrain's height it must lie within. Its
            // waves (ocean-b) are built here only for their bounds, which size the kinds, the overlap
            // and the water skirt; none is a flat sea.
            _waves = Settings.Ocean && Settings.Waves != null ? OceanWaves.Build(Settings.Waves.ToConfig()) : null;
            _ocean = OceanParams.Create(Settings.Ocean, Settings.SeaLevel, Settings.OceanTerrainOverlap,
                                        Settings.ChunkResolution, envelope, erosion != null,
                                        erosion != null ? erosion.BaseLevel : 0.0,
                                        (float)OceanWaves.MaxAmplitude(_waves), (float)OceanWaves.MaxDisplacement(_waves));
            if (_ocean.Enabled)
                Debug.Log($"[TerrainRoot] Ocean at {_ocean.SeaLevel:F1} m, overlap {_ocean.TerrainOverlap:F1} m" +
                          (_waves != null ? $", {_waves.Length} waves {_waves[0].Wavelength:G3}–{_waves[_waves.Length - 1].Wavelength:G3} m " +
                                            $"up to {_ocean.WaveAmplitude:F2} m high." : ", flat."));
            // Pushed every frame from PushShaderGlobals, and its phases again at every rebase. A
            // scene with no waves still pushes a count of 0, so no other scene's sea is left drawn.
            _waveGlobals = new OceanWaveGlobals(_waves, _lod.NominalSize(0) / (Settings.ChunkResolution - 1));

            _pool      = new ChunkPool(transform, ChunkMaterial, Settings.ChunkResolution,
                                       _ocean.Enabled ? OceanMaterial : null,
                                       colliders: Settings.ColliderDepths > 0);
            // Skirts are the fallback for transient states where the tree is briefly more
            // than one depth apart across an edge. Turned off, the scheduler zeroes their drop,
            // which leaves the skirt vertices in the mesh but flat against the edge, so the
            // vertex layout never changes.
            _scheduler = new GenerationScheduler(Surface, Roots, _params, _pool, Settings.SkirtsEnabled,
                                                 Settings.SkirtDepth, Settings.SkirtFraction,
                                                 Settings.MaxInFlightJobs, Settings.UploadBudgetMs,
                                                 _macro, _ocean,
                                                 GenerationScheduler.ColliderMinDepthFor(Settings.MaxDepth,
                                                                                         Settings.ColliderDepths));
            _selector  = new LodSelector(Surface, Roots, _lod, _scheduler, _pool,
                                         Settings.MaxResidentChunks);
            _scheduler.ChunkReady += _selector.OnChunkReady;
            _scatter = BuildScatter();
            _wind    = BuildWind();
            if (_scatter != null)
            {
                _scheduler.Content = _selector.Content = _scatter;
                _pool.Released     = _scatter.Release;
            }

            if (_frameLog == null && TerrainFrameLog.Active(FrameLog))
                _frameLog = new TerrainFrameLog(FrameLogCapacity, gameObject.scene.name);

            PushShaderGlobals(LodViewPosition(MeasuredFrom()));
        }

        // Everything the vertex shader needs to run the morph.
        //
        // _SonomaMorphRanges is (start_d, end_d) per depth in world metres, constant for a
        // given configuration but pushed every frame anyway: shader globals are process-wide,
        // and anything else that sets these names -- another TerrainRoot, a domain reload, an
        // editor script -- would otherwise leave the terrain morphing against someone else's
        // numbers.
        //
        // _SonomaViewPosition is the position the morph measures from, and pushing it here
        // rather than letting the shader read _WorldSpaceCameraPos is what makes all four
        // passes agree. URP restores _WorldSpaceCameraPos for the main-light shadow pass and
        // not for the additional-lights one, so a point or spot light casting shadows with no
        // shadowed directional light in the scene would morph the shadow geometry against a
        // stale camera. It is also the same value passed to LodSelector.Run below, so
        // selection and the morph cannot drift apart within a frame -- including a frame that
        // rebases, because WorldOriginSystem.ShiftOrigin moves this value with the world.
        //
        // It is the camera as the LOD sees it, flattened by LodVertical, and _SonomaLodVertical
        // is the map the shader flattens each vertex by before measuring: (Flatten, Anchor),
        // and (0, 0) -- the identity -- for a configuration that never set it, which is also
        // what an unset global reads as.
        void PushShaderGlobals(Vector3 viewPosition)
        {
            for (int d = 0; d < MorphRangeCount; d++)
            {
                _lod.MorphRange(d, out double start, out double end);
                _morphRanges[d] = new Vector4((float)start, (float)end, 0f, 0f);
            }
            Shader.SetGlobalVectorArray(MorphRangesId, _morphRanges);
            Shader.SetGlobalVector(ViewPositionId, viewPosition);
            Shader.SetGlobalVector(LodVerticalId, _lod.Vertical.ShaderParams);
            Shader.SetGlobalVectorArray(BiomeColorsId, _biomeColors);
            Shader.SetGlobalVectorArray(BiomeTemperatureId, _biomeTemperature);
            Shader.SetGlobalVectorArray(BiomeMoistureId, _biomeMoisture);
            Shader.SetGlobalVector(BiomeParamsId, _biomeParams);
            if (_ground != null) _ground.Push(_ocean.Enabled, (float)Settings.SeaLevel, Linear);
            else                 GroundTextures.PushNone();
            if (_scatter?.Forest != null) _scatter.Forest.Push();
            else                          TerrainForest.PushNone();
            if (_scatter?.Grass != null) _scatter.Grass.Push();
            else                         TerrainGrass.PushNone();
            // Stopped with the waves, and blowing their way (OceanWaveSettings.WindDirection).
            if (_wind != null) _wind.Push(WaveTimeOverride ?? Time.timeAsDouble);
            else               TerrainWind.PushNone();
            if (_scatter?.Forest != null) _scatter.Forest.Sway = _wind != null ? ForestTree.MostSize * _wind.MostLean : 0f;
            PushSky();
            _waveGlobals.Push(WaveTimeOverride ?? Time.timeAsDouble);
            Shader.SetGlobalFloat(OceanOverlapId, _ocean.Enabled ? _ocean.TerrainOverlap : 0f);
        }

        // Every frame rather than once, like the morph ranges, and so that the sky can be tuned in the
        // inspector during play: a change to the Atmosphere's settings bakes its tables again here.
        // Otherwise a handful of global pushes; nothing allocates.
        void PushSky()
        {
            PushSurface(Surface);
            RefreshAir();
            if (_hasAir)
            {
                _luts.Push();
                AtmosphereLuts.PushModel(_air, Settings.Atmosphere.SunDiscParams);
            }
            else
                AtmosphereLuts.PushNone();
        }

        // Bakes the tables when the Atmosphere's settings have changed since the last bake: a version
        // compare a frame. A value the model refuses is warned of once and the last tables stay.
        void RefreshAir()
        {
            AtmosphereSettings air = Settings.Atmosphere;
            if (air == null)
            {
                _hasAir     = false;
                _airAsset   = null;
                _airVersion = int.MinValue;
                return;
            }
            if (air == _airAsset && air.Version == _airVersion) return;
            _airAsset   = air;
            _airVersion = air.Version;
            try
            {
                _air = AtmosphereModel.Create(Surface, air.ToScattering(Linear));
            }
            catch (System.ArgumentException e)
            {
                if (!_airRefusedWarned)
                    Debug.LogWarning($"[TerrainRoot] The Atmosphere's settings were refused, so the sky keeps its " +
                                     $"last tables: {e.Message}");
                _airRefusedWarned = true;
                return;
            }
            _airRefusedWarned = false;
            _luts ??= new AtmosphereLuts();
            _luts.Bake(_air);
            _hasAir = true;
        }

        static bool Linear => QualitySettings.activeColorSpace == ColorSpace.Linear;

        // The scene's ambient for everything that is not terrain (Docs/Atmosphere_Plan.md, A7): an L2
        // probe built every frame at the camera from the atmosphere's tables, the ambient the terrain's
        // shader gives a surface there, turned to the surface's up, since world Y is up only at a pole.
        // The collider test ball, and M7's vegetation, take it through SampleSH.
        //
        // Only in a scene whose ambient mode is Skybox, the one mode in which Unity draws a probe a
        // script sets: in Trilight and Flat it rebuilds the probe from the scene's colours. So a scene
        // opts in by its ambient mode, and SampleScene, Trilight, keeps its ambient. The camera is the
        // real one, not a frozen LOD's. Nothing allocates.
        void PushAmbientProbe()
        {
            if (!_hasAir || RenderSettings.ambientMode != UnityEngine.Rendering.AmbientMode.Skybox) return;
            Light sun = RenderSettings.sun;
            Camera cam = WorldOriginSystem.ActiveCamera;
            if (sun == null || cam == null) return;

            Vector3 c = cam.transform.position, f = sun.transform.forward;
            double3 p = WorldOriginSystem.WorldOrigin + new double3(c.x, c.y, c.z);
            double3 toSun = -math.normalize(new double3(f.x, f.y, f.z));
            RenderSettings.ambientProbe = _luts.AmbientProbe(_air, p, toSun, AtmosphereLuts.LightColour(sun, Linear));
        }

        // The light there is to see by at the camera, for night vision (NightVisionFeature). Nothing allocates.
        void PushEyeLight()
        {
            Light sun = RenderSettings.sun;
            Camera cam = WorldOriginSystem.ActiveCamera;
            if (!_hasAir || sun == null || cam == null) { NightVisionFeature.Eye = EyeLight.Day; return; }

            Vector3 c = cam.transform.position, f = sun.transform.forward;
            double3 p = WorldOriginSystem.WorldOrigin + new double3(c.x, c.y, c.z);
            double3 toSun = -math.normalize(new double3(f.x, f.y, f.z));
            NightVisionFeature.Eye = EyeLight.At(_air, _luts.SunTable(_air.Air.Height), _luts.AmbientTable, p, toSun);
        }

        // _SonomaSurface: (type, radius, 0, a cylinder's length), the length being where its air's
        // rims are (AtmosphereShell).
        static void PushSurface(in SurfaceDef surface) =>
            Shader.SetGlobalVector(SurfaceId, new Vector4((float)surface.Type, (float)surface.Radius, 0f, (float)surface.Length));

        // The skybox reads the sky's globals in edit mode too, where nothing else pushes them, so the
        // Scene and Game views would show a black sky until play. OnValidate runs when the scene
        // loads in the Editor and whenever this component or its inspector changes; the origin is 0
        // there, so the camera's position is absolute. Settings mid-edit may not validate yet, and
        // the push then waits for the next change.
        //
        // The atmosphere's tables are baked here too, into one pair the Editor shares, so the Scene
        // view has the model's sky before play. A change to the Atmosphere asset itself, which this
        // component's OnValidate does not see, comes through AtmosphereSettings.Validated, and the end
        // of play, whose teardown pushed no air, through playModeStateChanged.
        void OnValidate() => PushEditorSky();

        void PushEditorSky()
        {
            if (Application.isPlaying || Settings == null) return;
            try
            {
                SurfaceDef surface = BuildSurface();
                AtmosphereSettings air = Settings.Atmosphere;
                if (air == null)
                {
                    PushSurface(surface);
                    AtmosphereLuts.PushNone();
                    return;
                }
                // The surface only with the tables it belongs to: refused settings keep both.
                var model = AtmosphereModel.Create(surface, air.ToScattering(Linear));
                PushSurface(surface);
                s_editorLuts ??= new AtmosphereLuts();
                s_editorLuts.Bake(model);
                s_editorLuts.Push();
                AtmosphereLuts.PushModel(model, air.SunDiscParams);
            }
            catch (System.ArgumentException) { }
        }

#if UNITY_EDITOR
        [UnityEditor.InitializeOnLoadMethod]
        static void HookEditorSky()
        {
            AtmosphereSettings.Validated += _ => PushEditorSkies();
            // Tables torn down in edit mode, a test's or a Shutdown's, unbound the sky: put the
            // Editor's back once the caller is done, so a test run does not leave the views black.
            AtmosphereLuts.UnboundInEditMode += ScheduleEditorSkies;
            UnityEditor.EditorApplication.playModeStateChanged += state =>
            {
                if (state == UnityEditor.PlayModeStateChange.EnteredEditMode) PushEditorSkies();
            };
            // The textures are HideAndDontSave, which a domain reload would otherwise leave behind.
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += () =>
            {
                s_editorLuts?.Dispose();
                s_editorLuts = null;
            };
        }

        static bool s_editorSkiesPending;

        // One push however many tables went: delayCall runs after the current call stack, once.
        static void ScheduleEditorSkies()
        {
            if (s_editorSkiesPending) return;
            s_editorSkiesPending = true;
            UnityEditor.EditorApplication.delayCall += () =>
            {
                s_editorSkiesPending = false;
                PushEditorSkies();
            };
        }

        static void PushEditorSkies()
        {
            if (Application.isPlaying) return;
            foreach (var root in FindObjectsByType<TerrainRoot>())
                root.PushEditorSky();
        }
#endif

        // Unused slots are black, which the shader never weights: a vertex's weights are zero
        // there.
        void FillBiomeColors()
        {
            var biomes = Settings.Macro != null ? Settings.Macro.Biomes : null;
            bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            for (int b = 0; b < _biomeColors.Length; b++)
            {
                Color c = biomes != null && b < biomes.Length && biomes[b] != null ? biomes[b].Color : Color.black;
                _biomeColors[b] = linear ? c.linear : c;
            }
        }

        // The ground's textures for this scene's biomes. Settings it cannot draw are an error naming the
        // asset, and the ground keeps its flat colours: they are no reason to have no terrain.
        GroundTextures BuildGround()
        {
            MacroLayerSettings macro = Settings.Macro;
            if (macro == null || macro.Ground == null || macro.Biomes == null || macro.Biomes.Length == 0) return null;
            try
            {
                return new GroundTextures(macro.Ground, macro.Biomes);
            }
            catch (System.ArgumentException e)
            {
                Debug.LogError($"[TerrainRoot] No ground textures: {e.Message}");
                return null;
            }
        }

        // What the scene scatters. As with the ground, settings it cannot use are an error naming the asset,
        // and the ground is bare. Chunks with content are resident ones, or on their way to be, so there
        // is a slot for the budget and a quarter more.
        TerrainScatter BuildScatter()
        {
            ScatterSettings scatter = Settings.Macro != null ? Settings.Macro.Scatter : null;
            if (scatter == null)
            {
                if (Settings.Macro != null && (Settings.Macro.Forest != null || Settings.Macro.Grass != null))
                    Debug.LogError($"[TerrainRoot] No forest and no grass: '{Settings.Macro.name}' has no ScatterSettings, whose jobs place the trees and copy the grass's ground.");
                return null;
            }
            try
            {
                var forest = Settings.Macro.Forest;
                return new TerrainScatter(scatter, Surface, Roots, _params, _lod, Settings.MaxDepth, _macro,
                                          Settings.MaxResidentChunks + Settings.MaxResidentChunks / 4, forest,
                                          forest != null ? System.Array.ConvertAll(Settings.Macro.Biomes, b => b.ToTrees()) : null,
                                          Settings.Macro.Grass, Settings.Macro.Biomes, _scheduler.ColliderMinDepth);
            }
            catch (System.ArgumentException e)
            {
                Debug.LogError($"[TerrainRoot] Nothing scattered: {e.Message}");
                return null;
            }
        }

        // Still air for settings it cannot use, which is an error naming the asset.
        TerrainWind BuildWind()
        {
            WindSettings wind = Settings.Macro != null ? Settings.Macro.Wind : null;
            if (wind == null) return null;
            try { return new TerrainWind(wind); }
            catch (System.ArgumentException e)
            {
                Debug.LogError($"[TerrainRoot] No wind: {e.Message}");
                return null;
            }
        }

        // The rocks, and the trees and grass with them, or null: for tests and tools.
        public TerrainScatter Scatter => _scatter;

        // The classifier's table as SonomaBiomes.hlsl reads it: each biome's climate centre, four slots
        // to a vector, and (count, sharpness, 1 / the temperature scale, 1 / the moisture scale). An
        // unused slot is put a million degrees away rather than tested for in every fragment. Public for
        // the test that holds the shader to Biomes.Classify.
        public static void PushedBiomeTable(in MacroParams p, Vector4[] temperature, Vector4[] moisture, out Vector4 table)
        {
            for (int b = 0; b < Biomes.MaxBiomes; b++)
            {
                bool used = p.Enabled && b < p.BiomeCount;
                temperature[b >> 2][b & 3] = used ? p.BiomeTemperature[b >> 2][b & 3] : 1e6f;
                moisture[b >> 2][b & 3]    = used ? p.BiomeMoisture[b >> 2][b & 3]    : 0f;
            }
            table = p.Enabled ? new Vector4(p.BiomeCount, p.BiomeSharpness, p.InverseTemperatureScale, p.InverseMoistureScale)
                              : Vector4.zero;
        }

        // No MacroLayerSettings means no macro layer: a disabled one-texel map, and the height
        // function returns M4's bits exactly. With one, the build time is reported once; it is
        // a startup hitch, and its size should be known.
        MacroMaps BuildMacro()
        {
            if (Settings.Macro == null) return MacroMaps.Disabled();

            MacroConfig config = Settings.Macro.ToConfig(Settings.SeaLevel);
            var p  = MacroParams.Create(Surface, _params, config);
            var cp = ContinentParams.Create(Surface, p, config);
            var ep = ErosionParams.Create(Surface, _params, p, config);
            int unread = p.UnreadLevels(Settings.MaxDepth);
            if (unread > 0)
                Debug.LogWarning(
                    $"[TerrainRoot] Macro layer '{Settings.Macro.name}' has {p.Layout.LevelCount} levels, " +
                    $"but MaxDepth {Settings.MaxDepth} reads only levels 0-{Settings.MaxDepth}: the top " +
                    $"{unread} are built and never read, and each costs four times the memory and build " +
                    $"time of the one below. Lower LevelCount to {Settings.MaxDepth + 1}. See " +
                    "MacroParams.UnreadLevels.");

            if (cp.Enabled) WarnContinents(p, cp, config.Continents.Value);

            var maps = MacroMaps.Build(Surface, Roots, p, cp, _params, ep);
            Debug.Log($"[TerrainRoot] Macro layer '{Settings.Macro.name}': {p.Layout.LevelCount} levels, " +
                      $"{p.Layout.TexelCount:N0} texels ({maps.Bytes / (1024.0 * 1024.0):F1} MB), " +
                      $"octaves up to {p.MaxOctave(p.Layout.LevelCount - 1)}, built in " +
                      $"{maps.BuildMilliseconds:F1} ms.");
            if (maps.Continents != null)
            {
                ContinentStats st = maps.Continents.Stats;
                Debug.Log($"[TerrainRoot] Continents '{Settings.Macro.Continents.name}': {st.MacroCells} macro and " +
                          $"{st.MicroCells:N0} micro cells, {st.LandCells:N0} land, {st.LandFraction:P1} of the map by area, " +
                          $"in {st.Continents} continents (the largest {st.LargestContinent:P0} of the land) and {st.Islands} islands; " +
                          $"coverage {st.CoverageRadius / 1000.0:F0} km, saturation {st.SaturationRadius:F2} micro spacings " +
                          $"({st.WarpedSaturation:F2} warped); detail octaves from {_params.FirstOctave}; stages A " +
                          $"{st.StageAMilliseconds:F1} ms, B {st.StageBMilliseconds:F1} ms, C {st.StageCMilliseconds:F1} ms.");
            }
            if (maps.Erosion != null)
            {
                // Inside the build time above. Over about a second is decision D4's threshold for
                // caching the maps to disk (Docs/M5_MacroLayer_Plan.md, E4).
                ErosionStats e = maps.Erosion;
                Debug.Log($"[TerrainRoot] Erosion '{Settings.Macro.Erosion.name}': {e.NodeCount:N0} nodes, " +
                          $"{ep.Iterations} iterations, deepest cut {e.MaxCut:F0} m, base height now within " +
                          $"±{e.MaxAbsBaseHeight / 1000.0:F2} km; {e.TotalMilliseconds:F1} ms (graph " +
                          $"{e.GraphMilliseconds:F1}, heights {e.HeightsMilliseconds:F1}, pass {e.PassMilliseconds:F1}, " +
                          $"wetness {e.WriteMilliseconds:F1}, pyramid {e.PyramidMilliseconds:F1}).");
            }
            return maps;
        }

        // K10: the two configurations that build and draw a continent map nothing can carry. A
        // micro cell under four top-level texels across is aliased by the pyramid's band limit; a
        // detail cutoff under four top-level texels drops octaves the macro layer's top level cannot
        // carry either, so that band is drawn by nothing.
        void WarnContinents(in MacroParams p, in ContinentParams cp, in ContinentConfig k)
        {
            double texel = ContinentParams.TopTexelSpacing(_params.S0, p.Layout);
            if (cp.MicroCellTexels(_params.S0, p.Layout) < 4.0)
                Debug.LogWarning(
                    $"[TerrainRoot] Continents '{Settings.Macro.Continents.name}': a micro cell is " +
                    $"{cp.MicroCellTexels(_params.S0, p.Layout):F1} top-level macro texels across, under the four the pyramid's band " +
                    "limit needs, so the coastline aliases. Raise LevelCount or lower MicroCells.");
            if (k.DetailCutoff > 0.0 && k.DetailCutoff < 4.0 * texel)
                Debug.LogWarning(
                    $"[TerrainRoot] Continents '{Settings.Macro.Continents.name}': the detail cutoff, " +
                    $"{k.DetailCutoff / 1000.0:F1} km, is under four top-level macro texels ({4.0 * texel / 1000.0:F1} km), " +
                    "so the octaves between are drawn by neither the detail noise nor the macro layer. Raise " +
                    "DetailCutoff or LevelCount.");
        }

        // The surface this component's topology fields describe. Public for the Editor's macro
        // map export, which needs the surface without entering play mode.
        public SurfaceDef BuildSurface() => Topology switch
        {
            SurfaceType.CubeSphere => SurfaceDef.CubeSphere(Radius, TangentAdjust),
            SurfaceType.Cylinder   => SurfaceDef.Cylinder(Radius, Length, Cols, Rows),
            _                      => SurfaceDef.PlaneGrid(TileSize, Cols, Rows),
        };

        // The sun first: the ambient probe, the grass and the trees' shadows all read it this frame.
        void Update()
        {
            TurnSun(Time.deltaTime);
            RunFrame();
        }

        // The time of day, or null in a world that does not turn: a plane, a cylinder with its light along
        // its axis, a DayLengthMinutes of 0, or no sun. It carries on through a Rebuild.
        public DayCycle Day { get; private set; }
        Light      _sun;
        Quaternion _sunStart;
        float      _dayMinutes;      // the settings' as last taken up, so that one set on Day stays until they change

        // Turns the scene's sun on by this many seconds. Update alone calls it, not RunFrame, so that
        // nothing driving the terrain in edit mode moves a scene's light. Public for a test.
        public void TurnSun(float seconds)
        {
            if (Settings == null) return;
            bool  axial   = Settings.Atmosphere != null && Settings.Atmosphere.AxialLight;
            float minutes = DayCycle.Turns(Topology, axial) ? Settings.DayLengthMinutes : 0f;
            if (!(minutes > 0f) || (Day != null && _sun == null))
            {
                if (Day != null && _sun != null) _sun.transform.rotation = _sunStart;
                Day = null;
                return;
            }
            double period = math.max(minutes * 60.0, DayCycle.MinPeriod);
            if (Day == null)
            {
                _sun = RenderSettings.sun;
                if (_sun == null) return;
                _sunStart = _sun.transform.rotation;
                Day = new DayCycle(Topology, period);
            }
            else if (minutes != _dayMinutes) Day.TrySetPeriod(period);
            _dayMinutes = minutes;

            Day.Advance(seconds);
            _sun.transform.rotation = Day.Sun(_sunStart);
        }

        // After every Update has moved the camera and WorldOriginSystem has moved the world.
        void LateUpdate() => DrawContent();

        // Draws what lies on the terrain, once a frame after RunFrame: what LateUpdate does, public so a
        // test or a tool can drive it in edit mode.
        public void DrawContent() => _scatter?.Draw(WorldOriginSystem.ActiveCamera);

        // One frame of the terrain: what Update does, public so a test can drive it in edit mode.
        public void RunFrame()
        {
            if (_selector == null) return;
            long started = System.Diagnostics.Stopwatch.GetTimestamp();

            // Read the camera once and feed both from it. The shader morphs by a per-vertex
            // distance and the selector splits by a per-node one; they are only guaranteed to
            // describe the same world if they are measured from the same point. While frozen that
            // point is the frozen one, for both.
            Vector3 camera = MeasuredFrom();
            Vector3 view   = LodViewPosition(camera);

            // The previous frame, before this one changes anything.
            _frameLog?.Sample(_selector, _scheduler, Surface,
                              WorldOriginSystem.WorldOrigin + new double3(camera.x, camera.y, camera.z),
                              WorldOriginSystem.ActiveViewClearance, _scatter);

            using (s_PushGlobals.Auto())
            {
                PushShaderGlobals(view);
                PushAmbientProbe();
                PushEyeLight();
            }
            using (s_Select.Auto())      _selector.Run(WorldOriginSystem.WorldOrigin + new double3(view.x, view.y, view.z));
            using (s_Generate.Auto())    _scheduler.Update();

            _updateMs = (float)((System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 /
                                System.Diagnostics.Stopwatch.Frequency);
        }

        // The point this frame measures from, in render space: the camera, or the frozen point.
        Vector3 MeasuredFrom() =>
            _frozen ? FrozenRenderPosition(_frozenView, WorldOriginSystem.WorldOrigin) : ViewPositionRenderSpace();

        // The three parts of Update (M6a, step 1); LodSelector and GenerationScheduler mark their
        // own phases inside the last two. Unity's own sample for this callback encloses all three,
        // so its excess over them is the camera read and the LOD view position.
        static readonly ProfilerMarker s_PushGlobals = new ProfilerMarker("TerrainRoot.PushShaderGlobals");
        static readonly ProfilerMarker s_Select      = new ProfilerMarker("LodSelector.Run");
        static readonly ProfilerMarker s_Generate    = new ProfilerMarker("GenerationScheduler.Update");

        // The camera as the LOD sees it (LodVertical.MapPoint), still in render space. Mapped in
        // double from the absolute position, because the map is defined by altitude above the
        // base surface, and narrowed once; Update then hands the selector this same Vector3 with
        // the origin added back, so the two still measure from one point. The identity returns
        // the camera untouched, so SampleScene's view position is the bits it always was.
        Vector3 LodViewPosition(Vector3 view)
        {
            if (_lod.Vertical.IsIdentity) return view;

            double3 origin = WorldOriginSystem.WorldOrigin;
            double3 flat   = _lod.Vertical.MapPoint(Surface, origin + new double3(view.x, view.y, view.z));
            return (Vector3)(float3)(flat - origin);
        }

        // The camera transform is render space (world - origin), which is also the space
        // chunk transforms and the shader's positionWS are in, so this is what the morph
        // wants unmodified. LOD selection works in absolute world space, because node centres
        // do, so Update adds the origin back before calling Run -- skipping that would
        // collapse the whole tree the first time WorldOriginSystem rebases.
        //
        // The camera is WorldOriginSystem's, not one of TerrainRoot's own: the rebase moves that
        // camera and only that one, so measuring from any other would put selection and the
        // morph a whole RebaseThreshold off after every rebase. A rebase in LateUpdate also
        // carries the view position pushed here along with the world.
        Vector3 ViewPositionRenderSpace()
        {
            var cam = WorldOriginSystem.ActiveCamera;
            return cam != null ? cam.transform.position : Vector3.zero;
        }

        void OnDestroy() => Shutdown();

        // Everything Start or a Rebuild made, gone. OnDestroy calls it; public for a test that
        // builds the terrain in edit mode, where OnDestroy does not run.
        public void Shutdown()
        {
            // First, so its summary lands with the selector's and the rebases'.
            _frameLog?.Finish();
            _frameLog = null;
            Teardown(keepMacro: false);
        }

        // Everything Build made, in the order it has to go. With keepMacro the macro maps stay for
        // the next Build, which then skips their build (Rebuild).
        void Teardown(bool keepMacro)
        {
            if (_scheduler != null && _selector != null)
                _scheduler.ChunkReady -= _selector.OnChunkReady;
            // The rebase event is static and outlives this component.
            _waveGlobals?.Dispose();
            _waveGlobals = null;

            _selector?.Dispose();
            _scheduler?.Dispose();
            _selector  = null;
            _scheduler = null;
            // After both, which let its chunks go, and before the maps, which its jobs read.
            _scatter?.Dispose();
            _scatter = null;
            _wind    = null;
            if (_pool != null) _pool.Released = null;
            // After the scheduler, which completes the in-flight jobs that read the maps.
            // Freed first, they throw in the Editor and are read after free in a build.
            if (!keepMacro)
            {
                _macro?.Dispose();
                _macro = null;
            }
            _pool?.Dispose();
            _pool = null;
            // Its Dispose pushes no air if these were the tables bound, so no shader reads a texture
            // that is gone.
            _luts?.Dispose();
            _luts   = null;
            _hasAir = false;
            NightVisionFeature.Eye = EyeLight.Day;
            _ground?.Dispose();
            _ground = null;
        }
    }
}
