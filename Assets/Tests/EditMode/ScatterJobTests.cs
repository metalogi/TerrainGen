using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using Sonoma.Core.Content;
using Sonoma.Core.CoordinateSpace;
using Sonoma.Core.Generation;
using Sonoma.Core.Quadtree;
using Sonoma.Core.Rendering;
using Sonoma.Core.Surface;
using Sonoma.Systems.Configuration;

namespace Sonoma.Tests
{
    // The scatter's jobs, its place in a real terrain, its shader and its assets (Docs/M7_Content_Plan.md,
    // M7d). Editor-only; ScatterTests holds the pure half.
    public class ScatterJobTests
    {
        internal const int R = 33;

        [TearDown]
        public void TearDown() => ChunkJobRunner.DisposeIndices();

        internal struct Chunk
        {
            public ScatterInstance[] Things; public ScatterCullInstance[] Cull; public ScatterPlaced Placed; public double3 Anchor;
            public ForestTree[] Trees; public ForestTile[] Tiles; public ForestCullTile[] TileCull; public ForestPlaced Planted;
            public GrassGround[] Ground; public float4[] GrassBlocks; public GrassCopied Copied; public double3[] Points; public float3[] Normals;
        }

        internal static Chunk PlaceOn(in SurfaceDef s, RootQuad[] roots, in HeightParams hp, MacroMaps maps, in ScatterLattice lattice,
                             ScatterLayer[] layers, NodeId node, ForestParams forest = default, GrassParams grass = default)
        {
            using var rootQuads = new NativeArray<RootQuad>(roots, Allocator.TempJob);
            int fine = ChunkMeshLayout.SampleCount(R), coarse = ChunkMeshLayout.CoarseCount(R), most = layers.Sum(l => l.Candidates(node.Depth));
            double3 anchor = SurfaceMath.SurfacePoint(s, roots[node.Quad], 0.5 * (node.UMin + node.UMax), 0.5 * (node.VMin + node.VMax));
            using var p  = new NativeArray<double3>(fine, Allocator.TempJob); using var cp = new NativeArray<double3>(coarse, Allocator.TempJob);
            using var n  = new NativeArray<float3>(fine, Allocator.TempJob);  using var cn = new NativeArray<float3>(coarse, Allocator.TempJob);
            using var h  = new NativeArray<float>(fine, Allocator.TempJob);   using var ch = new NativeArray<float>(coarse, Allocator.TempJob);
            using var k  = new NativeArray<uint>(fine, Allocator.TempJob);    using var ck = new NativeArray<uint>(coarse, Allocator.TempJob);
            using var o  = new NativeArray<ushort>(fine, Allocator.TempJob);  using var co = new NativeArray<ushort>(coarse, Allocator.TempJob);
            using var ls = new NativeArray<ScatterLayer>(layers, Allocator.TempJob);
            using var things = new NativeArray<ScatterInstance>(most, Allocator.TempJob);
            using var cull   = new NativeArray<ScatterCullInstance>(most, Allocator.TempJob);
            using var placed = new NativeArray<ScatterPlaced>(1, Allocator.TempJob);
            int room = math.max(forest.Tiles(node.Depth), 1);
            using var trees   = new NativeArray<ForestTree>(room * ForestTile.Trees, Allocator.TempJob);
            using var tiles   = new NativeArray<ForestTile>(room, Allocator.TempJob);
            using var culled  = new NativeArray<ForestCullTile>(room, Allocator.TempJob);
            using var planted = new NativeArray<ForestPlaced>(1, Allocator.TempJob);
            using var ground  = new NativeArray<GrassGround>(grass.Enabled ? R * R : 1, Allocator.TempJob);
            using var blocks  = new NativeArray<float4>(GrassParams.Blocks * GrassParams.Blocks, Allocator.TempJob);
            using var copied  = new NativeArray<GrassCopied>(1, Allocator.TempJob);
            using var shapes  = new NativeArray<SolidShape>(1, Allocator.TempJob); using var solid = new NativeArray<SolidThing>(1, Allocator.TempJob);
            using var solids  = new NativeArray<SolidPlaced>(1, Allocator.TempJob);
            new HeightSampleJob
            {
                Surface = s, Root = roots[node.Quad], Node = node, Params = hp, MaxOctave = hp.MaxOctave(node.Depth), Resolution = R,
                Macro = maps.Params, MacroTexels = maps.Texels, MacroDrainage = maps.Drainage,
                BasePoints = p, BaseNormals = n, Heights = h, Climates = k, Covers = o,
            }.Run(fine);
            new CoarseHeightSampleJob
            {
                Surface = s, Root = roots[node.Quad], Node = node, Params = hp, MaxOctave = hp.MaxOctave(node.Depth - 1), Resolution = R,
                Macro = maps.Params, MacroTexels = maps.Texels, MacroDrainage = maps.Drainage,
                BasePoints = cp, BaseNormals = cn, Heights = ch, Climates = ck, Covers = co,
            }.Run(coarse);
            new ScatterPlaceJob
            {
                Surface = s, Roots = rootQuads, Node = node, Anchor = anchor, Params = hp, Macro = maps.Params, Lattice = lattice,
                Resolution = R, Slot = 77, MacroTexels = maps.Texels, MacroDrainage = maps.Drainage, Layers = ls,
                BasePoints = p, BaseNormals = n, Heights = h, CoarsePoints = cp, CoarseNormals = cn, CoarseHeights = ch,
                Climates = k, Covers = o, Grass = grass, GrassCopy = ground, GrassBlocks = blocks, Copied = copied,
                Instances = things, Cull = cull, Placed = placed,
                Forest = forest, Trees = trees, Tiles = tiles, TileCull = culled, Planted = planted,
                Shapes = shapes, Things = solid, Solids = solids,
            }.Run();
            int count = placed[0].Count;
            return new Chunk { Things = things.ToArray().Take(count).ToArray(), Cull = cull.ToArray().Take(count).ToArray(), Placed = placed[0], Anchor = anchor,
                               Trees = trees.ToArray(), Tiles = tiles.ToArray(), TileCull = culled.ToArray(), Planted = planted[0],
                               Ground = ground.ToArray(), GrassBlocks = blocks.ToArray(), Copied = copied[0], Points = p.ToArray(), Normals = n.ToArray() };
        }

        // The milestone's test: a chunk and its four children carry the same things, each once, on every
        // topology and over eroded ground, for cells smaller and larger than the chunk, with the small ones
        // gathered round the large, three times in four by a root quad's edge or corner. And C4: a child fully
        // morphed has each where its parent has it, so nothing moves when one replaces the other.
        [Test]
        public void TheSameThingsStandWhicheverChunkCarriesThem([Values("EarthStress", "RingworldStress", "TerrariumStress")] string scene)
        {
            var m  = MacroTests.For(scene);
            var hp = MacroTests.SceneParams(m, MacroTests.RoughParams(scene));
            var mp = MacroParams.Create(m.Surface, hp, m.Config);
            var roots = SurfaceMath.BuildRoots(m.Surface);
            using var maps = MacroMaps.Build(m.Surface, roots, mp, ContinentParams.Create(m.Surface, mp, m.Config), hp, default);
            var lattice = ScatterLattice.Create(hp, mp.Cover, m.MaxDepth, ScatterTests.Ground);
            Assert.Greater(lattice.ValleyScale, 0.0);
            var rng     = new Unity.Mathematics.Random(0x5CA7u);
            int things = 0, moved = 0, gathered = 0; double furthest = 0.0;

            for (int k = 0; k < 32; k++)
            {
                int depth = m.MaxDepth - 1 - k % 4, span = 1 << depth;
                double size = hp.S0 / span;
                // One layer of cells twice the chunk, one of cells half of it gathered round that, and one of
                // an eighth gathered round those. Sizes go with the cells, so that company reaches from one
                // chunk to the next and a chain of it further.
                var layers = new[] { size * 2.1, size / 1.9, size / 7.9 }.Select((cell, i) =>
                {
                    var c = ScatterTests.Config(cell); c.Seed = (uint)(k * 3 + i);
                    c.SizeMax = (float)(cell / 3.0); c.SizeMin = c.SizeMax / 4f; c.GroupReach = 6f;
                    // Everywhere, so that dry and icy ground is tried too.
                    var l = ScatterLayer.Create(c, hp.S0, m.MaxDepth, _ => 0.0, hp.Seed, 4, i - 1);
                    l.MinDepth = 0; l.Chance *= 3.0;
                    return l;
                }).ToArray();
                Assert.Greater(layers[2].CellDepth, depth + 1);
                Assert.Less(layers[0].CellDepth, depth);

                int Place() => rng.NextInt(0, 2) * (span - 1);
                var node   = new NodeId(rng.NextInt(0, roots.Length), depth, k % 4 == 1 || k % 4 == 3 ? Place() : rng.NextInt(0, span),
                                                                                  k % 4 == 2 || k % 4 == 3 ? Place() : rng.NextInt(0, span));
                var parent = PlaceOn(m.Surface, roots, hp, maps, lattice, layers, node);
                var left   = parent.Things.ToList();
                for (int c = 0; c < 4; c++)
                {
                    var child = PlaceOn(m.Surface, roots, hp, maps, lattice, layers, node.Child(c));
                    foreach (var t in child.Things)
                    {
                        int at = left.FindIndex(q => q.Bits == t.Bits && q.Size == t.Size);
                        Assert.GreaterOrEqual(at, 0, $"{node}'s child {c} has a thing its parent has not");
                        var q = left[at];
                        left.RemoveAt(at);
                        Assert.AreEqual(q.Climate, t.Climate);
                        furthest = math.max(furthest, math.distance(parent.Anchor + (double3)q.Fine, child.Anchor + (double3)t.Coarse));
                        Assert.Less(math.distance(ScatterPlacement.UnpackNormal(q.FineNormal), ScatterPlacement.UnpackNormal(t.CoarseNormal)), 6e-3f);
                        if (math.distance(t.Fine, t.Coarse) > 1e-4 * size) moved++;
                        things++;
                    }
                }
                Assert.AreEqual(0, left.Count, $"{node} has things none of its children has");

                // And the chain mattered: without it other things stand there.
                var alone = PlaceOn(m.Surface, roots, hp, maps, lattice, layers.Select(l => { l.Around = -1; return l; }).ToArray(), node);
                gathered += parent.Things.Length - alone.Things.Length;
            }
            TestContext.WriteLine($"{scene}: {things} things, {moved} on ground that morphs, {gathered} more for company; furthest between child and parent {furthest * 1000.0:F3} mm");
            Assert.Greater(things, 100); Assert.Greater(moved, things / 4); Assert.Greater(gathered, things / 10);
            // Each is stored in float from its own chunk's anchor, on the base surface kilometres below.
            Assert.Less(furthest, 2e-3, "a fully morphed child stands its things elsewhere than its parent");
        }

        // Each stands on the triangles the chunk draws, and inside the sphere it is culled by.
        [Test]
        public void ThingsStandOnTheDrawnMesh()
        {
            var m  = MacroTests.For("TerrariumStress");
            var hp = MacroTests.SceneParams(m, MacroTests.RoughParams(m.Scene));
            var mp = MacroParams.Create(m.Surface, hp, m.Config);
            var roots = SurfaceMath.BuildRoots(m.Surface);
            using var maps = MacroMaps.Build(m.Surface, roots, mp, ContinentParams.Create(m.Surface, mp, m.Config), hp, default);
            var node  = new NodeId(3, 7, 40, 71);
            var layer = ScatterLayer.Create(ScatterTests.Config(hp.S0 / 128 / 15.9), hp.S0, m.MaxDepth, _ => 0.0, hp.Seed, 4);
            layer.MinDepth = 0; layer.Chance *= 8.0;
            var c    = PlaceOn(m.Surface, roots, hp, maps, ScatterLattice.Create(hp, mp.Cover, m.MaxDepth), new[] { layer }, node);
            var mesh = ChunkJobRunner.Build(m.Surface, roots, hp, node, maps);
            Assert.Greater(c.Things.Length, 50);
            for (int t = 1; t < c.Things.Length; t++) Assert.LessOrEqual(c.Things[t].Size, c.Things[t - 1].Size, "not furthest seen first");
            for (int t = 0; t < c.Things.Length; t++) Assert.AreEqual(c.Things[t].Size, c.Cull[t].Size, "the two arrays were sorted apart");
            for (int t = 0; t < c.Things.Length; t++)
            {
                Assert.Less(OffMesh(mesh, c.Things[t].Fine, false),  2e-3f, "off the drawn surface");
                Assert.Less(OffMesh(mesh, c.Things[t].Coarse, true), 2e-3f, "off the parent's surface");
                Assert.LessOrEqual(math.distance(c.Cull[t].Centre, c.Placed.Centre) + c.Cull[t].Reach, c.Placed.Radius * 1.8f);
                Assert.GreaterOrEqual(c.Cull[t].Reach, math.distance(c.Cull[t].Centre, c.Things[t].Fine));
                Assert.GreaterOrEqual(c.Cull[t].Reach * 1.0001f, math.distance(c.Cull[t].Centre, c.Things[t].Coarse));
            }
        }

        // How far a point is from the grid a chunk draws, or from the one it morphs to, its parent's.
        internal static float OffMesh(in ChunkJobRunner.Built mesh, float3 at, bool coarse)
        {
            var    verts = mesh.Verts;
            float  best  = float.MaxValue;
            float3 V(int i, int j) => coarse ? verts[j * R + i].MorphPosition.xyz : verts[j * R + i].Position;
            int step = coarse ? 2 : 1;
            for (int j = 0; j < R - 1; j += step)
            for (int i = 0; i < R - 1; i += step)
            {
                float3 a = V(i, j), b = V(i + step, j), d = V(i, j + step), e = V(i + step, j + step);
                best = math.min(best, math.min(Off(at, a, e, b), Off(at, a, d, e)));
            }
            return best;
        }

        // How far a point is from a triangle it stands over; huge if it stands over none.
        static float Off(float3 p, float3 a, float3 b, float3 c)
        {
            float3 n = math.normalize(math.cross(b - a, c - a));
            float  d = math.dot(p - a, n);
            float3 q = p - d * n;
            const float Edge = -1e-3f;
            float area = math.dot(math.cross(b - a, c - a), n);
            bool inside = math.dot(math.cross(b - a, q - a), n) > Edge * area && math.dot(math.cross(c - b, q - b), n) > Edge * area
                       && math.dot(math.cross(a - c, q - c), n) > Edge * area;
            return inside ? math.abs(d) : float.MaxValue;
        }

        // -- In a terrain ----------------------------------------------------

        // SampleScene's sphere ten times over, with the terrarium's biomes and the shipped scatter.
        internal sealed class World : IDisposable
        {
            public readonly TerrainRoot Root;
            public readonly Camera      Camera;
            public readonly WorldOriginSystem Origin;
            readonly double3 _origin = WorldOriginSystem.WorldOrigin;
            // The shaders' copies of the origin, which only a rebase pushes: left by a test that moved it, they put
            // the next world's air somewhere else.
            static readonly int[] s_origins = { Shader.PropertyToID("_SonomaWorldOrigin"), Shader.PropertyToID("_SonomaTextureOrigin") };
            readonly Vector4[] _origins = Array.ConvertAll(s_origins, id => Shader.GetGlobalVector(id));
            readonly GameObject _host, _camera, _sun;
            readonly Light _sceneSun = RenderSettings.sun;
            readonly List<UnityEngine.Object> _made = new List<UnityEngine.Object>();
            public readonly double3 Out = math.normalize(new double3(0.3, 1.0, 0.45));

            // Something made for this world, to go with it. Never change an asset itself: the change outlives the test.
            public T Own<T>(T made) where T : UnityEngine.Object { _made.Add(made); return made; }

            // Without a forest, grass or wind unless it is given what to change of one.
            public World(Action<ScatterSettings> change = null, Action<ForestSettings> forest = null, Action<GrassSettings> grass = null, Action<WindSettings> wind = null)
            {
                WorldOriginSystem.WorldOrigin = double3.zero;
                foreach (int id in s_origins) Shader.SetGlobalVector(id, Vector4.zero);
                T Copy<T>(T asset) where T : UnityEngine.Object => Own(UnityEngine.Object.Instantiate(asset));
                var settings = Copy(AssetDatabase.LoadAssetAtPath<TerrainSettings>("Assets/Settings/TerrainSettings.asset"));
                var macro    = Copy(AssetDatabase.LoadAssetAtPath<MacroLayerSettings>("Assets/Settings/TerrariumMacro.asset"));
                macro.Erosion = null; macro.Continents = null; macro.BaseHeightScale = 20f;
                macro.EquatorTemperature = macro.PoleTemperature = 25f; macro.MoistureNoise = 0f;
                if (macro.Scatter != null) macro.Scatter = Copy(macro.Scatter);
                change?.Invoke(macro.Scatter);
                if (forest != null)
                {
                    // Dense, and on low ground too: this world's heights are a few tens of metres either side of 0.
                    macro.EquatorTemperature = macro.PoleTemperature = 12f;
                    macro.Cover = Copy(macro.Cover);
                    macro.Cover.ForestShoreClear = -1000f; macro.Cover.ForestShoreFull = -999f;
                }
                macro.Forest = forest != null ? Copy(AssetDatabase.LoadAssetAtPath<ForestSettings>("Assets/Settings/Forest.asset")) : null;
                forest?.Invoke(macro.Forest);
                macro.Grass = grass != null ? Copy(AssetDatabase.LoadAssetAtPath<GrassSettings>("Assets/Settings/Grass.asset")) : null;
                if (grass != null)
                {
                    macro.Cover = Copy(macro.Cover);
                    macro.Cover.ShoreClear = -1000f; macro.Cover.ShoreFull = -999f;
                }
                grass?.Invoke(macro.Grass);
                macro.Wind = wind != null ? Copy(AssetDatabase.LoadAssetAtPath<WindSettings>("Assets/Settings/Wind.asset")) : null;
                wind?.Invoke(macro.Wind);
                settings.Macro = macro;
                _camera = new GameObject("ScatterTestCamera", typeof(Camera));
                Camera  = _camera.GetComponent<Camera>();
                Camera.nearClipPlane = 0.2f; Camera.farClipPlane = 20000f;
                // Low and ahead of the camera, so that what it sees of a rock is mostly the unlit side. The
                // main light by name: the scene the tests run in has one of its own.
                _sun = new GameObject("ScatterTestSun", typeof(Light));
                var sun = _sun.GetComponent<Light>();
                sun.type = LightType.Directional; sun.intensity = 2f;
                if (_sceneSun != null) _sceneSun.enabled = false;
                RenderSettings.sun = sun;
                double3 ahead = math.normalize(math.cross(Out, new double3(0, 0, 1)));
                _sun.transform.rotation = Quaternion.LookRotation(-(float3)(Out * 0.7 + ahead * 0.7));
                _host  = new GameObject("ScatterTestHost");
                Origin = _host.AddComponent<WorldOriginSystem>();
                Origin.ViewCamera = Camera;
                Origin.MakeActive();
                Root = _host.AddComponent<TerrainRoot>();
                Root.ChunkMaterial = AssetDatabase.LoadAssetAtPath<Material>("Assets/Materials/TerrainBiomes.mat");
                Root.Settings = settings; Root.Topology = SurfaceType.CubeSphere; Root.Radius = 3000.0; Root.FrameLog = FrameLogMode.Off;
                Root.Rebuild(true);
                Stand(0.0);
            }

            // So far along the ground and up from it, looking ahead and so much down.
            public void Stand(double along, double up = 2.0, double down = 0.2)
            {
                double3 east = math.normalize(math.cross(Out, new double3(0, 0, 1)));
                double3 dir  = math.normalize(Out * Root.Radius + east * along);
                double  r    = Root.Radius + Root.HeightAt(dir * Root.Radius) + up;
                Camera.transform.SetPositionAndRotation((float3)(dir * r - WorldOriginSystem.WorldOrigin),
                                                        Quaternion.LookRotation((float3)(east - dir * down), (float3)dir));
            }

            // How far along to stand in the thickest forest, by the cover for 200 m ahead.
            public double Woodland()
            {
                double3 east = math.normalize(math.cross(Out, new double3(0, 0, 1)));
                double Cover(double along) => Root.SiteAt(math.normalize(Out * Root.Radius + east * along) * Root.Radius).Cover.x;
                double best = 0.0, most = -1.0;
                for (double along = 0.0; along < 3000.0; along += 50.0)
                {
                    double sum = 0.0;
                    for (int k = 0; k < 10; k++) sum += Cover(along + 20.0 * k);
                    if (sum > most) { most = sum; best = along; }
                }
                TestContext.WriteLine($"standing {best} m along, where the forest is {most / 10.0:F2}");
                Assert.Greater(most, 3.0, "there is no forest");
                return best;
            }

            public void Settle(bool draw = true)
            {
                var stats = new TerrainStats();
                int quiet = 0;
                for (int i = 0; i < 50000 && quiet < 10; i++)
                {
                    Root.RunFrame();
                    Root.Scatter?.CompletePlacing();
                    Root.GetStats(ref stats);
                    quiet = stats.Resident == stats.Wanted && stats.InFlight == 0 && stats.Queued == 0 ? quiet + 1 : 0;
                }
                Assert.AreEqual(10, quiet, "the terrain never settled");
                if (draw) Root.DrawContent();
            }

            public IEnumerable<TerrainChunk> Chunks => _host.GetComponentsInChildren<TerrainChunk>(true);

            public void Dispose()
            {
                Root.Shutdown();
                RenderSettings.sun = _sceneSun;
                if (_sceneSun != null) _sceneSun.enabled = true;
                UnityEngine.Object.DestroyImmediate(_host);
                UnityEngine.Object.DestroyImmediate(_camera);
                UnityEngine.Object.DestroyImmediate(_sun);
                foreach (var o in _made) UnityEngine.Object.DestroyImmediate(o);
                WorldOriginSystem.WorldOrigin = _origin;
                for (int i = 0; i < s_origins.Length; i++) Shader.SetGlobalVector(s_origins[i], _origins[i]);
            }
        }

        // Rocks come and go with their chunks and move with the origin, and none is left behind.
        [Test]
        public void RocksFollowTheirChunks()
        {
            using var w = new World();
            w.Settle();
            var s = w.Root.Scatter;
            Assert.IsNotNull(s);
            Assert.Greater(s.Drawn, 50, "hardly a rock in view");
            Assert.Greater(s.Resident, s.Drawn);
            Assert.AreEqual(0, s.RefusedChunks);

            var chunks = w.Chunks.ToList();
            int counted = 0;
            foreach (var c in chunks)
            {
                if (c.ContentSlot < 0) continue;
                counted += s.InstancesOf(c).Length;
                Assert.AreEqual(0f, math.distance(s.RenderPosition(c), c.transform.position), "a chunk's rocks are elsewhere than it");
                foreach (var i in s.InstancesOf(c)) Assert.AreEqual(c.ContentSlot, i.Slot);
            }
            Assert.AreEqual(s.Resident, counted);

            // Awake, which registers chunks to be moved, does not run in edit mode (TerrainRootTests).
            foreach (var c in chunks) TerrainChunk.AllChunks.Add(c);
            try { w.Origin.ShiftOrigin(new Vector3(512.5f, -31.25f, 77.75f)); }
            finally { foreach (var c in chunks) TerrainChunk.AllChunks.Remove(c); }
            foreach (var c in chunks)
                if (c.ContentSlot >= 0) Assert.AreEqual(0f, math.distance(s.RenderPosition(c), c.transform.position), "a rebase left the rocks behind");

            // Out to where no layer is carried: every slot and range comes back.
            w.Camera.transform.position = (float3)(w.Out * 60000.0 - WorldOriginSystem.WorldOrigin);
            w.Settle();
            Assert.AreEqual(0, s.Resident); Assert.AreEqual(0, s.BufferUsed); Assert.AreEqual(0, s.Drawn);
            Assert.IsTrue(w.Chunks.All(c => c.ContentSlot < 0), "a chunk kept its slot");
        }

        // The ground rules: a chunk is never held back for its rocks, so with their jobs never landed the
        // terrain settles all the same; and a frame that has warmed up allocates nothing, placing, landing
        // and drawing included.
        [Test]
        public void AWarmFrameAllocatesNothing([Values("rocks", "trees", "needles", "grass")] string what)
        {
            bool trees = what == "trees", grass = what == "grass";
            var pines = AssetDatabase.LoadAssetAtPath<ForestSettings>("Assets/Settings/ForestBoreal.asset");
            Action<ForestSettings> needled = f => { f.Levels = pines.Levels; f.Canopy = pines.Canopy; f.LodDistances = pines.LodDistances; f.NeedleMaterial = pines.NeedleMaterial; f.Bark = pines.Bark; };
            using var w = new World(null, trees ? _ => { } : what == "needles" ? needled : null, grass ? _ => { } : (Action<GrassSettings>)null);
            var stats = new TerrainStats();
            w.Root.RunFrame();
            Action frame = () => { w.Root.RunFrame(); w.Root.DrawContent(); };
            void Walk(int from, Action each)
            {
                for (int i = 0; i < 240; i++) { w.Stand(from + (i < 120 ? i : 240 - i) * 3.0); each(); }
            }
            // The Editor names each chunk, six allocations of it, which no build does.
            var scheduler = (GenerationScheduler)typeof(TerrainRoot).GetField("_scheduler", System.Reflection.BindingFlags.NonPublic
                                                                              | System.Reflection.BindingFlags.Instance).GetValue(w.Root);
            scheduler.NameChunks = false;
            w.Settle();
            // A walk that lands nothing leaves room for every one of its jobs at once. Otherwise the room is what
            // the workers happened to need, 8 of them, and a busy machine needs more in the walk that counts.
            Walk(0, () => w.Root.RunFrame());
            for (int k = 0; k < 3; k++) Walk(0, frame);
            long placed = w.Root.Scatter.PlacedChunks, allocated = 0;
            // Which frame and which half of it, because a failure here has not come twice the same way.
            Action run = () => w.Root.RunFrame(), draw = () => w.Root.DrawContent();
            string where = ""; int at = 0;
            Walk(0, () =>
            {
                int r = GcAllocations.Count(run), d = GcAllocations.Count(draw);
                allocated += r + d; at++;
                if (r + d > 0) where += $" frame {at}: {r} running, {d} drawing;";
            });
            w.Root.GetStats(ref stats);
            TestContext.WriteLine($"{allocated} allocations over 240 frames and {w.Root.Scatter.PlacedChunks - placed} chunks placed");
            Assert.Greater(w.Root.Scatter.PlacedChunks - placed, 50, "too few chunks placed to say anything");
            if (trees) Assert.Greater(w.Root.Scatter.Forest.Drawn, 0, "no trees");
            if (grass) Assert.Greater(w.Root.Scatter.Grass.Groups, 0, "no grass");
            Assert.AreEqual(0, allocated, where);
            Assert.Greater(GcAllocations.Count(() => { var a = new int[64]; a[0] = 1; }), 0, "the counter is blind");
        }

        // No room is a warning and a bare chunk, and settings that cannot be used an error and bare ground.
        [Test]
        public void NoRoomLeavesAChunkBare()
        {
            LogAssertMatch(LogType.Warning, "No room for more things");
            using (var w = new World(s => s.Capacity = 1024))
            {
                w.Settle();
                Assert.Greater(w.Root.Scatter.RefusedChunks, 0);
                Assert.LessOrEqual(w.Root.Scatter.BufferPeak, 1024);
                Assert.Greater(w.Root.Scatter.Drawn, 0);
            }
            LogAssertMatch(LogType.Error, "Nothing scattered.*no material");
            using (var w = new World(s => s.Material = null))
            {
                w.Settle();
                Assert.IsNull(w.Root.Scatter);
            }
        }

        internal static void LogAssertMatch(LogType type, string pattern) =>
            UnityEngine.TestTools.LogAssert.Expect(type, new System.Text.RegularExpressions.Regex(pattern));

        // The culling job against the plain rule, thing by thing: what is drawn, at which level, how far
        // shrunk, and in the half that casts shadows or the half that does not.
        [Test]
        public void TheCullingDrawsWhatItShould()
        {
            const int Slots = 40, PerSlot = 50, N = Slots * PerSlot;
            var rng = new Unity.Mathematics.Random(0xCu);
            using var planes = new NativeArray<float4>(new[] { new float4(1, 0, 0, 0), new float4(0, 1, 0, 400), new float4(0, -1, 0, 400),
                                                               new float4(0, 0, 1, 400), new float4(0, 0, -1, 400), new float4(-1, 0, 0, 1000) }, Allocator.TempJob);
            using var drawn  = new NativeArray<int>(Enumerable.Range(0, Slots).Where(s => s % 5 != 0).ToArray(), Allocator.TempJob);
            using var where  = new NativeArray<float4>(Enumerable.Range(0, Slots).Select(s => new float4(rng.NextFloat3(-1f, 1f) * (s % 2 == 0 ? 60f : 500f), 7f)).ToArray(), Allocator.TempJob);
            using var things = new NativeArray<ScatterCullInstance>(Enumerable.Range(0, N).Select(_ => new ScatterCullInstance
                { Centre = rng.NextFloat3(-40f, 40f), Reach = 3f, Size = rng.NextFloat(0.5f, 2f), LayerVariant = rng.NextInt(0, 2) * 256 + rng.NextInt(0, 2) })
                // Furthest seen first within each slot, as the placing leaves them.
                .Select((c, i) => (c, slot: i / PerSlot)).OrderBy(x => x.slot).ThenByDescending(x => x.c.Size * (x.c.LayerVariant < 256 ? 150f : 400f))
                .Select(x => x.c).ToArray(), Allocator.TempJob);
            using var ranges = new NativeArray<ScatterRange>(Enumerable.Range(0, Slots).Select(s => new ScatterRange
                { Start = s * PerSlot, Count = PerSlot, Radius = 75f }).ToArray(), Allocator.TempJob);
            using var layers = new NativeArray<ScatterCullLayer>(new[] {
                new ScatterCullLayer { DrawPerSize = 150f, LodPerSize = new float3(20f, 60f, float.MaxValue), Lods = 3, FirstGroup = 0 },
                new ScatterCullLayer { DrawPerSize = 400f, LodPerSize = new float3(100f, float.MaxValue, float.MaxValue), Lods = 2, FirstGroup = 6 } }, Allocator.TempJob);
            const int Groups = 10;
            using var picked  = new NativeArray<uint>(N, Allocator.TempJob);
            using var visible = new NativeArray<uint>(N, Allocator.TempJob);
            using var groups  = new NativeArray<ushort>(N, Allocator.TempJob);
            using var args    = new NativeArray<GraphicsBuffer.IndirectDrawIndexedArgs>(2 * Groups, Allocator.TempJob);
            using var total   = new NativeArray<int>(1, Allocator.TempJob);
            float3 eye = new float3(10f, 5f, -5f);
            new ScatterCullJob { Camera = eye, ShadowDistance = 60f, Drawn = drawn.Length, Groups = Groups, Planes = planes, DrawnSlots = drawn, Positions = where,
                                 Ranges = ranges, Instances = things, Layers = layers, Picked = picked, PickedGroup = groups, Visible = visible, Args = args, Total = total }.Run();

            var got = new Dictionary<int, (int Group, float Shrink)>();
            uint next = 0;
            for (int g = 0; g < 2 * Groups; g++)
            {
                Assert.AreEqual(next, args[g].startInstance);
                for (uint k = next; k < next + args[g].instanceCount; k++)
                    got.Add((int)(visible[(int)k] & 0xFFFFF), (g, (visible[(int)k] >> 20) / 4095f));
                next += args[g].instanceCount;
            }
            Assert.AreEqual(total[0], got.Count);

            int behind = 0, shrunk = 0;
            for (int i = 0; i < N; i++)
            {
                int    slot = i / PerSlot, layer = things[i].LayerVariant >> 8, variant = things[i].LayerVariant & 255;
                float3 at   = where[slot].xyz + things[i].Centre;
                float  d    = math.distance(at, eye), limit = layers[layer].DrawPerSize * things[i].Size;
                bool   seen = Enumerable.Range(0, 6).All(p => math.dot(planes[p].xyz, at) + planes[p].w >= -3f), casts = d - 3f < 60f;
                bool   want = slot % 5 != 0 && d < limit && (casts || seen);
                Assert.AreEqual(want, got.TryGetValue(i, out var g), $"thing {i}");
                if (!want) continue;
                float per = d / things[i].Size;
                int   lod = layer == 0 ? per > 60f ? 2 : per > 20f ? 1 : 0 : per > 100f ? 1 : 0;
                Assert.AreEqual((layer == 0 ? variant * 3 : 6 + variant * 2) + lod + (casts ? 0 : Groups), g.Group);
                Assert.AreEqual(math.saturate((limit - d) / (0.15f * limit)), g.Shrink, 3e-4f);
                if (casts && !seen) behind++;
                if (g.Shrink < 1f) shrunk++;
            }
            Assert.Greater(behind, 0, "nothing behind the camera cast a shadow"); Assert.Greater(shrunk, 0); Assert.Greater(got.Count, 100);
        }

        // -- What is drawn ---------------------------------------------------

        // Through the camera: rocks change the picture, those that cast shadows and those that do not both
        // do, and the same view from another origin is the same picture.
        [Test]
        public void TheRocksAreDrawn()
        {
            using var w = new World();
            w.Settle(draw: false);
            var bare = Picture(w, null);
            // Every rock in the half that casts none, then in the half that casts: the same rocks, but for
            // their shadows. No frame passes in between, so the first draws are in the second picture too,
            // and read the second's arguments.
            var far  = Picture(w, 0f);
            var near = Picture(w, 1e6f);
            int differ = 0, rock = 0;
            for (int i = 0; i < far.Length; i++)
            {
                if (Distance(far[i], bare[i])  > 8) rock++;
                if (Distance(far[i], near[i]) > 60) differ++;
            }
            TestContext.WriteLine($"rocks on {rock} pixels of {far.Length}; {differ} differ by which half drew them");
            Assert.Greater(rock, far.Length / 500, "no rocks in the picture");
            Assert.Less(differ, rock / 4, "the two halves draw different rocks");
        }

        // Drawn as though at the end of its range, a rock all but disappears into the ground it lies on,
        // where one that keeps its own colour and shade stands out from it. Seen from above, because on the
        // skyline the ground's colour is no disguise.
        [Test]
        public void ADistantRockIsTheGroundsColour()
        {
            Material material = null;
            try
            {
                using var w = new World(s => s.Material = material = new Material(s.Material));
                w.Stand(0.0, 30.0, 1.1);
                w.Settle(draw: false);
                var bare = Picture(w, null);
                double Stands(float start, float end)
                {
                    material.SetFloat("_SettleStart", start); material.SetFloat("_SettleEnd", end);
                    var with = Picture(w, 0f);
                    double sum = 0.0;
                    for (int i = 0; i < with.Length; i++) sum += Distance(with[i], bare[i]);
                    return sum / with.Length;
                }
                double own = Stands(2f, 3f), settled = Stands(-2f, -1f);
                TestContext.WriteLine($"mean difference from bare ground: {own:F3} with their own colour, {settled:F3} settled");
                Assert.Greater(own, 0.05, "no rocks in the picture");
                Assert.Less(settled, 0.5 * own, "a settled rock stands out from the ground");
            }
            finally { UnityEngine.Object.DestroyImmediate(material); }
        }

        // A rock is the same rock wherever in the buffer it lies. It moves there at every LOD swap, with the
        // chunk that carries it, and a look taken from its index changed with it.
        [Test]
        public void ARockLooksTheSameWhereverItIsKept()
        {
            Material material = null;
            try
            {
                using var w = new World(s =>
                {
                    s.Material = material = new Material(s.Material);
                    material.SetFloat("_Vary", 0.5f);
                    material.SetFloat("_SettleStart", 2f); material.SetFloat("_SettleEnd", 3f);
                });
                const System.Reflection.BindingFlags Private = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
                var scatter   = w.Root.Scatter;
                var allocator = (RangeAllocator)typeof(TerrainScatter).GetField("_allocator", Private).GetValue(scatter);
                HashSet<int> Starts() =>
                    new HashSet<int>(((NativeArray<ScatterRange>)typeof(TerrainScatter).GetField("_ranges", Private).GetValue(scatter))
                                     .ToArray().Where(r => r.Count > 0).Select(r => r.Start));
                // Away, until every range has come back, and here again by the same road.
                void Return(Action between)
                {
                    w.Camera.transform.position = (float3)(w.Out * 60000.0 - WorldOriginSystem.WorldOrigin);
                    w.Settle(draw: false);
                    Assert.AreEqual(0, scatter.Resident);
                    between();
                    w.Stand(0.0);
                    w.Settle(draw: false);
                }
                Return(() => { });
                var bare = Picture(w, null);
                var here = Picture(w, 0f);
                var kept = Starts();
                // Something else at the front of the buffer puts the ranges elsewhere in it.
                Return(() => allocator.Allocate(4));
                var again = Picture(w, 0f);
                int moved = Starts().Count(s => !kept.Contains(s)), rock = 0, differ = 0;
                for (int i = 0; i < here.Length; i++)
                {
                    if (Distance(here[i], bare[i])  > 8) rock++;
                    if (Distance(here[i], again[i]) > 8) differ++;
                }
                TestContext.WriteLine($"{moved} of {kept.Count} ranges moved; rocks on {rock} pixels, of which {differ} changed");
                Assert.Greater(moved, 0, "the rocks lie where they lay, so nothing was tried");
                Assert.Greater(rock, here.Length / 500, "no rocks in the picture");
                Assert.Less(differ, rock / 50, "a rock changes its look with its place in the buffer");
            }
            finally { UnityEngine.Object.DestroyImmediate(material); }
        }

        // shadowDistance puts every rock in one half of the groups or the other; null draws none.
        internal static Color32[] Picture(World w, float? shadowDistance)
        {
            var settings = w.Root.Settings.Macro.Scatter;
            float kept = settings.ShadowDistance;
            var target = new RenderTexture(480, 270, 24);
            var read   = new Texture2D(480, 270, TextureFormat.RGB24, false);
            try
            {
                if (shadowDistance.HasValue)
                {
                    settings.ShadowDistance = shadowDistance.Value;
                    w.Root.DrawContent();
                }
                w.Camera.targetTexture = target;
                w.Camera.Render();
                w.Camera.targetTexture = null;
                RenderTexture.active = target;
                read.ReadPixels(new Rect(0, 0, 480, 270), 0, 0);
                RenderTexture.active = null;
                return read.GetPixels32();
            }
            finally
            {
                settings.ShadowDistance = kept;
                UnityEngine.Object.DestroyImmediate(target); UnityEngine.Object.DestroyImmediate(read);
            }
        }

        internal static int Distance(Color32 a, Color32 b) => math.abs(a.r - b.r) + math.abs(a.g - b.g) + math.abs(a.b - b.b);

        // Every pass stands the rock through the one function, which takes the ground's own morph factor,
        // and every variant compiles without a warning of ours.
        [Test]
        public void TheShaderMorphsWithTheGroundInEveryPass()
        {
            string source = ShaderSource.Load("SonomaScatter.shader"), raw = ShaderSource.Raw("SonomaScatter.shader");
            StringAssert.Contains("SonomaMorphFactorAt(fine, o.up, s.elevation, chunk.w)", raw);
            StringAssert.Contains("float SonomaMorphFactorAt(", source, "SonomaCommon.hlsl is not included");
            StringAssert.DoesNotContain("float SonomaMorphFactorAt(", raw, "a copy of the morph would drift from the ground's");
            Assert.AreEqual(5, System.Text.RegularExpressions.Regex.Matches(raw, @"\bStand\(").Count, "a pass does not stand its rocks");

            var shader = Shader.Find("Sonoma/Scatter");
            var sub    = ShaderUtil.GetShaderData(shader).GetSubshader(0);
            CollectionAssert.AreEqual(new[] { "ForwardLit", "ShadowCaster", "DepthOnly", "DepthNormals" },
                                      Enumerable.Range(0, sub.PassCount).Select(p => sub.GetPass(p).Name).ToArray());
            for (int p = 0; p < sub.PassCount; p++)
            {
                var pass = sub.GetPass(p);
                foreach (string shadows in pass.Name == "ForwardLit" ? new[] { null, "_MAIN_LIGHT_SHADOWS_CASCADE" } : new string[] { null })
                foreach (var stage in new[] { UnityEditor.Rendering.ShaderType.Vertex, UnityEditor.Rendering.ShaderType.Fragment })
                {
                    var info = pass.CompileVariant(stage, shadows == null ? new string[0] : new[] { shadows },
                                                   UnityEditor.Rendering.ShaderCompilerPlatform.D3D, BuildTarget.StandaloneWindows64);
                    foreach (var msg in info.Messages)
                        Assert.IsFalse(msg.severity == UnityEditor.Rendering.ShaderCompilerMessageSeverity.Error || msg.file != null && msg.file.Contains("Sonoma"),
                                       $"{pass.Name} {stage} [{shadows}]: {msg.message} ({msg.file}:{msg.line})");
                    Assert.IsTrue(info.Success, $"{pass.Name} {stage} [{shadows}] did not compile");
                }
            }
        }

        // -- The assets ------------------------------------------------------

        [Test]
        public void TheStressScenesHaveTheirRocks()
        {
            var scatter = AssetDatabase.LoadAssetAtPath<ScatterSettings>("Assets/Settings/Scatter.asset");
            Assert.IsNotNull(scatter);
            foreach (string scene in new[] { "Earth", "SmallPlanet", "Ringworld", "NarrowRing", "Terrarium", "Sandbox" })
                Assert.AreSame(scatter, AssetDatabase.LoadAssetAtPath<MacroLayerSettings>($"Assets/Settings/{scene}Macro.asset").Scatter, scene);
            Assert.IsNull(AssetDatabase.LoadAssetAtPath<TerrainSettings>("Assets/Settings/TerrainSettings.asset").Macro, "SampleScene has a macro layer");

            // Rocks are the colour of the cliffs, and know what the terrain draws as one.
            var ground = AssetDatabase.LoadAssetAtPath<Material>("Assets/Materials/TerrainBiomes.mat");
            Assert.AreEqual(ground.GetColor("_CliffColor"), scatter.Material.GetColor("_RockColor"));
            foreach (string p in new[] { "_SlopeThreshold", "_SlopeBlend" }) Assert.AreEqual(ground.GetFloat(p), scatter.Material.GetFloat(p), p);
            var pipeline = new SerializedObject(AssetDatabase.LoadMainAssetAtPath("Assets/Settings/PC_RPAsset.asset"));
            Assert.AreEqual(pipeline.FindProperty("m_ShadowDistance").floatValue, scatter.ShadowDistance, "rocks stop casting where shadows go on, or cast where there are none");

            foreach (var m in MacroTests.StressMacros)
            {
                var hp   = MacroTests.SceneParams(m, MacroTests.RoughParams(m.Scene));
                var lod  = LodMath.Create(m.Surface, AssetDatabase.LoadAssetAtPath<TerrainSettings>(m.Settings), hp);
                for (int i = 0; i < scatter.Layers.Length; i++)
                {
                    var l     = scatter.Layers[i];
                    var layer = ScatterLayer.Create(l.ToConfig(), hp.S0, m.MaxDepth, lod.SplitDistance, hp.Seed, l.Variants.Length, scatter.AroundOf(i));
                    Assert.AreEqual(i - 1, layer.Around, $"{l.name} gathers round nothing, or not round the next larger");
                    Assert.LessOrEqual(layer.Candidates(layer.MinDepth), 4096, $"{m.Scene}, {l.name}: too many candidates to a chunk");
                    Assert.Greater(layer.MinDepth, 0, $"{m.Scene}, {l.name}: carried by the roots");
                }
            }
        }

        // The levels of a rock are one shape: none reaches far past the finest, and each is a closed
        // surface facing out.
        [Test]
        public void TheRocksAreSound()
        {
            var scatter = AssetDatabase.LoadAssetAtPath<ScatterSettings>("Assets/Settings/Scatter.asset");
            foreach (var layer in scatter.Layers)
            foreach (var variant in layer.Variants)
            {
                int last = int.MaxValue;
                var box  = variant.Lods[0].bounds;
                Assert.AreEqual(0f, box.min.y, 1e-3f); Assert.AreEqual(1f, math.max(box.size.x, box.size.z), 1e-3f);
                foreach (var mesh in variant.Lods)
                {
                    var v = mesh.vertices; var t = mesh.triangles; var n = mesh.normals;
                    Assert.Less(t.Length, last); last = t.Length;
                    var grown = box; grown.Expand(0.12f);
                    var edges = new HashSet<(int, int)>();
                    float volume = 0f;
                    for (int i = 0; i < t.Length; i += 3)
                    {
                        float3 a = v[t[i]], b = v[t[i + 1]], c = v[t[i + 2]];
                        volume += math.dot(a, math.cross(b, c)) / 6f;
                        for (int e = 0; e < 3; e++) Assert.IsTrue(edges.Add((t[i + e], t[i + (e + 1) % 3])), $"{mesh.name}: an edge twice the same way");
                    }
                    Assert.IsTrue(edges.All(e => edges.Contains((e.Item2, e.Item1))), $"{mesh.name} has a hole");
                    Assert.Greater(volume, 0.1f, $"{mesh.name} is inside out");
                    for (int i = 0; i < v.Length; i++)
                    {
                        Assert.IsTrue(grown.Contains(v[i]), $"{mesh.name} reaches past its finest level");
                        Assert.AreEqual(1f, n[i].magnitude, 1e-3f);
                    }
                }
            }
        }
    }
}
