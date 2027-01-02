using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using Sonoma.Core.CoordinateSpace;
using Sonoma.Core.Quadtree;
using Sonoma.Core.Rendering;
using Sonoma.Core.Surface;
using Sonoma.Systems.Configuration;

namespace Sonoma.Tests
{
    // The debug overlay's two controls that rebuild or hold the whole terrain (M6b, steps 3 and 5),
    // on a real TerrainRoot built from SampleScene's settings in edit mode.
    //
    // Editor-only: it loads the settings through AssetDatabase, and runs the real jobs, meshes and
    // GameObjects. The terrain is built by Rebuild and torn down by Shutdown, because Start and
    // OnDestroy do not run for a component added outside play mode; the camera is made the one the
    // terrain measures from through a WorldOriginSystem made active by hand, for the same reason.
    public class TerrainRootTests
    {
        static readonly int OriginGlobal = Shader.PropertyToID("_SonomaWorldOrigin");
        static readonly int ViewGlobal   = Shader.PropertyToID(WorldOriginSystem.ViewPositionGlobal);

        double3           _savedOrigin;
        Vector4           _savedOriginGlobal, _savedViewGlobal;
        GameObject        _host, _cameraObject;
        TerrainRoot       _root;
        WorldOriginSystem _origin;
        int               _chunksBefore;

        [SetUp]
        public void SetUp()
        {
            _savedOrigin       = WorldOriginSystem.WorldOrigin;
            _savedOriginGlobal = Shader.GetGlobalVector(OriginGlobal);
            _savedViewGlobal   = Shader.GetGlobalVector(ViewGlobal);
            WorldOriginSystem.WorldOrigin = double3.zero;
            _chunksBefore = CountChunkObjects();

            _cameraObject = new GameObject("TerrainRootTestCamera", typeof(Camera));
            // 60 m over the base surface: a tree a few depths deep, which settles in a few hundred chunks.
            _cameraObject.transform.position = new Vector3(0f, 360f, 0f);

            _host   = new GameObject("TerrainRootTestHost");
            _origin = _host.AddComponent<WorldOriginSystem>();
            _origin.ViewCamera = _cameraObject.GetComponent<Camera>();
            _origin.MakeActive();

            _root = _host.AddComponent<TerrainRoot>();
            _root.Settings  = AssetDatabase.LoadAssetAtPath<TerrainSettings>("Assets/Settings/TerrainSettings.asset");
            _root.Topology  = SurfaceType.CubeSphere;
            _root.Radius    = 300.0;
            _root.FrameLog  = FrameLogMode.Off;
            Assert.IsNotNull(_root.Settings, "SampleScene's TerrainSettings asset");
        }

        [TearDown]
        public void TearDown()
        {
            _root?.Shutdown();
            if (_host != null) Object.DestroyImmediate(_host);
            if (_cameraObject != null) Object.DestroyImmediate(_cameraObject);
            WorldOriginSystem.WorldOrigin = _savedOrigin;
            Shader.SetGlobalVector(OriginGlobal, _savedOriginGlobal);
            Shader.SetGlobalVector(ViewGlobal,   _savedViewGlobal);
        }

        static int CountChunkObjects() =>
            Object.FindObjectsByType<TerrainChunk>(FindObjectsInactive.Include, FindObjectsSortMode.None).Length;

        // Frames until every wanted node is resident and nothing is in flight or queued, for a while.
        void Settle(int quietFrames = 20, int maxFrames = 50000)
        {
            var stats = new TerrainStats();
            int quiet = 0;
            for (int i = 0; i < maxFrames && quiet < quietFrames; i++)
            {
                _root.RunFrame();
                _root.GetStats(ref stats);
                quiet = stats.Resident == stats.Wanted && stats.InFlight == 0 && stats.Queued == 0 ? quiet + 1 : 0;
            }
            Assert.AreEqual(quietFrames, quiet, "the terrain never settled");
        }

        List<NodeId> Wanted() =>
            _root.WantedNodes().OrderBy(n => n.Quad).ThenBy(n => n.Depth).ThenBy(n => n.X).ThenBy(n => n.Y).ToList();

        // The scene's ambient probe (Docs/Atmosphere_Plan.md, A7): in a scene whose ambient mode is
        // Skybox a frame sets it at the camera from the atmosphere's tables, the ambient the terrain's
        // shader gives a surface there for every normal, turned to the surface's up, in the main light's
        // colour. AtmosphereLutTests holds the probe's arithmetic to the tables; this holds the frame to
        // the probe, coefficient for coefficient.
        [Test]
        public void AFrameSetsTheSceneAmbientAtTheCamera()
        {
            var sunObject = new GameObject("TerrainRootTestSun", typeof(Light));
            var sun = sunObject.GetComponent<Light>();
            sun.type      = LightType.Directional;
            sun.color     = new Color(1f, 0.9f, 0.8f);
            sun.intensity = 1.5f;
            sun.useColorTemperature = false;
            sunObject.transform.rotation = Quaternion.LookRotation(-new Vector3(0.6f, 0.5f, 0.2f).normalized);
            // A camera off every axis, so the probe's up is no basis vector.
            _cameraObject.transform.position = new Vector3(120f, 300f, -170f);

            var modeBefore  = RenderSettings.ambientMode;
            var probeBefore = RenderSettings.ambientProbe;
            var luts        = new AtmosphereLuts();
            try
            {
                RenderSettings.sun         = sun;
                RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Skybox;
                _root.Rebuild(true);
                _root.RunFrame();
                var got = RenderSettings.ambientProbe;

                bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
                var model = AtmosphereModel.Create(SurfaceDef.CubeSphere(_root.Radius), _root.Settings.Atmosphere.ToScattering(linear));
                luts.Bake(model);
                Vector3 c = _cameraObject.transform.position, f = sunObject.transform.forward;
                var want = luts.AmbientProbe(model, new double3(c.x, c.y, c.z), -math.normalize(new double3(f.x, f.y, f.z)),
                                             AtmosphereLuts.LightColour(sun, linear));
                for (int ch = 0; ch < 3; ch++)
                for (int k = 0; k < 9; k++)
                    Assert.AreEqual(want[ch, k], got[ch, k], 1e-6f, $"coefficient [{ch}, {k}]");

                // Turned to the camera's up: L1 lies along it, so the probe is brightest towards the sky
                // or the ground, and no world axis.
                var l1 = new Vector3(got[2, 3], got[2, 1], got[2, 2]);
                Assert.Greater(Mathf.Abs(Vector3.Dot(l1.normalized, c.normalized)), 0.9999f, "L1 is not along the camera's up");
                Assert.Greater(got[2, 0], 0f, "the ambient is black");

                // A settled frame, the probe included, allocates nothing.
                Settle();
                System.Action frames = () => { for (int i = 0; i < 20; i++) _root.RunFrame(); };
                int allocations = GcAllocations.Count(frames);
                Assert.AreEqual(0, allocations, $"20 settled frames setting the ambient probe made {allocations} allocations");
            }
            finally
            {
                luts.Dispose();
                RenderSettings.ambientMode  = modeBefore;
                RenderSettings.ambientProbe = probeBefore;
                RenderSettings.sun          = null;
                Object.DestroyImmediate(sunObject);
            }
        }

        // The scene's sun turned through the day, and only by TurnSun: a period set on Day lasts until the
        // settings' own changes, and a day length of 0 puts the sun back. SampleScene keeps its still sun,
        // the terrarium has none to turn, and the other worlds take an hour.
        [Test]
        public void TheSunTurnsWithTheDay()
        {
            var sunObject = new GameObject("TerrainRootTestSun", typeof(Light));
            var sun       = sunObject.GetComponent<Light>();
            sun.type = LightType.Directional;
            var start = Quaternion.Euler(50f, -30f, 0f);
            sunObject.transform.rotation = start;
            var settings  = Object.Instantiate(_root.Settings);
            var before    = RenderSettings.sun;
            try
            {
                RenderSettings.sun = sun;
                _root.TurnSun(100f);
                Assert.IsNull(_root.Day, "SampleScene's sun turns");

                settings.DayLengthMinutes = 60f;
                _root.Settings = settings;
                _root.TurnSun(0f);
                Assert.Less(Quaternion.Angle(start, sunObject.transform.rotation), 0.05f, "12:00 am is not the scene's sun");
                _root.TurnSun(900f);
                Assert.Less(Quaternion.Angle(Quaternion.Euler(0f, 90f, 0f) * start, sunObject.transform.rotation), 0.05f, "a quarter day on");

                _root.Day.TrySetPeriod(1800.0);
                _root.TurnSun(0f);
                Assert.AreEqual(1800.0, _root.Day.Period, "the settings took back a period set on the day");
                settings.DayLengthMinutes = 120f;
                _root.TurnSun(0f);
                Assert.AreEqual(7200.0, _root.Day.Period);
                Assert.AreEqual(0.25, _root.Day.Phase, 1e-9);

                int allocations = GcAllocations.Count(() => { for (int i = 0; i < 20; i++) _root.TurnSun(0.02f); });
                Assert.AreEqual(0, allocations);

                settings.DayLengthMinutes = 0f;
                _root.TurnSun(1f);
                Assert.IsNull(_root.Day);
                Assert.Less(Quaternion.Angle(start, sunObject.transform.rotation), 0.05f, "the sun was not put back");

                foreach (string world in new[] { "Earth", "SmallPlanet", "Ringworld", "NarrowRing", "Terrarium" })
                {
                    var s = AssetDatabase.LoadAssetAtPath<TerrainSettings>($"Assets/Settings/{world}TerrainSettings.asset");
                    var type = world == "Earth" || world == "SmallPlanet" ? SurfaceType.CubeSphere : SurfaceType.Cylinder;
                    Assert.AreEqual(world != "Terrarium", DayCycle.Turns(type, s.Atmosphere.AxialLight), world);
                    Assert.Greater(s.DayLengthMinutes, 0f, world);
                }
            }
            finally
            {
                RenderSettings.sun = before;
                Object.DestroyImmediate(sunObject);
                Object.DestroyImmediate(settings);
            }
        }

        // The Atmosphere field cleared during play and set back draws the air again on the next frame:
        // a Version is per asset, so the same asset at the same count must still rebake.
        [Test]
        public void AnAtmosphereSetBackAfterNoneIsDrawnAgain()
        {
            var settings = Object.Instantiate(_root.Settings);
            int shape    = Shader.PropertyToID("_SonomaAirShape");
            try
            {
                _root.Settings = settings;
                var air = settings.Atmosphere;
                Assert.IsNotNull(air, "SampleScene's settings have an atmosphere");
                _root.Rebuild(true);
                _root.RunFrame();
                Assert.Greater(Shader.GetGlobalVector(shape).x, 0f, "the air's height is pushed");

                settings.Atmosphere = null;
                _root.RunFrame();
                Assert.AreEqual(0f, Shader.GetGlobalVector(shape).x, "no atmosphere, no air");

                settings.Atmosphere = air;
                _root.RunFrame();
                Assert.AreEqual(air.Height, Shader.GetGlobalVector(shape).x, 1e-3f, "the atmosphere set back is drawn again");
            }
            finally
            {
                _root.Shutdown();
                Object.DestroyImmediate(settings);
            }
        }

        // A rebuild, keeping the macro maps or not, converges on the tree the first build did, and
        // tearing it down leaves no chunk behind.
        [Test]
        public void RebuildConvergesToTheSameTree()
        {
            _root.Rebuild(true);
            Assert.IsTrue(_root.IsBuilt);
            Settle();
            var first = Wanted();
            Assert.Greater(first.Count, 6, "the tree never subdivided, so the comparison shows little");

            _root.Rebuild(false);
            Settle();
            CollectionAssert.AreEqual(first, Wanted(), "after a rebuild keeping the macro maps");

            _root.Rebuild(true);
            Settle();
            CollectionAssert.AreEqual(first, Wanted(), "after a rebuild of everything");

            _root.Shutdown();
            Assert.IsFalse(_root.IsBuilt);
            Assert.AreEqual(_chunksBefore, CountChunkObjects(), "chunks were left behind");
        }

        // A rebuild that keeps the macro maps after the surface has changed builds them again: maps
        // laid out for a cube sphere's six quads, kept for a 4 x 2 cylinder, would be read past
        // their end by the sample jobs and by HeightAt. SampleScene has no macro layer, so the test
        // gives a copy of its settings a plain one: no biomes, continents or erosion, 5 m of base
        // height.
        [Test]
        public void KeptMacroMapsFollowAChangedSurface()
        {
            var settings = Object.Instantiate(_root.Settings);
            var macro    = ScriptableObject.CreateInstance<MacroLayerSettings>();
            try
            {
                macro.BaseHeightScale = 5f;
                settings.Macro = macro;
                _root.Settings = settings;

                _root.Rebuild(true);
                Settle();

                _root.Topology = SurfaceType.Cylinder;
                _root.Length   = 942.0;
                _root.Cols     = 4;
                _root.Rows     = 2;
                _cameraObject.transform.position = new Vector3(0f, -240f, 471f);   // 60 m in from the wall, mid-length
                _root.Rebuild(false);
                Settle();

                SurfaceDef surface = _root.BuildSurface();
                RootQuad[] roots   = SurfaceMath.BuildRoots(surface);
                Assert.AreEqual(8, roots.Length);
                double3 last = SurfaceMath.SurfacePoint(surface, roots[roots.Length - 1], 0.5, 0.5);
                Assert.DoesNotThrow(() => _root.HeightAt(last), "HeightAt read the cube sphere's maps");
            }
            finally
            {
                _root.Shutdown();
                Object.DestroyImmediate(settings);
                Object.DestroyImmediate(macro);
            }
        }

        // Collision on a settled terrain, standing on the ground (M6c). Two metres over SampleScene's
        // ground, off every axis so the NavMesh's frame is turned:
        // - every drawn chunk at a collider depth collides, and the overlay's count is theirs;
        // - a ray down the surface's up from the camera lands on the ground HeightAt gives;
        // - a rebuild while bakes are in flight leaves none behind and collides again once settled;
        // - a NavMesh built from the hook's sources reaches the ground under the camera.
        [Test]
        public void CollidersAndTheNavMeshCoverTheGroundUnderTheCamera()
        {
            _root.Rebuild(true);
            var dir = math.normalize(new double3(1.0, 1.5, 0.4));
            double3 basePoint = dir * _root.Radius;
            double  groundR   = _root.Radius + _root.HeightAt(basePoint);
            var camera = (Vector3)(float3)(dir * (groundR + 2.0));
            _cameraObject.transform.position = camera;
            Settle();

            var stats = new TerrainStats();
            _root.GetStats(ref stats);
            int minDepth = _root.Settings.MaxDepth - _root.Settings.ColliderDepths + 1;
            Assert.AreEqual(minDepth, stats.ColliderMinDepth);
            var wanted = new int[stats.MaxDepth + 1]; var resident = new int[stats.MaxDepth + 1]; var visible = new int[stats.MaxDepth + 1];
            _root.CountByDepth(wanted, resident, visible);
            int drawnAtColliderDepths = 0;
            for (int d = minDepth; d <= stats.MaxDepth; d++) drawnAtColliderDepths += visible[d];
            Assert.Greater(visible[stats.MaxDepth], 0, "the tree never reached MaxDepth under a camera on the ground");
            Assert.AreEqual(drawnAtColliderDepths, stats.Colliders, "drawn chunks at the collider depths and colliders differ");
            Assert.AreEqual(0, stats.Baking);

            // No sync and no step first: the project runs neither by itself, so a collider has to be
            // where its chunk is as soon as the selector shows it.
            var down = -(Vector3)(float3)dir;
            Assert.IsTrue(Physics.Raycast(camera, down, out var hit, 10f), "a ray down from the camera hit no ground");
            double hitR = math.length((double3)(float3)hit.point);
            Assert.AreEqual(groundR, hitR, 0.02, "the collider is not where the ground is");

            // A rebuild with bakes in flight: move off along the ground until some are.
            var across = (Vector3)(float3)math.normalize(math.cross(dir, new double3(0, 0, 1)));
            for (int i = 0; i < 200 && stats.Baking == 0; i++)
            {
                _cameraObject.transform.position = camera + across * (0.5f * i);
                _root.RunFrame();
                _root.GetStats(ref stats);
            }
            Assert.Greater(stats.Baking, 0, "no bake was ever in flight to rebuild over");
            _root.Rebuild(false);
            _root.GetStats(ref stats);
            Assert.AreEqual(0, stats.Baking, "the rebuild kept a bake");
            _cameraObject.transform.position = camera;
            Settle();
            _root.GetStats(ref stats);
            Assert.Greater(stats.Colliders, 0);

            var nav = _host.AddComponent<Sonoma.Core.Navigation.TerrainNavMesh>();
            nav.Terrain = _root;
            nav.Target  = _cameraObject.transform;
            nav.Extent  = 8f;
            nav.HeightExtent = 8f;
            Assert.IsTrue(nav.Tick(0f, synchronous: true), "the NavMesh did not build");
            Assert.Greater(nav.SourceCount, 0, "the hook gave no sources");
            Assert.IsNotNull(nav.Data);
            Assert.Less(Quaternion.Angle(nav.Data.rotation, Quaternion.FromToRotation(Vector3.up, -down)), 1e-2f,
                        "the NavMesh is not turned to the surface's up");
            Assert.IsTrue(UnityEngine.AI.NavMesh.SamplePosition(hit.point, out var navHit, 1f, UnityEngine.AI.NavMesh.AllAreas),
                          "no NavMesh within a metre of the ground under the camera");
            Assert.Less(Vector3.Distance(navHit.position, hit.point), 0.5f);
            Assert.IsFalse(nav.Tick(10f, synchronous: true), "it rebuilt with nothing changed");

            // A rebase moves the NavMesh with the ground it was built on, and the colliders at once:
            // a ray cast straight after it, with no fixed step and no hand-made sync between, lands
            // on the ground where the world moved it. Auto Sync Transforms is off in this project, so
            // without the rebase's own sync PhysX still holds the chunks a whole shift away.
            //
            // The chunks are registered with TerrainChunk.AllChunks by hand for the rebase, as
            // WorldOriginTests does: Awake, which registers them, does not run for a component added
            // outside play mode, so unregistered the rebase would move none of them.
            var shift  = new Vector3(3.5f, -2.25f, 1.75f);
            var chunks = _host.GetComponentsInChildren<TerrainChunk>(true);
            foreach (var chunk in chunks) TerrainChunk.AllChunks.Add(chunk);
            Vector3 moved;
            RaycastHit movedRay;
            bool got;
            try
            {
                _origin.ShiftOrigin(shift);
                moved = hit.point - shift;
                got   = Physics.Raycast(camera - shift, down, out movedRay, 10f);
            }
            finally
            {
                foreach (var chunk in chunks) TerrainChunk.AllChunks.Remove(chunk);
            }
            Assert.IsTrue(got, "straight after a rebase a ray down hit no ground");
            Assert.Less(Vector3.Distance(movedRay.point, moved), 0.02f,
                        "straight after a rebase the collider is where the ground was, not where it is");
            Assert.IsTrue(UnityEngine.AI.NavMesh.SamplePosition(moved, out var movedHit, 1f, UnityEngine.AI.NavMesh.AllAreas),
                          "after a rebase there is no NavMesh at the ground the world moved");
            Assert.Less(Vector3.Distance(movedHit.position - navHit.position, -shift), 1e-3f,
                        "the NavMesh did not move with the world");

            Object.DestroyImmediate(nav);
            Assert.IsFalse(UnityEngine.AI.NavMesh.SamplePosition(hit.point, out _, 1f, UnityEngine.AI.NavMesh.AllAreas),
                           "the NavMesh outlived its component");
        }

        // Frozen, the tree stays as it was while the camera flies away and the origin rebases, and
        // the view position the morph measures from names the frozen point. Thawed, it follows the
        // camera again, which is what shows the freeze was holding it.
        [Test]
        public void FreezeHoldsTheTreeWhileTheCameraMoves()
        {
            _root.Rebuild(true);
            Settle();
            var before = Wanted();

            _root.FreezeLod = true;
            double3 frozen = _root.FrozenViewPoint;
            _cameraObject.transform.position = new Vector3(0f, -900f, 0f);   // the other side, 600 m up
            for (int i = 0; i < 30; i++)
            {
                if (i % 10 == 5) _origin.ShiftOrigin(new Vector3(40f, -25f, 10f));
                _root.RunFrame();
                Vector4 view = Shader.GetGlobalVector(ViewGlobal);
                double3 absolute = WorldOriginSystem.WorldOrigin + new double3(view.x, view.y, view.z);
                Assert.Less(math.distance(absolute, frozen), 1e-3, $"frame {i}: the morph measures from somewhere else");
            }
            CollectionAssert.AreEqual(before, Wanted(), "the frozen tree changed");

            _root.FreezeLod = false;
            Settle();
            CollectionAssert.AreNotEqual(before, Wanted(), "the thawed tree did not follow the camera");
        }
    }
}
