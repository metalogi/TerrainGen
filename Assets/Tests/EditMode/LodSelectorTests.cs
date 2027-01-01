using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.TestTools;
using Sonoma.Core.Generation;
using Sonoma.Core.Quadtree;
using Sonoma.Core.Rendering;
using Sonoma.Core.Surface;

namespace Sonoma.Tests
{
    // The selector's policy properties, driven through the real generation pipeline rather
    // than a stand-in: chunks really are built by the Burst jobs and really are uploaded, so
    // these also exercise the async arrival order that the atomic swap exists to survive.
    //
    // Editor-only -- unlike LodMathTests, this needs Mesh, GameObject and the job system, so
    // it cannot run in the out-of-Editor harness.
    public class LodSelectorTests
    {
        // Small on purpose: a 1000 m plane tile at resolution 5 and depth 3 is 85 nodes and
        // a few thousand vertices, which the whole suite can afford to build for real.
        const double TileSize    = 1000.0;
        const int    Resolution  = 5;
        const int    MaxDepth    = 3;
        // A plane grid has no node size spread, so SplitFactor 2 stays inside
        // LodMath.MaxMorphStartFraction here even though a cube sphere would refuse it.
        const float  SplitFactor = 2f;

        SurfaceDef          _surface;
        RootQuad[]          _roots;
        GameObject          _host;
        ChunkPool           _pool;
        GenerationScheduler _scheduler;
        LodSelector         _selector;
        LodMath             _lod;
        double3             _camera;
        Material            _oceanMaterial, _terrainMaterial;

        // maxInFlightJobs is 1 only for the queue-ordering test, which needs results to arrive
        // in the order they were popped. Above 1 the scheduler holds several jobs at once and
        // CollectResults walks a Dictionary, so arrival order stops meaning anything.
        //
        // morphStart is overridden only by the relief-report test, to leave no room for terrain.
        //
        // ocean, when enabled, gives the scheduler a sea and the pool a material to draw it with,
        // for the kind-count test.
        //
        // cols lays tiles in a row along +x, for the reference comparison's jumps; one otherwise.
        //
        // colliderMinDepth gives chunks at that depth and deeper colliders (M6c); none by default.
        void Build(int maxResidentChunks, int maxInFlightJobs = 16, float morphStart = 0.12f,
                   OceanParams ocean = default, int cols = 1, int colliderMinDepth = int.MaxValue)
        {
            _surface = SurfaceDef.PlaneGrid(TileSize, cols, 1);
            _roots   = SurfaceMath.BuildRoots(_surface);

            var p   = HeightParams.Create(_surface, Resolution, 0.0, 8, 20f, 0.5f, 2f, 42u);

            // MorphStartFraction 0.12, not the 0.15 ceiling this configuration allows and not
            // the 0.14 it used to carry. At SplitFactor 2 and hysteresis 1.2 on a plane, the
            // allowance LodMath.MaxHalfRelief leaves for terrain is (0.3 - 2*frac) of the node
            // size, so 0.14 leaves 0.0200 -- against a measured worst half-relief of 0.0224 at
            // depth 3, which had every run of this fixture printing the roughness warning.
            // 0.12 leaves 0.0600, or 2.7x the terrain that actually generates.
            //
            // Safe to change without re-deriving the preload geometry below: MorphStartFraction
            // feeds only MorphRange and MaxHalfRelief. Selection is SplitFactor, NominalSize,
            // Hysteresis and PreloadFactor, none of which move.
            _lod = LodMath.Create(_surface, p, SplitFactor, morphStart, 1.2f, 1.5f, MaxDepth);

            _host      = new GameObject("LodSelectorTestHost");
            // With a sea, two distinct materials, so a chunk given the wrong one, or the right ones
            // in the wrong order, is told apart. Without, the terrain's stays null, as before.
            if (ocean.Enabled)
            {
                _oceanMaterial   = new Material(Shader.Find("Sonoma/Ocean")) { name = "Water" };
                _terrainMaterial = new Material(_oceanMaterial) { name = "Ground" };
            }
            _pool      = new ChunkPool(_host.transform, _terrainMaterial, Resolution, _oceanMaterial,
                                       colliders: colliderMinDepth != int.MaxValue);
            _scheduler = new GenerationScheduler(_surface, _roots, p, _pool, true, 1f, 0f, maxInFlightJobs, 100f,
                                                 null, ocean, colliderMinDepth);
            _selector  = new LodSelector(_surface, _roots, _lod, _scheduler, _pool, maxResidentChunks);
            _scheduler.ChunkReady += _selector.OnChunkReady;

            // Above the middle of the tile, close enough that the tree descends to MaxDepth
            // everywhere: every node is then a wanted leaf or a split parent.
            _camera = new double3(TileSize * 0.5, 100.0, TileSize * 0.5);
        }

        [TearDown]
        public void TearDown()
        {
            if (_scheduler != null && _selector != null) _scheduler.ChunkReady -= _selector.OnChunkReady;
            _selector?.Dispose();
            _scheduler?.Dispose();
            _pool?.Dispose();
            if (_host != null) UnityEngine.Object.DestroyImmediate(_host);
            if (_oceanMaterial != null) UnityEngine.Object.DestroyImmediate(_oceanMaterial);
            if (_terrainMaterial != null) UnityEngine.Object.DestroyImmediate(_terrainMaterial);

            _selector = null; _scheduler = null; _pool = null; _host = null;
            _oceanMaterial = null; _terrainMaterial = null;
        }

        // The debug overlay's table by depth (M6b, step 1) against the selector's own accessors, part
        // way through a fill, so some nodes are wanted and not resident and some resident and
        // hidden; and the count allocates nothing.
        [Test]
        public void CountByDepthMatchesTheNodes()
        {
            Build(maxResidentChunks: 0);
            for (int i = 0; i < 6; i++) Frame();

            var wanted   = new int[NodeId.MaxAddressableDepth + 1];
            var resident = new int[wanted.Length];
            var visible  = new int[wanted.Length];
            _selector.CountByDepth(wanted, resident, visible);
            int allocations = GcAllocations.Count(() => _selector.CountByDepth(wanted, resident, visible));

            var w = new int[wanted.Length]; var r = new int[wanted.Length]; var v = new int[wanted.Length];
            foreach (var node in _selector.WantedNodes())
            {
                w[node.Depth]++;
                if (_selector.IsResident(node)) r[node.Depth]++;
                if (_selector.IsVisible(node))  v[node.Depth]++;
            }
            CollectionAssert.AreEqual(w, wanted,   "wanted by depth");
            CollectionAssert.AreEqual(r, resident, "resident by depth");
            CollectionAssert.AreEqual(v, visible,  "visible by depth");
            Assert.Less(r.Sum(), w.Sum(), "every node was resident, so the fill was not part way");
            Assert.Less(v.Sum(), r.Sum(), "every resident node was visible");
            Assert.AreEqual(0, allocations, "the count allocated");
        }

        // One frame: the selector decides, then the scheduler lands whatever finished. That
        // is the order TerrainRoot uses, and the order the atomic-swap guarantee depends on.
        void Frame()
        {
            _selector.Run(_camera);
            _scheduler.Update();
        }

        // Drives until the resident count has been unchanged for a while, so the assertions
        // below run against a settled tree rather than a half-generated one.
        void DriveToSteadyState(int quietFrames = 30, int maxFrames = 4000)
        {
            int last = -1, quiet = 0;
            for (int i = 0; i < maxFrames && quiet < quietFrames; i++)
            {
                Frame();
                if (_selector.ResidentCount == last) quiet++;
                else { quiet = 0; last = _selector.ResidentCount; }
            }
            Assert.AreEqual(quietFrames, quiet,
                "the tree never settled; generation is not completing in this harness");
        }

        // The atomic swap, asserted on every single frame of the fill rather than only at
        // the end: a parent hands over to its four children in one step or not at all.
        //
        // Two failure modes, and they look nothing alike in the Game view. Both visible at
        // once is z-fighting; neither visible is a hole. The coverage sum catches the second
        // one, which is the easier to miss because a hole in a distant chunk reads as sky.
        [Test]
        public void ParentStaysVisibleUntilAllFourChildrenAreResident()
        {
            Build(maxResidentChunks: 0);

            int quiet = 0, last = -1;
            for (int i = 0; i < 4000 && quiet < 30; i++)
            {
                Frame();
                AssertNoOverlapAndNoHole();
                if (_selector.ResidentCount == last) quiet++;
                else { quiet = 0; last = _selector.ResidentCount; }
            }

            Assert.AreEqual(30, quiet, "the tree never settled");
            Assert.Greater(_selector.VisibleCount, 1,
                "nothing subdivided, so the invariant was never actually exercised");
        }

        void AssertNoOverlapAndNoHole()
        {
            // No visible node may have a visible ancestor. Walking up from each visible node
            // is O(depth) and catches the parent-and-child-together case directly.
            var visible = VisibleNodes();
            foreach (var node in visible)
            {
                var n = node;
                while (n.TryGetParent(out var parent))
                {
                    Assert.IsFalse(_selector.IsVisible(parent),
                        $"{node} is visible at the same time as its ancestor {parent}");
                    n = parent;
                }
            }

            // Complete coverage: a node at depth d covers 4^-d of its root. Built by shifting
            // rather than by math.pow, so the terms are exact powers of two and a fully
            // covered root sums to exactly 1 -- no delta needed, and a genuine hole cannot
            // hide inside one.
            for (int q = 0; q < _roots.Length; q++)
            {
                double covered = 0.0;
                foreach (var node in visible)
                    if (node.Quad == q) covered += 1.0 / (1L << (2 * node.Depth));

                Assert.IsTrue(covered == 0.0 || covered == 1.0,
                    $"root {q} is {covered:F6} covered: neither empty nor a complete partition");
            }
        }

        List<NodeId> VisibleNodes()
        {
            var list = new List<NodeId>();
            foreach (var node in _selector.ResidentNodes())
                if (_selector.IsVisible(node)) list.Add(node);
            return list;
        }

        // The preload margin: a leaf approaching its split distance asks for its four children
        // before it splits, so the swap has nothing to wait for when the camera arrives.
        //
        // M3a shipped a Preload whose condition could not be satisfied -- each child's distance
        // against PreloadDistance(depth + 1), which is 0.75 of a threshold the parent had
        // already exceeded -- and nothing here noticed, because everything else about the
        // selector is correct without it. The tree still converged, the swap was still atomic,
        // coverage was still complete; the only symptom was four chunks of latency at every
        // subdivision, and no assertion was looking at latency. This is that assertion.
        [Test]
        public void ChildrenAreRequestedBeforeTheParentSplits()
        {
            Build(maxResidentChunks: 0);

            // Off the west edge and low, so distance varies strongly across the tile rather
            // than being near-constant the way it is from directly overhead. That is what puts
            // all three regimes on screen at once: of the sixteen depth-2 nodes, 5 are inside
            // SplitDistance(2) = 707 and split, 6 are leaves inside PreloadDistance(2) = 1061
            // and preload, and 5 are leaves beyond it and do not.
            //
            // The classification does not depend on the terrain that happens to be generated.
            // NodeDistance offsets each sphere to the node's mid-elevation and widens it by
            // half the node's relief, either of which could in principle move a node across a
            // threshold; measured against the real height function at this configuration, the
            // nearest node to any threshold still sits 26 m clear of it.
            _camera = new double3(-900.0, 50.0, 500.0);
            DriveToSteadyState();

            int preloaded = 0, notPreloaded = 0;
            foreach (var leaf in VisibleNodes())
            {
                // A leaf at MaxDepth has nothing to preload; Preload returns before asking.
                if (leaf.Depth >= MaxDepth) continue;

                int resident = 0;
                for (int c = 0; c < 4; c++)
                    if (_selector.IsResident(leaf.Child(c))) resident++;

                // All four or none. The swap is all-or-nothing, so a preload that requested
                // the near children of a group and not the far ones would buy nothing at all.
                Assert.IsTrue(resident == 0 || resident == 4,
                    $"{leaf} is drawing with {resident} of its 4 children resident: preload " +
                    "requests a whole sibling group or none of it");

                if (resident == 4) preloaded++; else notPreloaded++;
            }

            Assert.Greater(preloaded, 0,
                "no visible leaf had its children resident, so Preload never fired -- which is " +
                "exactly what the M3a form did, and every other test still passed");
            Assert.Greater(notPreloaded, 0,
                "every visible leaf preloaded, so the preload distance is not discriminating " +
                "and this would pass just as well with the threshold deleted");

            // And preloading must not disturb the thing it exists to speed up: the preloaded
            // children arrive hidden, so the visible set is still an exact partition.
            AssertNoOverlapAndNoHole();
        }

        // How far behind the tree is: 1 once it has caught up, and under it wherever ground that should be finer is still
        // drawn coarse, the lower the nearer.
        [Test]
        public void ReachSaysHowFarBehindTheTreeIs()
        {
            Build(maxResidentChunks: 0);
            _camera = new double3(-3000.0, 50.0, 500.0);
            DriveToSteadyState();
            Assert.AreEqual(1.0, _selector.Reach, "nothing is late");

            // Just inside the root's split distance, 2,000 m, its children are only just wanted; over the middle, long since.
            _camera = new double3(-1500.0, 50.0, 500.0);
            _selector.Run(_camera);
            double near = _selector.Reach;
            _camera = new double3(500.0, 100.0, 500.0);
            _selector.Run(_camera);
            Assert.That(near, Is.InRange(0.3, 0.99));
            Assert.Less(_selector.Reach, 0.05, "the camera is all but inside a node that has yet to split");
            DriveToSteadyState();
            Assert.AreEqual(1.0, _selector.Reach, "it has caught up");
        }

        // Eviction takes complete sibling groups of four. A lone eviction would leave a
        // quarter of the parent's area with nothing drawing it, which is a hole rather than
        // a coarser LOD.
        //
        // Asserted on what *leaves* the resident set, not on what is in it: chunks arrive
        // one upload at a time, so a group with three of four members present is a normal
        // intermediate state on the way in. Only the way out has to be atomic.
        [Test]
        public void EvictionTakesCompleteSiblingGroups()
        {
            // Well under the ~85 nodes this configuration wants, so the budget really binds.
            Build(maxResidentChunks: 24);

            var before   = new HashSet<NodeId>();
            var after    = new HashSet<NodeId>();
            var removed  = new List<NodeId>();
            bool sawEviction = false;

            for (int i = 0; i < 600; i++)
            {
                before.Clear();
                foreach (var n in _selector.ResidentNodes()) before.Add(n);

                Frame();

                after.Clear();
                foreach (var n in _selector.ResidentNodes()) after.Add(n);

                removed.Clear();
                foreach (var n in before) if (!after.Contains(n)) removed.Add(n);
                if (removed.Count == 0) continue;

                sawEviction = true;
                Assert.AreEqual(0, removed.Count % 4,
                    $"frame {i}: {removed.Count} chunks evicted, which is not a whole number of " +
                    "sibling groups");

                foreach (var node in removed)
                {
                    Assert.IsTrue(node.TryGetParent(out var parent),
                        $"frame {i}: a root was evicted, which can never leave anything to draw");

                    for (int c = 0; c < 4; c++)
                        Assert.IsTrue(removed.Contains(parent.Child(c)),
                            $"frame {i}: {node} was evicted without its sibling {parent.Child(c)}");

                    // Or the parent went in the same frame: collapsing a whole level can
                    // leave the level above collapsible too, and a cascade is still correct
                    // as long as some ancestor is left drawing.
                    Assert.IsTrue(after.Contains(parent) || removed.Contains(parent),
                        $"frame {i}: {node} was evicted but its parent {parent} is neither " +
                        "resident to take over nor evicted with it");
                }
            }

            Assert.IsTrue(sawEviction,
                "the budget never bound, so eviction was never exercised");
        }

        // The budget warning names the first frame over budget, which is not the largest working
        // set the session reaches: SampleScene's said 3202 where the worst case is 3546. Sizing
        // MaxResidentChunks from the first figure leaves the churn in place, so the peak is
        // reported at Dispose -- and it has to be the peak, not a repeat of the first number.
        //
        // The tile is centred on the origin and S0 on it is its diagonal, 1414 m. 1500 m above
        // the centre, depth 1 splits (1187 m against 1414) and depth 2 neither splits nor
        // preloads (1333 m against 1061), so the wanted set is the root and two full levels,
        // 21 nodes. At 100 m it is the whole tree.
        [Test]
        public void BudgetReportNamesThePeakNotTheFirstOverrun()
        {
            Build(maxResidentChunks: 10);

            _camera = new double3(0.0, 1500.0, 0.0);
            Frame();
            int first = _selector.WantedCount;
            Assert.Greater(first, 10, "the high camera should already be over budget");

            _camera = new double3(0.0, 100.0, 0.0);
            Frame();
            int peak = _selector.WantedCount;
            Assert.Greater(peak, first, "descending should have grown the working set");

            LogAssert.Expect(LogType.Warning, new Regex(Regex.Escape($"peaked at {peak} chunks")));
            _selector.Dispose();
        }

        // ocean-a, Step 6: with a sea through the middle of this tile's relief, the selector counts
        // its resident chunks by kind -- each chunk's own kind, as the mesh job decided it -- and at
        // Dispose reports the tally at the peak of their grids, a Coast chunk's two counted, with
        // the vertex memory they hold. Kinds do not enter selection, so the tree is the one the
        // same tile builds with no sea.
        //
        // And each chunk draws with its kind's materials, one per submesh, in the job's order:
        // terrain then water on a Coast chunk. Nothing else checks it, and a swap or a skipped
        // assignment draws the ground with the water's shader, or the reverse, on every chunk.
        [Test]
        public void SelectorCountsChunksByKind()
        {
            var sea = new OceanParams { Enabled = true, SeaLevel = 0.0, SeaLevelFloat = 0f };
            Build(maxResidentChunks: 0, ocean: sea);
            _camera = new double3(0.0, 100.0, 0.0);
            DriveToSteadyState();
            _selector.Run(_camera);   // a frame with nothing landing, so the tally is current

            var counts = new int[3];
            int n = ChunkMeshLayout.VertexCount(Resolution);
            foreach (var node in _selector.ResidentNodes())
            {
                Assert.IsTrue(_selector.TryGetState(node, out var s));
                var kind = s.Chunk.Kind;
                counts[(int)kind]++;

                var expected = kind == ChunkKind.Coast ? new[] { _terrainMaterial, _oceanMaterial }
                             : kind == ChunkKind.Ocean ? new[] { _oceanMaterial }
                             :                           new[] { _terrainMaterial };
                CollectionAssert.AreEqual(expected, s.Chunk.GetComponent<MeshRenderer>().sharedMaterials,
                                          $"{node}: a {kind} chunk's materials");
                var mesh = s.Chunk.Mesh;
                Assert.AreEqual(expected.Length, mesh.subMeshCount, $"{node}: one submesh per material");
                if (kind == ChunkKind.Coast)
                {
                    Assert.Less(mesh.GetIndices(0).Max(), n, $"{node}: submesh 0 is the terrain grid");
                    Assert.GreaterOrEqual(mesh.GetIndices(1).Min(), n, $"{node}: submesh 1 is the water grid");
                }
            }
            Assert.AreEqual(counts[(int)ChunkKind.Land],  _selector.ResidentLand,  "Land");
            Assert.AreEqual(counts[(int)ChunkKind.Coast], _selector.ResidentCoast, "Coast");
            Assert.AreEqual(counts[(int)ChunkKind.Ocean], _selector.ResidentOcean, "Ocean");
            Assert.AreEqual(_selector.ResidentCount, counts[0] + counts[1] + counts[2], "the kinds partition the resident set");
            Assert.Greater(counts[(int)ChunkKind.Coast], 0, "no chunk is Coast, so the sea is not through the relief");
            Assert.Greater(counts[(int)ChunkKind.Land] + counts[(int)ChunkKind.Ocean], 0, "every chunk is Coast");
            TestContext.WriteLine($"Land {counts[0]}, Coast {counts[1]}, Ocean {counts[2]} of {_selector.ResidentCount}");

            // The tree converges on the whole tile at this height, so the peak is this tally.
            int    grids = LodSelector.GridCount(counts[0], counts[1], counts[2]);
            double mb    = grids * (double)ChunkMeshLayout.VertexCount(Resolution) * TerrainVertex.SizeInBytes / 1048576.0;
            LogAssert.Expect(LogType.Log, new Regex(Regex.Escape(
                $"Land {counts[0]}, Coast {counts[1]}, Ocean {counts[2]}. Their {grids} grids hold {mb:F1} MB")));
            _selector.Dispose();
        }

        // Likewise the relief warning names the first chunk to overrun, and the report at Dispose
        // has to name the roughest, whichever order the chunks arrived in. MorphStartFraction a
        // hair under this configuration's 0.15 ceiling leaves 0.004 of each node's size for
        // terrain, so nearly every chunk overruns and the ranking is exercised across depths.
        [Test]
        public void ReliefReportNamesTheRoughestChunk()
        {
            // Over the centre, every node is at least 344 m inside its split distance, so the
            // wanted set is the whole tree from the first frame and no relief pad arriving later
            // can drop a node the selector has already ranked.
            Build(maxResidentChunks: 0, morphStart: 0.148f);
            _camera = new double3(0.0, 100.0, 0.0);
            DriveToSteadyState();

            // Excess over the allowance as a fraction of node size: what the selector ranks on.
            int    depth = -1;
            double most  = double.MinValue, half = 0.0;
            foreach (var node in _selector.ResidentNodes())
            {
                Assert.IsTrue(_selector.TryGetState(node, out var s));
                double h      = 0.5 * (s.MaxHeight - s.MinHeight);
                double excess = (h - _lod.MaxHalfRelief(node.Depth)) / _lod.NominalSize(node.Depth);
                if (excess > most) { most = excess; depth = node.Depth; half = h; }
            }
            Assert.Greater(most, 0.0, "nothing overran, so the report was never exercised");

            LogAssert.Expect(LogType.Warning, new Regex(Regex.Escape(
                $"roughest terrain this session was at depth {depth}: a half-relief of {half:F2} m")));
            _selector.Dispose();
        }

        // The Earth working-set figures come from a replica of the selection,
        // EarthScaleTests.Select, and the M4 plan first called them reconciled because a copy of
        // that replica reproduced them -- which is a replica agreeing with itself. Sharing
        // LodMath.NodeDistance covers the distance, not the split, preload and depth logic the
        // replica copies from Descend and Preload. This holds the replica to the real selector.
        //
        // A first frame -- nothing resident, so no relief pad and no split held by hysteresis --
        // must want exactly the nodes a fresh Select counts. The held variant the budget is sized
        // from differs only in the flag it hands the same ShouldSplit, so agreement here carries
        // to it. Each camera gets a fresh selector, because a second Run would inherit the first
        // camera's splits.
        [Test]
        public void EarthReplicaWantsWhatTheSelectorWants()
        {
            var s     = EarthScaleTests.Earth;
            var roots = SurfaceMath.BuildRoots(s);
            var p     = EarthScaleTests.Params(EarthScaleTests.OctaveCount);
            var lod   = EarthScaleTests.Lod(p);

            _host      = new GameObject("LodSelectorTestHost");
            _pool      = new ChunkPool(_host.transform, null, EarthScaleTests.Resolution);
            _scheduler = new GenerationScheduler(s, roots, p, _pool, true, EarthScaleTests.SkirtDepth,
                                                 EarthScaleTests.SkirtFraction, 8, 1.5f);

            // The pinned camera, the corner the first replica named, a face centre, and two
            // altitudes on the way down. The pinned camera moved from (20/256, 0) to (76/512, 0)
            // when the mountain spectrum took Earth to SplitFactor 4 (M5b).
            var cameras = new[]
            {
                (u: 76.0 / 512.0, v: 0.0, alt: 2.0),
                (u: 0.0,          v: 0.0, alt: 2.0),
                (u: 0.5,          v: 0.5, alt: 2.0),
                (u: 0.3,          v: 0.7, alt: 500.0),
                (u: 0.1,          v: 0.9, alt: 1.0e5),
            };

            foreach (var c in cameras)
            {
                SurfaceMath.SurfaceFrame(s, roots[0], c.u, c.v, out double3 ground, out float3 up);
                // Flattened, as TerrainRoot hands the camera to the selector (LodVertical).
                double3 camera = lod.Vertical.MapPoint(s, ground + (double3)up * c.alt);

                _selector?.Dispose();
                _selector = new LodSelector(s, roots, lod, _scheduler, _pool, 0);
                _selector.Run(camera);

                int replica = EarthScaleTests.Select(s, roots, lod, camera, held: false);
                Assert.AreEqual(replica, _selector.WantedCount,
                    $"camera at ({c.u}, {c.v}), {c.alt} m: the replica counts {replica} nodes " +
                    $"where LodSelector wants {_selector.WantedCount}");

                // The corner is where the first replica put its worst fresh case, 4,942. The
                // selector itself wants this many there: 4,458 at SplitFactor 3, which C2 and
                // the M4 plan quote, 7,002 at the SplitFactor 4 Earth has run since M5b, 7,062 in
                // the world LodVerticalScale 0.2 flattens it to while M5b's 84 km envelope moved
                // the terrain 68 km towards the centre, and 7,002 again with continents, whose
                // cutoff takes the envelope to 36.6 km and the move to 29 km (the replica,
                // ReliefMeasurements.WorkingSets, 2026-10-24).
                if (c.u == 0.0 && c.v == 0.0)
                    Assert.AreEqual(EarthScaleTests.FreshCornerWorkingSet, _selector.WantedCount,
                        "the fresh working set at the face corner has moved; flattened at SplitFactor 4 it is 7,002");
            }
        }

        // Re-requesting a node that is still queued must re-price it, not drop the new
        // priority.
        //
        // Priority is distance / node size and the camera moves, so the number a node was
        // first sighted with is stale by the next frame. The preload margin makes that
        // concrete: it enters a node at PreloadFactor * SplitFactor node sizes, and by the
        // time the camera arrives that node is the one the tree is waiting on to split --
        // but the heap still held the distance it was requested at, so it generated after
        // every entry whose own stale priority happened to be smaller. Nothing caught it,
        // because the tree still converges and coverage stays complete; the only symptom is
        // the four chunks of latency at every subdivision that preload exists to remove,
        // which is the same way the M3a preload defect hid.
        //
        // Sixteen nodes are enqueued in exactly the reverse of the order they should
        // generate in, then re-enqueued with the right one. Under the form that returned
        // early for an already-queued node they arrive reversed.
        [Test]
        public void RequeueingAQueuedNodeRepricesIt()
        {
            Build(maxResidentChunks: 0, maxInFlightJobs: 1);

            // The queue alone is under test, so the selector does not drive this one.
            _scheduler.ChunkReady -= _selector.OnChunkReady;

            var arrived = new List<NodeId>();
            void Collect(GenerationScheduler.Result r)
            {
                arrived.Add(r.Node);
                _pool.Release(r.Chunk);
            }
            _scheduler.ChunkReady += Collect;

            var wanted = new List<NodeId>();
            for (int y = 0; y < 4; y++)
            for (int x = 0; x < 4; x++)
                wanted.Add(new NodeId(0, 2, x, y));

            for (int i = 0; i < wanted.Count; i++) _scheduler.Enqueue(wanted[i], wanted.Count - i);
            for (int i = 0; i < wanted.Count; i++) _scheduler.Enqueue(wanted[i], i);

            Assert.AreEqual(wanted.Count, _scheduler.QueuedCount,
                "re-pricing must update the entry in place, not push a second one");

            int frames = 0;
            while ((_scheduler.QueuedCount > 0 || _scheduler.InFlightCount > 0) && frames < 4000)
            {
                _scheduler.Update();
                frames++;
            }
            _scheduler.ChunkReady -= Collect;

            Assert.AreEqual(0, _scheduler.QueuedCount + _scheduler.InFlightCount,
                "the queue never drained in this harness");
            CollectionAssert.AreEqual(wanted, arrived,
                "chunks generated in the order they were first requested rather than the order " +
                "they were last priced at");
        }

        // The selector runs every frame over the whole wanted set. A per-frame allocation
        // here is a per-frame GC spike in a build, and it is the kind of thing that creeps
        // in with an innocent-looking LINQ call or a lambda capture.
        [Test]
        public void SelectorDoesNotAllocatePerFrame()
        {
            Build(maxResidentChunks: 0);
            DriveToSteadyState();

            // A few more passes so every collection has reached its final capacity; the
            // first Run after a resize would otherwise be measured as the steady state.
            for (int i = 0; i < 10; i++) _selector.Run(_camera);

            // Counted by the Profiler's GC.Alloc marker (GcAllocations): until M6a step 4 this read
            // GC.GetAllocatedBytesForCurrentThread, which does not move under the Editor's Mono.
            Action run = () => { for (int i = 0; i < 200; i++) _selector.Run(_camera); };
            int allocations = GcAllocations.Count(run);

            Assert.AreEqual(0, allocations,
                $"LodSelector.Run made {allocations} allocations over 200 frames");
        }

        // A whole frame, selection and the scheduler's update, allocates nothing once the chunk pool
        // has grown to what the flight needs (M6a, step 4): scheduling, collection and the uploads
        // included, with chunks landing on most frames. The flight is flown once to warm the pool,
        // the selector's records and every collection, then twice measured; a frame in which the
        // pool still grew is left out, because creating a chunk allocates its GameObject and
        // components, which is the pool's cost, not the upload's.
        //
        // With the chunks named, as in the Editor, the same frames allocate: that is the
        // measurement seeing the uploads, and the name is what a build drops.
        //
        // With colliders at the two finest depths (M6c) the bakes, their bookkeeping and the
        // attachments allocate nothing either.
        [TestCase(false, false)]
        [TestCase(true,  false)]
        [TestCase(false, true)]
        public void FramesDoNotAllocateOnceThePoolIsWarm(bool names, bool colliders)
        {
            const int cols = 8;
            Build(maxResidentChunks: 0, cols: cols, colliderMinDepth: colliders ? MaxDepth - 1 : int.MaxValue);
            _scheduler.NameChunks = names;

            int uploads = 0;
            Action<GenerationScheduler.Result> count = _ => uploads++;
            _scheduler.ChunkReady += count;
            Action frameAction = Frame;

            long allocated = 0;
            int measured = 0, measuredUploads = 0, grew = 0;
            try
            {
                for (int frame = 0; frame < FlightFrames; frame++)
                {
                    _camera = Flight(frame, cols);
                    Frame();
                }

                for (int pass = 0; pass < 2; pass++)
                    for (int frame = 0; frame < FlightFrames; frame++)
                    {
                        _camera = Flight(frame, cols);
                        int created = _pool.Created, landed = uploads;

                        int allocations = GcAllocations.Count(frameAction);

                        if (_pool.Created != created) { grew++; continue; }
                        allocated       += allocations;
                        measured++;
                        measuredUploads += uploads - landed;
                    }
            }
            finally { _scheduler.ChunkReady -= count; }

            TestContext.WriteLine($"names {names}: {allocated} allocations over {measured} frames and " +
                                  $"{measuredUploads} uploads; {grew} frames left out as the pool grew");
            Assert.Greater(measuredUploads, 200, "too few chunks landed in the measured frames to say anything");
            if (names)
                Assert.Greater(allocated, 0L, "naming the chunks allocated nothing, so the measurement cannot see uploads");
            else
                Assert.AreEqual(0L, allocated, $"{allocated} allocations over {measured} frames and {measuredUploads} uploads");
        }

        // Colliders follow the depth and arrive with the chunk (M6c, steps 1–3). On every frame of a
        // flight that builds, releases and reuses chunks across depths: a resident chunk at a
        // collider depth collides, with its own baked collider mesh of the grid alone, and a chunk
        // above them does not, a pooled chunk that last drew at a collider depth included. So nothing
        // at a collider depth is ever drawn without collision. Settled, a ray down from above hits a
        // terrain collider within the heights its chunk drew, and nothing is left baking.
        [Test]
        public void CollidersArriveWithTheChunkAtTheFinestDepths()
        {
            // A row of tiles and the flight that jumps along it, so the deep chunks of the tile the
            // camera leaves go back to the pool while the next tile's coarse nodes are built.
            const int minDepth = MaxDepth - 1, cols = 8;
            Build(maxResidentChunks: 0, cols: cols, colliderMinDepth: minDepth);
            Assert.AreEqual(minDepth, _scheduler.ColliderMinDepth);

            int colliding = 0, bare = 0, sawBaking = 0, reusedBare = 0;
            var collidedBefore = new HashSet<TerrainChunk>();
            var owners = new Dictionary<TerrainChunk, NodeId>();
            for (int frame = 0; frame < FlightFrames; frame++)
            {
                _camera = Flight(frame, cols);
                Frame();
                if (_scheduler.BakingCount > 0) sawBaking++;

                owners.Clear();
                foreach (var node in _selector.ResidentNodes())
                {
                    Assert.IsTrue(_selector.TryGetState(node, out var state));
                    var chunk = state.Chunk;
                    if (owners.TryGetValue(chunk, out var other))
                        Assert.Fail($"frame {frame}: {node} and {other} hold the same chunk");
                    owners[chunk] = node;
                    if (node.Depth >= minDepth)
                    {
                        Assert.IsTrue(chunk.HasCollider, $"frame {frame}: {node} is resident at a collider depth with no collider");
                        var mc = chunk.GetComponent<MeshCollider>();
                        Assert.AreSame(chunk.ColliderMesh, mc.sharedMesh,
                            $"frame {frame}: {node} collides with another mesh (colliders {chunk.GetComponents<MeshCollider>().Length}, " +
                            $"enabled {mc.enabled}, active {chunk.gameObject.activeSelf}, shown {_selector.IsVisible(node)}, " +
                            $"collider mesh {(chunk.ColliderMesh != null ? chunk.ColliderMesh.vertexCount : -1)} vertices, " +
                            $"baking {_scheduler.BakingCount})");
                        Assert.AreEqual(Resolution * Resolution, chunk.ColliderMesh.vertexCount, "the collider is not the grid alone");
                        Assert.AreEqual(ChunkMeshLayout.GridIndexCount(Resolution), (int)chunk.ColliderMesh.GetIndexCount(0));
                        Assert.AreEqual(ColliderBakeJob.Options, mc.cookingOptions);
                        collidedBefore.Add(chunk);
                        colliding++;
                    }
                    else
                    {
                        Assert.IsFalse(chunk.HasCollider, $"frame {frame}: {node} collides above the collider depths");
                        if (collidedBefore.Contains(chunk)) reusedBare++;
                        bare++;
                    }
                }
            }
            TestContext.WriteLine($"{colliding} colliding and {bare} bare resident chunk-frames, {reusedBare} of them a " +
                                  $"chunk that had collided; bakes in flight on {sawBaking} frames");
            Assert.Greater(colliding, 0);
            Assert.Greater(sawBaking, 0, "no frame saw a bake in flight, so nothing tested the hold");
            Assert.Greater(reusedBare, 0, "no chunk went from a collider depth to one above it, so the detach is untested");

            _camera = new double3(TileSize * 0.5, 15.0, TileSize * 0.5);
            DriveToSteadyState();
            Assert.AreEqual(0, _scheduler.BakingCount);
            Physics.SyncTransforms();
            var from = new Vector3((float)(TileSize * 0.5) + 1.3f, 100f, (float)(TileSize * 0.5) - 2.1f);
            Assert.IsTrue(Physics.Raycast(from, Vector3.down, out var hit, 200f), "a ray down hit no terrain");
            var hitChunk = hit.collider.GetComponent<TerrainChunk>();
            Assert.IsNotNull(hitChunk, "the ray hit something that is not a chunk");
            Assert.IsTrue(hitChunk.gameObject.activeInHierarchy);
            var b = hitChunk.ColliderMesh.bounds;
            Assert.That(hit.point.y, Is.InRange(b.min.y - 1e-3f, b.max.y + 1e-3f), "the hit is outside the heights the chunk drew");
        }

        // The selector caches each node's bounding sphere (M6a, step 2) and per frame takes only
        // the distance to it. That is safe only if the cache is never stale: every distance it
        // hands to the split, the preload and the eviction order must be the bits LodMath.NodeDistance
        // computes afresh from the node's current heights, or selection drifts from WorkingSetTests'
        // and every pinned working set with it.
        //
        // A flight to the tile's far corner and back, dipping low over the middle each way, so
        // nodes are created, built, released and created again, and chunks land on most frames.
        // The distances are checked right after Run, which set them; the spheres after the
        // scheduler's Update too, because OnChunkReady is where heights arrive. A sphere left
        // unpadded when its chunk lands fails the second check on the first chunk with relief.
        [Test]
        public void CachedSpheresGiveTheFreshDistance()
        {
            Build(maxResidentChunks: 0);

            int checkedNodes = 0, padded = 0, released = 0, recreated = 0;
            var seen = new HashSet<NodeId>();
            var last = new HashSet<NodeId>();
            var now  = new HashSet<NodeId>();
            for (int frame = 0; frame < FlightFrames; frame++)
            {
                _camera = Flight(frame);

                _selector.Run(_camera);
                now.Clear();
                foreach (var node in _selector.WantedNodes().ToList())
                {
                    now.Add(node);
                    if (!last.Contains(node) && !seen.Add(node)) recreated++;
                    Assert.IsTrue(_selector.TryGetState(node, out var s));
                    double fresh = LodMath.NodeDistance(_surface, _roots[node.Quad], node, _camera,
                                                        s.MinHeight, s.MaxHeight, _lod.Vertical);
                    if (s.Distance != fresh)
                        Assert.Fail($"frame {frame}, node {node}: cached distance {s.Distance:R}, fresh {fresh:R}");
                    checkedNodes++;
                }
                foreach (var node in last) if (!now.Contains(node)) released++;
                (last, now) = (now, last);

                _scheduler.Update();
                foreach (var node in _selector.WantedNodes().ToList())
                {
                    _selector.TryGetState(node, out var s);
                    var fresh = LodMath.Sphere(_surface, _roots[node.Quad], node, s.MinHeight, s.MaxHeight, _lod.Vertical);
                    if (!s.Sphere.Centre.Equals(fresh.Centre) || s.Sphere.Radius != fresh.Radius)
                        Assert.Fail($"frame {frame}, node {node}: the cached sphere is stale after its heights arrived");
                    if (s.MaxHeight > s.MinHeight) padded++;
                }
            }

            // That the flight exercised what it claims: nodes padded by real relief, and nodes
            // released and later created again, which a cache keyed on a node's first sighting
            // would get wrong.
            Assert.Greater(padded, 0, "no node had relief; the sphere's pad was never tested");
            Assert.Greater(released, 0, "the flight released no node");
            Assert.Greater(recreated, 0, "the flight never wanted a released node again");
            TestContext.WriteLine($"{checkedNodes} distances checked; {released} releases, {recreated} re-creations");
        }

        // The ground and the deep sea are drawn nearest first, whatever order their chunks were made or
        // recycled in: every chunk shown on every frame of the flight carries DrawOrder of its own kind and
        // distance, which a chunk handed from one node to another must not bring with it. The deep sea comes
        // before the water that blends, and that, a Coast chunk, stays at 0, where its order is Unity's.
        [Test]
        public void GroundAndDeepSeaAreDrawnNearestFirst()
        {
            foreach (var kind in new[] { ChunkKind.Land, ChunkKind.Ocean })
            {
                int first = LodSelector.DrawOrder(kind, 0.0);
                Assert.AreEqual(first, LodSelector.DrawOrder(kind, 1.0));
                for (double d = 1.0; d < 1e8; d *= 1.01)
                {
                    int near = LodSelector.DrawOrder(kind, d);
                    Assert.GreaterOrEqual(LodSelector.DrawOrder(kind, d * 1.01), near, $"{kind}, {d}: further and drawn sooner");
                    Assert.Greater(LodSelector.DrawOrder(kind, d * 1.13), near, $"{kind}, {d}: a step is more than an eighth");
                    Assert.AreEqual(near + 8, LodSelector.DrawOrder(kind, d * 2.0), $"{kind}, {d}: eight steps a doubling");
                }
            }
            Assert.AreEqual(1, LodSelector.DrawOrder(ChunkKind.Land, 0.0), "ground drawn before the trees, which are at 0");
            Assert.Less(LodSelector.DrawOrder(ChunkKind.Land, 1e9), short.MaxValue, "sortingOrder holds 16 bits");
            Assert.Greater(LodSelector.DrawOrder(ChunkKind.Ocean, 0.0), short.MinValue, "sortingOrder holds 16 bits");
            Assert.Less(LodSelector.DrawOrder(ChunkKind.Ocean, 1e30), 0, "deep sea drawn after the water that blends over it");
            Assert.AreEqual(0, LodSelector.DrawOrder(ChunkKind.Coast, 0.0));
            Assert.AreEqual(0, LodSelector.DrawOrder(ChunkKind.Coast, 1e6));

            const int Tiles = 8;
            Build(maxResidentChunks: 0, ocean: new OceanParams { Enabled = true, SeaLevel = 0.0, SeaLevelFloat = 0f }, cols: Tiles);
            var drawn = new int[3];
            int moved = 0;
            var last = new Dictionary<NodeId, int>();
            for (int frame = 0; frame < FlightFrames; frame++)
            {
                _selector.Run(Flight(frame, Tiles));
                foreach (var node in VisibleNodes())
                {
                    _selector.TryGetState(node, out var s);
                    int order = s.Chunk.GetComponent<MeshRenderer>().sortingOrder;
                    if (order != LodSelector.DrawOrder(s.Chunk.Kind, s.Distance))
                        Assert.Fail($"frame {frame}, {node}: a {s.Chunk.Kind} chunk {s.Distance} m away is drawn at {order}");
                    drawn[(int)s.Chunk.Kind]++;
                    if (last.TryGetValue(node, out int was) && was != order) moved++;
                    last[node] = order;
                }
                _scheduler.Update();
            }
            foreach (ChunkKind kind in System.Enum.GetValues(typeof(ChunkKind)))
                Assert.Greater(drawn[(int)kind], 0, $"no chunk was {kind}");
            Assert.Greater(moved, 0, "no chunk changed its place as the camera moved");
            TestContext.WriteLine($"{drawn[0]} drawings of Land, {drawn[1]} of Coast and {drawn[2]} of Ocean; {moved} moves");
        }

        // The flight both tests above and below fly: out to the first tile's far corner and back, low
        // over the middle each way, so what the way out releases the way back wants again. Every
        // fourth stretch of 50 frames it jumps, low, and back, as a jump to a coordinate would: on
        // one tile to the corner it is not heading for, on a row of them to the last tile.
        //
        // Only a jump creates a node already inside its split distance, or forgets one that split
        // the frame before; in smooth flight a node enters well outside its split distance and
        // leaves well outside its preload distance. So the jumps are what test a pooled record's
        // reset, its hysteresis above all. On one tile they cannot reach it: the root splits from
        // anywhere on it, so every node that splits keeps its parent split and is never forgotten.
        // From the last of eight tiles the first tile's root is beyond its preload distance, so its
        // split subtree is forgotten in one frame and created again from those records on the way
        // back.
        const int FlightFrames = 600;

        static double3 Flight(int frame, int cols = 1)
        {
            if (frame / 50 % 4 == 3)
            {
                if (cols > 1)
                    return new double3(TileSize * (cols - 0.5), 15.0, TileSize * (frame < FlightFrames / 2 ? 0.5 : 0.1));
                return frame < FlightFrames / 2 ? new double3(TileSize * 0.92, 15.0, TileSize * 0.08)
                                                : new double3(TileSize * 0.08, 15.0, TileSize * 0.92);
            }

            double t = frame / (FlightFrames - 1.0), along = 1.0 - math.abs(2.0 * t - 1.0);
            return new double3(TileSize * (0.05 + 0.9 * along), 20.0 + 400.0 * math.abs(2.0 * along - 1.0),
                               TileSize * (0.9 - 0.8 * along));
        }

        // M6a's first ground rule, that its steps change no selection, checked against the selector
        // as step 2 left it. ReferenceSelector is that selector with its side effects taken out, and
        // listens to the same scheduler, so both see the same chunks land in the same frames. After
        // every Run and every scheduler update the two must hold the same nodes in the same
        // dictionary order, which decides release order and ties in eviction, with the same states,
        // and the same visible set; and every resident chunk must be active exactly where the
        // reference says visible, since that is what ApplyVisibility's set differences did.
        //
        // With no budget and with one that binds, so eviction's order is compared as well: a
        // collapse removes four nodes, and a different collapse shows in the order of every node
        // inserted after it. On a row of eight tiles, so the jumps forget split subtrees (Flight).
        // Not resetting HasChildren when a record is recycled fails it.
        //
        // And with a sea at 0, so Coast and Ocean chunks arrive and are released as well as Land:
        // the tallies by kind are kept as chunks come and go, and without one only Land's ever
        // moved, so a swap of Coast and Ocean in CountOut passed every test.
        [Test]
        public void SelectionMatchesTheReferenceSelector([Values(0, 40)] int budget, [Values(false, true)] bool sea)
        {
            const int cols = 8;
            var ocean = sea ? new OceanParams { Enabled = true, SeaLevel = 0.0, SeaLevelFloat = 0f } : default;
            Build(maxResidentChunks: budget, ocean: ocean, cols: cols);
            var reference = new ReferenceSelector(_surface, _roots, _lod, budget);
            _scheduler.ChunkReady += reference.OnChunkReady;

            int compared = 0, hidden = 0, maxWanted = 0, maxCoast = 0, maxOcean = 0;
            bool coastLeft = false, oceanLeft = false;
            try
            {
                for (int frame = 0; frame < FlightFrames; frame++)
                {
                    _camera = Flight(frame, cols);

                    int coastBefore = _selector.ResidentCoast, oceanBefore = _selector.ResidentOcean;
                    _selector.Run(_camera);
                    reference.Run(_camera);
                    Assert.AreEqual(reference.ResidentCount, _selector.ResidentCount, $"frame {frame}: resident count");
                    compared += Compare(reference, frame, "after Run", ref hidden);
                    maxWanted = math.max(maxWanted, _selector.WantedCount);
                    // A Run lands nothing, so a tally that fell counted chunks out.
                    coastLeft |= _selector.ResidentCoast < coastBefore;
                    oceanLeft |= _selector.ResidentOcean < oceanBefore;

                    _scheduler.Update();
                    compared += Compare(reference, frame, "after the scheduler's update", ref hidden);
                    maxCoast = math.max(maxCoast, _selector.ResidentCoast);
                    maxOcean = math.max(maxOcean, _selector.ResidentOcean);
                }
            }
            finally { _scheduler.ChunkReady -= reference.OnChunkReady; }

            if (budget > 0)
                Assert.Greater(maxWanted, budget, "the budget never bound, so eviction was never compared");
            Assert.Greater(hidden, 0, "no resident chunk was ever hidden, so the visibility walk was half tested");
            if (sea)
            {
                Assert.IsTrue(coastLeft, "no Coast chunk was ever released, so its tally was never counted out");
                Assert.IsTrue(oceanLeft, "no Ocean chunk was ever released, so its tally was never counted out");
            }
            TestContext.WriteLine($"budget {budget}, sea {sea}: {compared} node states compared, {hidden} hidden " +
                                  $"chunks, working set up to {maxWanted}, Coast up to {maxCoast}, Ocean up to {maxOcean}");
        }

        int Compare(ReferenceSelector reference, int frame, string when, ref int hidden)
        {
            var mine   = _selector.WantedNodes().ToList();
            var theirs = reference.Nodes.Keys.ToList();
            Assert.AreEqual(theirs.Count, mine.Count, $"frame {frame}, {when}: the number of nodes");
            for (int i = 0; i < mine.Count; i++)
                if (!mine[i].Equals(theirs[i]))
                    Assert.Fail($"frame {frame}, {when}: node {i} is {mine[i]} where the reference has {theirs[i]}");

            // The selector keeps its tallies by kind as chunks come and go (M6a, step 6); a recount.
            var kinds = new int[3];
            foreach (var node in mine)
            {
                _selector.TryGetState(node, out var s);
                if (s.Chunk != null) kinds[(int)s.Chunk.Kind]++;
                var r = reference.Nodes[node];
                if (!ReferenceEquals(s.Chunk, r.Chunk) || s.HasChildren != r.HasChildren || s.Distance != r.Distance ||
                    s.MinHeight != r.MinHeight || s.MaxHeight != r.MaxHeight ||
                    !s.Sphere.Centre.Equals(r.Sphere.Centre) || s.Sphere.Radius != r.Sphere.Radius)
                    Assert.Fail($"frame {frame}, {when}: {node}'s state differs from the reference");

                bool visible = reference.Visible.Contains(node);
                Assert.AreEqual(visible, _selector.IsVisible(node), $"frame {frame}, {when}: {node}'s visibility");
                if (s.Chunk != null)
                {
                    Assert.AreEqual(visible, s.Chunk.gameObject.activeSelf,
                        $"frame {frame}, {when}: {node}'s chunk is {(visible ? "inactive" : "active")}");
                    if (!visible) hidden++;
                }
            }
            Assert.AreEqual(reference.Visible.Count, _selector.VisibleCount, $"frame {frame}, {when}: the visible count");
            Assert.AreEqual(kinds[(int)ChunkKind.Land],  _selector.ResidentLand,  $"frame {frame}, {when}: Land");
            Assert.AreEqual(kinds[(int)ChunkKind.Coast], _selector.ResidentCoast, $"frame {frame}, {when}: Coast");
            Assert.AreEqual(kinds[(int)ChunkKind.Ocean], _selector.ResidentOcean, $"frame {frame}, {when}: Ocean");
            return mine.Count;
        }
    }
}
