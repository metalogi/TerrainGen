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
