using System.Collections.Generic;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;
using Unity.Profiling;
using UnityEngine;
using Sonoma.Core.Content;
using Sonoma.Core.Generation;
using Sonoma.Core.Rendering;
using Sonoma.Core.Surface;

namespace Sonoma.Core.Quadtree
{
    // Decides, every frame, which nodes should be resident and which of those should be
    // drawn, then reconciles that against what actually exists.
    //
    // There is no tree of node objects. M2 deleted QuadtreeNode and it does not come back:
    // NodeId is a value type with tested equality and hashing, so a Dictionary keyed on it
    // is the tree. The branch that descends is the one containing the camera, so the wanted
    // set is O(MaxDepth) deep rather than O(4^MaxDepth) wide. Each entry is a pooled record of
    // the node's state (M6a, step 3), holding no reference to any other node.
    //
    // Nothing here allocates once it is warm. It runs every frame over the whole wanted set,
    // and a per-frame allocation in this class is a per-frame GC spike in a build.
    // LodSelectorTests.SelectorDoesNotAllocatePerFrame pins that.
    public class LodSelector
    {
        // One node's state, a class so that one dictionary lookup a visit returns a reference and
        // nothing is written back (M6a, step 3). Until then it was a struct, and each visit took a
        // lookup, a copy and a write-back, and the frame's sets a probe or two more each.
        //
        // Records are pooled: Forget returns one to _free and Want takes it back for a new node,
        // reset, so the pool grows to the session's peak working set and then stops allocating,
        // as ChunkPool does. Nothing takes a record from the pool between a Forget and the end of
        // that Run, because Want runs only in Descend, before any Forget, which is what lets the
        // visible lists hold a forgotten record until ApplyVisibility skips it.
        //
        // TryGetState hands out the live record, for tests and debug overlays to read.
        public sealed class NodeState
        {
            public TerrainChunk Chunk;        // null while the node is queued or in flight
            public bool         HasChildren;  // last frame's split decision; feeds hysteresis

            // The chunk's kind as it was counted into the selector's tallies when the chunk
            // arrived, so it is counted out by the same kind (M6a, step 6).
            internal ChunkKind  Kind;
            public float        MinHeight, MaxHeight;

            // NodeDistance for this node, as of the current frame's Want. Cached so that eviction
            // need not measure again. Every node still in _nodes after ReleaseUnwanted was
            // Wanted this frame, so this is always current by the time the budget pass reads it.
            public double       Distance;

            // The node's bounding sphere (M6a, step 2): computed when the node is created, with no
            // heights, and again in OnChunkReady when its heights arrive, which is the only place
            // MinHeight and MaxHeight change. The sphere is five tangent-adjusted surface
            // evaluations and does not depend on the camera, so a frame takes only the distance to
            // it. M4's profiler pass found the selector rebuilding it every frame for every node.
            public LodMath.NodeSphere Sphere;

            // The frame's sets, as stamps of the frame number (M6a, step 3). A stamp equal to
            // _frame means "in the set this frame"; anything else, including the 0 a new record
            // starts with, means not. _frame starts at 1 and only rises, so no stale stamp matches.
            internal NodeId Id;
            internal int    WantedFrame;   // Want saw it: what _wanted was
            internal int    SplitFrame;    // split and covered, so the swap may happen: _frameSplit
            internal int    VisibleFrame;  // AssignVisible chose it: _visibleNow

            // Its chunk is shown: true exactly for the members of _visiblePrev, the old set, which
            // lost a node when it was forgotten or its chunk replaced. Those two now clear this.
            internal bool   Shown;

            // The DrawOrder its chunk was last given, or int.MinValue for a chunk just arrived. Kept here so that
            // a settled frame compares it without touching the chunk.
            internal int    Order;

            // In _nodes. False once Forget has returned it to the pool.
            internal bool   Alive;
        }

        readonly SurfaceDef          _surface;
        readonly RootQuad[]          _roots;
        readonly LodMath             _lod;
        readonly GenerationScheduler _scheduler;
        readonly ChunkPool           _pool;
        readonly int                 _maxResident;

        // The tree. Its iteration order decides the order nodes are released in and collapsible
        // groups gathered in, and so which of two equally distant groups is evicted first; it
        // depends only on the sequence of inserts and removes, which step 3 left as it was.
        readonly Dictionary<NodeId, NodeState> _nodes   = new Dictionary<NodeId, NodeState>();
        readonly Stack<NodeState>              _free    = new Stack<NodeState>();
        readonly List<NodeState>               _scratch = new List<NodeState>();

        // The sibling groups the budget pass may collapse, gathered once per over-budget
        // frame. A field rather than a local so it keeps its capacity and the frame path
        // stays allocation-free; see EvictToBudget.
        readonly List<NodeState>               _collapsible = new List<NodeState>();

        // Double-buffered so a visibility change is a walk over the nodes visible last frame and
        // this frame, not over every chunk. Swapped by reference at the end of each frame; never
        // reallocated. A record's stamps and Shown say which of the two it is in, so neither list
        // is ever searched.
        List<NodeState> _visibleNow  = new List<NodeState>();
        List<NodeState> _visiblePrev = new List<NodeState>();
        int             _shownCount;

        // This Run's number, for the stamps. 0 until the first Run.
        int     _frame;

        // How many distinct nodes Want has seen this Run. When it equals _nodes.Count every node
        // was wanted, and ReleaseUnwanted has nothing to find (M6a, step 6).
        int     _wantedThisFrame;

        double3 _camera;
        bool    _budgetWarned;
        bool    _reliefWarned;

        // The worst of each overrun this session, for ReportWorstOverruns. The warnings fire on
        // the first overrun, and the first is rarely the worst -- a retune sized from it falls
        // short (CLAUDE.md records the case that showed it).
        int     _peakWanted;
        double  _worstReliefExcess;   // (half-relief - allowance) / node size; scale-free
        int     _worstReliefDepth;
        double  _worstReliefHalf;

        // Resident chunks by kind (ocean-a), and the tally at the frame their vertex memory peaked:
        // a Coast chunk holds two grids, the others one, so the peak in chunks is not the peak in
        // memory. Kept as chunks arrive and go, in OnChunkReady and Forget (M6a, step 6); until
        // then CountResident walked every node each frame for them, 0.27 ms at Earth's working set
        // in IL2CPP. Plain fields, so the frame path stays allocation-free.
        int _residentLand, _residentCoast, _residentOcean;
        int _peakLand, _peakCoast, _peakOcean;

        public int ResidentCount => _residentLand + _residentCoast + _residentOcean;
        public int ResidentLand  => _residentLand;
        public int ResidentCoast => _residentCoast;
        public int ResidentOcean => _residentOcean;

        // The grids resident chunks hold, a Coast chunk's two counted: what their vertex memory
        // scales with, ChunkMeshLayout.VertexCount(R) x TerrainVertex.SizeInBytes a grid.
        public static int GridCount(int land, int coast, int ocean) => land + 2 * coast + ocean;
        public int VisibleCount  => _shownCount;
        public int WantedCount   => _nodes.Count;

        // How near the camera has come to ground still drawn coarse, as a share of the distance it should have turned
        // finer at: 1 with nothing late, 0 inside such a node. The share means the same at every depth, so it is one
        // number for how far the tree is behind, whatever the camera's height. The fly camera slows by it.
        public double Reach { get; private set; } = 1.0;

        public LodSelector(in SurfaceDef surface, RootQuad[] roots, in LodMath lod,
                           GenerationScheduler scheduler, ChunkPool pool, int maxResidentChunks)
        {
            _surface     = surface;
            _roots       = roots;
            _lod         = lod;
            _scheduler   = scheduler;
            _pool        = pool;
            _maxResident = maxResidentChunks;
        }

        // -- The frame -------------------------------------------------------

        // The camera in absolute world space, as the LOD sees it: already flattened by the
        // LodMath's Vertical (LodVertical.MapPoint), because the shader has to measure from the
        // same point and TerrainRoot pushes it there. With the identity it is the camera.
        public void Run(double3 cameraWorldPosition)
        {
            _camera = cameraWorldPosition;
            _frame++;
            _wantedThisFrame = 0;
            Reach = 1.0;

            // The descent also gathers the visible set (M6a, step 6), which is what AssignVisible
            // found by a second walk, one dictionary lookup a node: 0.79 ms at Earth's working set
            // in IL2CPP, 1.0 in Mono.
            s_Descend.Begin();
            _visibleNow.Clear();

            for (int q = 0; q < _roots.Length; q++)
                Descend(new NodeId(q, 0, 0, 0), 0);
            s_Descend.End();

            s_Release.Begin();
            ReleaseUnwanted();
            s_Release.End();

            s_Evict.Begin();
            bool evicted = EvictToBudget();
            RecordPeakKinds();
            s_Evict.End();

            // A collapse forgets four nodes the descent may have chosen and gives their parent back
            // its chunk, so the set is gathered again, by the walk. Eviction is rare. Only then are
            // the chosen records stamped, because the descent drops a subtree's choices when it
            // finds the subtree does not cover, and a stamp left on one would keep it shown.
            s_Assign.Begin();
            if (evicted)
            {
                _visibleNow.Clear();
                for (int q = 0; q < _roots.Length; q++)
                    AssignVisible(new NodeId(q, 0, 0, 0));
            }
            for (int i = 0; i < _visibleNow.Count; i++)
                _visibleNow[i].VisibleFrame = _frame;
            s_Assign.End();

            s_Apply.Begin();
            ApplyVisibility();
            s_Apply.End();
        }

        // One marker a phase of Run (M6a, step 1), so a capture attributes the walk's cost rather
        // than inferring it from how the total scales. Begin/End rather than Auto scopes, because
        // the phases are consecutive statements; neither allocates, and in a non-development build
        // both compile to nothing. ProfilerCaptureExport reports every marker named
        // "LodSelector." or "GenerationScheduler." by phase.
        static readonly ProfilerMarker s_Descend = new ProfilerMarker("LodSelector.Descend");
        static readonly ProfilerMarker s_Release = new ProfilerMarker("LodSelector.ReleaseUnwanted");
        static readonly ProfilerMarker s_Evict   = new ProfilerMarker("LodSelector.EvictToBudget");
        static readonly ProfilerMarker s_Assign  = new ProfilerMarker("LodSelector.AssignVisible");
        static readonly ProfilerMarker s_Apply   = new ProfilerMarker("LodSelector.ApplyVisibility");

        // Returns whether this node's subtree covers its own area this frame -- either the
        // node itself is resident, or all four children are (recursively) covered. The
        // caller uses that to decide whether it may hand over.
        //
        // It also appends the subtree's visible records to _visibleNow, in the order AssignVisible
        // visits them: the children's when all four cover, and otherwise this node alone, if it is
        // resident. A subtree that turns out not to cover has its choices cut off again.
        bool Descend(NodeId node, int depth)
        {
            // The record stays valid through the recursion below: only Forget recycles one, and it
            // runs after the descent.
            var    state = Want(node);
            double dist  = state.Distance;
            bool split = _lod.ShouldSplit(dist, depth, state.HasChildren);
            state.HasChildren = split;
            bool resident = HasChunk(state);

            if (!split)
            {
                Preload(node, depth, dist);
                if (resident) _visibleNow.Add(state);
                return resident;
            }

            // Deliberately non-short-circuiting: every child must be visited, or the three
            // after the first unready one never get requested and the swap never completes.
            int  mark = _visibleNow.Count;
            bool childrenCovered = true;
            for (int i = 0; i < 4; i++)
                childrenCovered &= Descend(node.Child(i), depth + 1);

            // The atomic swap. Only when all four children are there does this node step
            // aside; until then it keeps drawing and the children stay hidden. There is
            // never a frame with both, and never a frame with a hole.
            if (childrenCovered)
            {
                state.SplitFrame = _frame;
                return true;
            }

            Reach = math.min(Reach, dist / _lod.SplitDistance(depth));
            if (_visibleNow.Count > mark) _visibleNow.RemoveRange(mark, _visibleNow.Count - mark);
            if (resident) _visibleNow.Add(state);
            return resident;
        }

        // Whether a record holds a chunk, by reference. Unity's overloaded == asks the engine
        // whether the object is alive, which cost a call a node in every pass over the working set.
        // During play a chunk is never destroyed, only returned to the pool, so the two agree;
        // teardown, where they may not, keeps the engine's test.
        static bool HasChunk(NodeState state) => !ReferenceEquals(state.Chunk, null);

        // Children are requested before the parent splits, so the swap usually has nothing
        // to wait for.
        //
        // The test is on the PARENT's own distance against its own PreloadDistance, and the
        // shape of that is not incidental. M3a shipped it the other way round -- each child's
        // distance against PreloadDistance(depth + 1) -- and it never once fired. Preload runs
        // only on a node that did *not* split, so its distance is already at or beyond
        // SplitDistance(depth); a child's bounding sphere is contained in its parent's, so
        // NodeDistance(child) >= NodeDistance(node); and PreloadDistance(depth + 1) works out
        // to PreloadFactor / 2 of SplitDistance(depth), which at the default 1.5 is 0.75 of a
        // threshold the parent has already exceeded. The condition was unsatisfiable, so every
        // subdivision in the world waited on four cold chunks and the atomic swap held the
        // parent at coarse LOD for the whole of it.
        // LodSelectorTests.ChildrenAreRequestedBeforeTheParentSplits pins the fixed form.
        //
        // All four children go together, unconditionally. The swap is atomic, so three of four
        // buys nothing; only the scheduling *priority* is per child, which is why the distance
        // is still measured individually below.
        void Preload(NodeId node, int depth, double distance)
        {
            if (depth >= _lod.MaxDepth) return;
            if (distance >= _lod.PreloadDistance(depth)) return;

            for (int i = 0; i < 4; i++) Want(node.Child(i));
        }

        // Marks a node wanted this frame, creating it if it is new, and returns its state with this
        // frame's distance. A new node's sphere is its unpadded one: it has no heights yet.
        NodeState Want(NodeId node)
        {
            bool known = _nodes.TryGetValue(node, out var state);
            if (!known)
            {
                state = Acquire(node);
                _nodes.Add(node, state);
            }
            if (state.WantedFrame != _frame) _wantedThisFrame++;
            state.WantedFrame = _frame;

            // The distance is refreshed every frame even for a node that already exists: it is
            // what the budget pass sorts on, and a stale one would evict by where the camera
            // used to be.
            double distance = LodMath.SphereDistance(state.Sphere, _camera);
            state.Distance  = distance;

            // A resident node has nothing to queue, and that is most of them.
            if (HasChunk(state)) return state;

            // distance / node size, so near-and-coarse outranks far-and-fine -- which is the
            // ordering the scheduler's heap exists to serve. Nominal size, like every other
            // depth-derived quantity here.
            double priority = distance / _lod.NominalSize(node.Depth);

            // A new node is queued, and a known one still waiting to be built is re-priced. Pricing
            // a node once, when it is first sighted, is the same staleness one step earlier: the
            // preload margin enters a node at PreloadFactor * SplitFactor node sizes and by the
            // time the camera arrives it is the node the tree is waiting on, but the heap still
            // holds the number it was requested with. It then generates after every entry whose
            // own stale priority is smaller, and the atomic swap holds the parent at coarse LOD for
            // the whole of it -- the exact latency preload exists to remove, and invisible to every
            // test here because the tree still converges and coverage stays complete.
            //
            // Only while the node has no chunk (above): a resident node needs nothing built, and
            // skipping it is also what keeps the steady-state frame free of heap traffic.
            _scheduler.Enqueue(node, priority);
            return state;
        }

        // A record for a new node, from the pool when it has one, with every field reset: a
        // recycled record carries a forgotten node's state, and a HasChildren left set would hand
        // the new node that node's hysteresis. Its sphere is the unpadded one, as it has no heights.
        NodeState Acquire(NodeId node)
        {
            var state = _free.Count > 0 ? _free.Pop() : new NodeState();
            state.Id           = node;
            state.Chunk        = null;
            state.Kind         = ChunkKind.Land;
            state.HasChildren  = false;
            state.MinHeight    = 0f;
            state.MaxHeight    = 0f;
            state.Distance     = 0.0;
            state.Sphere       = SphereOf(node, 0f, 0f);
            state.WantedFrame  = 0;
            state.SplitFrame   = 0;
            state.VisibleFrame = 0;
            state.Shown        = false;
            state.Alive        = true;
            return state;
        }

        // Nodes that stopped being wanted are cancelled and their chunks returned. This is
        // the other half of the orphan-chunk fix: the scheduler drops results nobody wants,
        // but only if something tells it they are no longer wanted.
        //
        // When Want saw every node this frame there is nothing to release, which is most frames
        // once the tree has settled, and the walk over the dictionary is skipped. Otherwise the
        // walk is the one it always was, so the release order is too.
        void ReleaseUnwanted()
        {
            if (_wantedThisFrame == _nodes.Count) return;
            _scratch.Clear();
            foreach (var kv in _nodes)
                if (kv.Value.WantedFrame != _frame) _scratch.Add(kv.Value);

            for (int i = 0; i < _scratch.Count; i++) Forget(_scratch[i]);
            _scratch.Clear();
        }

        // Drops a node and returns its record to the pool. A forgotten record may still sit in
        // _visiblePrev, which ApplyVisibility skips by Alive; no Want can take it back before then.
        void Forget(NodeState state)
        {
            _scheduler.Cancel(state.Id);
            if (HasChunk(state))
            {
                CountOut(state.Kind);
                _pool.Release(state.Chunk);
            }

            _nodes.Remove(state.Id);
            if (state.Shown) _shownCount--;
            state.Chunk = null;
            state.Shown = false;
            state.Alive = false;
            _free.Push(state);
        }

        // -- Resident budget -------------------------------------------------

        // MaxResidentChunks counts every chunk that exists, hidden parents included -- they
        // hold a mesh and a GameObject whether or not they are drawn. Returns whether it collapsed
        // anything, which Run needs to know to gather the visible set again.
        bool EvictToBudget()
        {
            if (_nodes.Count > _peakWanted) _peakWanted = _nodes.Count;
            if (_maxResident <= 0) return false;

            WarnIfTheBudgetIsBelowTheWorkingSet();
            if (ResidentCount <= _maxResident) return false;

            // The collapsible groups are gathered in ONE pass and then drained furthest-first.
            //
            // Re-scanning every resident node after each collapse is what made this O(n^2),
            // and each probe called NodeDistance -- five trigonometric surface evaluations --
            // so a twenty-group eviction at the shipped working set cost on the order of a
            // hundred thousand of them in a single frame, against a 2 ms budget. Distances now
            // come from NodeState, where Descend put them earlier this frame.
            //
            // Gathering once is safe because collapses cannot invalidate each other. A
            // candidate's four children are leaves (IsCollapsible requires it), so no candidate
            // is another candidate's child, and no candidate's children or grandchildren belong
            // to another candidate. The set only ever loses the entry that is taken.
            //
            // What is deliberately given up is the cascade *within* one frame: a node that
            // becomes collapsible only because its own children have just gone is picked up by
            // the next frame's pass. That costs a frame of being marginally over budget and
            // saves rebuilding the candidate set.
            _collapsible.Clear();
            foreach (var kv in _nodes)
                if (HasChunk(kv.Value) && IsCollapsible(kv.Key)) _collapsible.Add(kv.Value);

            bool evicted = false;
            while (ResidentCount > _maxResident && _collapsible.Count > 0)
            {
                int best = 0;
                for (int i = 1; i < _collapsible.Count; i++)
                    if (_collapsible[i].Distance > _collapsible[best].Distance)
                        best = i;

                // Forget counts the four chunks out of the tallies, so ResidentCount is current.
                Collapse(_collapsible[best]);
                _collapsible[best] = _collapsible[_collapsible.Count - 1];
                _collapsible.RemoveAt(_collapsible.Count - 1);
                evicted = true;
            }

            _collapsible.Clear();
            return evicted;
        }

        // The budget is too small when the *wanted set* does not fit in it, and that is what
        // to test -- not what eviction managed to do about it.
        //
        // _nodes is exactly the set this frame wants resident: ReleaseUnwanted has already
        // dropped everything else, and every entry left is a node Descend or Preload asked
        // for. So _nodes.Count > _maxResident says the selector is about to evict chunks it
        // will ask for again next frame: build, evict, rebuild, forever, at a full Burst job
        // and mesh upload each time.
        //
        // The previous test -- over budget *and* nothing could be collapsed -- could not fire
        // in the case it was written for. A tree deep enough to overrun its budget always has
        // a collapsible sibling group somewhere, so the collapse succeeded, the count came
        // back under budget, and both halves of the condition went false while the churn ran
        // on in silence. Only a budget below the six root quads ever reached it.
        //
        // Warn-once, and the working-set size is the number worth printing: it is what
        // MaxResidentChunks has to clear. Once is also too few, because the first frame over
        // budget is rarely the largest working set the session reaches, and sizing the budget
        // from it leaves the churn in place. So the peak is tracked every frame, in
        // EvictToBudget, and reported at Dispose whether or not this ever fired.
        void WarnIfTheBudgetIsBelowTheWorkingSet()
        {
            if (_budgetWarned || _nodes.Count <= _maxResident) return;

            _budgetWarned = true;
            Debug.LogWarning(
                $"[LodSelector] this LOD configuration wants {_nodes.Count} chunks resident from " +
                $"here ({ResidentCount} built so far) against a budget of {_maxResident}. Chunks " +
                "the camera still needs will be evicted and rebuilt every frame, at a full " +
                "generation job each. Raise MaxResidentChunks above the working set, or lower " +
                "MaxDepth, SplitFactor or PreloadFactor to shrink it. The peak working set is " +
                "reported when the terrain shuts down.");
        }

        // The other half of both warnings: the worst each overrun reached, once the session is
        // over and the number is final. Only once -- Dispose clears the state it reads.
        //
        // The peak working set is reported every session, not only one that overran: it is the
        // number a budget is sized from, and a session that stayed under budget is exactly the
        // one that says how far under. A warning when it overran, a plain log when it did not.
        void ReportWorstOverruns()
        {
            if (_budgetWarned)
                Debug.LogWarning(
                    $"[LodSelector] the working set peaked at {_peakWanted} chunks this session, " +
                    $"against a budget of {_maxResident}. Size MaxResidentChunks from this peak, " +
                    "not from the first frame over budget.");
            else if (_peakWanted > 0)
                Debug.Log(
                    $"[LodSelector] the working set peaked at {_peakWanted} chunks this session" +
                    (_maxResident > 0 ? $", under the budget of {_maxResident}." : " (no budget set)."));

            // With an ocean, what the water costs in vertex memory, at its peak. A session with no
            // water chunk -- every scene without an ocean -- reports nothing new.
            if (_peakCoast + _peakOcean > 0)
            {
                int    grids = GridCount(_peakLand, _peakCoast, _peakOcean);
                double bytes = (double)ChunkMeshLayout.VertexCount(_pool.Resolution) * UnsafeUtility.SizeOf<TerrainVertex>();
                int    total = _peakLand + _peakCoast + _peakOcean;
                Debug.Log(
                    $"[LodSelector] at the session's peak vertex memory {total} chunks were resident: " +
                    $"Land {_peakLand}, Coast {_peakCoast}, Ocean {_peakOcean}. Their {grids} grids hold " +
                    $"{grids * bytes / 1048576.0:F1} MB of vertices, against {total * bytes / 1048576.0:F1} MB " +
                    "for the same chunks with no water.");
            }

            if (_reliefWarned)
            {
                double allowed = _lod.MaxHalfRelief(_worstReliefDepth);
                Debug.LogWarning(
                    $"[LodSelector] the roughest terrain this session was at depth {_worstReliefDepth}: " +
                    $"a half-relief of {_worstReliefHalf:F2} m{FlattenedNote()} where this configuration allows " +
                    $"{allowed:F2} m (node size {_lod.NominalSize(_worstReliefDepth):F2} m). Retune " +
                    "against this chunk, not the first one to overrun.");
            }
        }

        // The tallies, kept by kind. A chunk is counted in when a record takes it, by the kind
        // GenerationScheduler.Upload gave it before handing it over, and out by the kind the record
        // kept. LodSelectorTests.SelectionMatchesTheReferenceSelector holds them to a recount.
        void CountIn(ChunkKind kind)
        {
            switch (kind)
            {
                case ChunkKind.Coast: _residentCoast++; break;
                case ChunkKind.Ocean: _residentOcean++; break;
                default:              _residentLand++;  break;
            }
        }

        void CountOut(ChunkKind kind)
        {
            switch (kind)
            {
                case ChunkKind.Coast: _residentCoast--; break;
                case ChunkKind.Ocean: _residentOcean--; break;
                default:              _residentLand--;  break;
            }
        }

        // Keeps the tally of the frame the resident chunks' grids peaked, once eviction is done.
        void RecordPeakKinds()
        {
            if (GridCount(_residentLand, _residentCoast, _residentOcean) > GridCount(_peakLand, _peakCoast, _peakOcean))
            {
                _peakLand = _residentLand; _peakCoast = _residentCoast; _peakOcean = _residentOcean;
            }
        }

        // Eviction takes complete sibling groups of four, never a lone node: evicting one
        // child leaves a quarter of the parent's area uncovered, which is a hole rather than
        // a coarser LOD. The parent is already resident, so the collapse is instant.
        bool IsCollapsible(NodeId parent)
        {
            for (int i = 0; i < 4; i++)
            {
                var child = parent.Child(i);
                if (!_nodes.TryGetValue(child, out var state) || !HasChunk(state)) return false;

                // A child with descendants of its own cannot go without orphaning them.
                for (int j = 0; j < 4; j++)
                    if (_nodes.ContainsKey(child.Child(j))) return false;
            }
            return true;
        }

        // IsCollapsible has checked that all four children are in _nodes.
        void Collapse(NodeState parent)
        {
            for (int i = 0; i < 4; i++) Forget(_nodes[parent.Id.Child(i)]);

            parent.HasChildren = false;
            parent.SplitFrame  = 0;   // so the visibility pass draws the parent instead
        }

        // -- Visibility ------------------------------------------------------

        // The visible set by a walk of its own, for a frame that collapsed a group; Descend gathers
        // it on every other frame. One lookup a node visited. A node split and covered this frame
        // has all four children in _nodes, since Descend wanted them and only an unwanted node or a
        // collapsed group's children are forgotten, and Collapse clears the parent's stamp. Run
        // stamps what it chose.
        void AssignVisible(NodeId node)
        {
            if (!_nodes.TryGetValue(node, out var state)) return;

            if (state.SplitFrame == _frame)
            {
                for (int i = 0; i < 4; i++) AssignVisible(node.Child(i));
                return;
            }

            if (HasChunk(state)) _visibleNow.Add(state);
        }

        // Where a chunk comes in the drawing: nearest first, eight steps to every doubling of the
        // distance, from 1 at a metre or less. The steps are the float's exponent and its top three
        // mantissa bits, which rise with the distance.
        //
        // Unity's own front-to-back order is too coarse for this terrain: the near chunks are all
        // equally near to it, and it then draws them in an order that reverses from one Rebuild to the
        // next. In the bad one the ground hides behind ground already shaded, up to 1.5 ms of GPU time
        // at 1080p on Earth, and the first build after loading is a bad one.
        //
        // Ground is from 1 up, so the trees, rocks and grass, at 0, are still drawn before the ground
        // they hide. An Ocean chunk is below 0. Its water is in the blended queue, drawn furthest first,
        // but it is deeper than _ShoreFadeDepth everywhere and so opaque, and every wave behind a wave
        // was shaded and then hidden: up to 9 ms low over the sea. Being below 0 it comes before the
        // water that does blend, a Coast chunk's, which stays at 0 to be drawn furthest first over it.
        public static int DrawOrder(ChunkKind kind, double distance)
        {
            if (kind == ChunkKind.Coast) return 0;
            int near = 1 + math.max(0, (math.asint((float)distance) >> 20) - (127 << 3));
            return kind == ChunkKind.Ocean ? near - OceanFirst : near;
        }

        // More than any distance's place, so that the furthest Ocean chunk is still below 0.
        const int OceanFirst = 1024;

        // What travels with the chunks (M7d), told of each one shown and hidden; null for none.
        public IChunkContent Content { get; set; }

        // What the two set differences did, by walking the two lists. Last frame's list, first:
        // a record still shown and not chosen this frame is hidden, and a forgotten one, whose
        // chunk the pool already has, skipped. Then this frame's: one not yet shown is shown. A
        // record's Shown is false where it had left the old set, so the same chunks change state.
        // The second walk also gives each chunk its place in the drawing.
        void ApplyVisibility()
        {
            for (int i = 0; i < _visiblePrev.Count; i++)
            {
                var s = _visiblePrev[i];
                if (!s.Alive || !s.Shown || s.VisibleFrame == _frame) continue;
                if (HasChunk(s))
                {
                    s.Chunk.gameObject.SetActive(false);
                    Content?.Hide(s.Chunk);
                }
                s.Shown = false;
            }

            for (int i = 0; i < _visibleNow.Count; i++)
            {
                var s = _visibleNow[i];
                int order = DrawOrder(s.Kind, s.Distance);
                if (order != s.Order && HasChunk(s))
                {
                    s.Chunk.SetDrawOrder(order);
                    s.Order = order;
                }
                if (s.Shown) continue;
                if (HasChunk(s))
                {
                    s.Chunk.gameObject.SetActive(true);
                    Content?.Show(s.Chunk);
                }
                s.Shown = true;
            }

            _shownCount = _visibleNow.Count;
            (_visiblePrev, _visibleNow) = (_visibleNow, _visiblePrev);
        }

        // -- Bookkeeping -----------------------------------------------------

        // Chunks arrive hidden and stay that way until the next Run decides otherwise. The
        // selector runs before the scheduler each frame, so a chunk landing now is shown at
        // most one frame later -- which costs a frame of latency and buys the guarantee that
        // a child is never drawn on top of the parent it is replacing.
        public void OnChunkReady(GenerationScheduler.Result result)
        {
            if (!_nodes.TryGetValue(result.Node, out var state))
            {
                // Nothing wants it any more. The scheduler's own "still wanted" check should
                // have caught this; releasing rather than leaking is the belt to its braces.
                _pool.Release(result.Chunk);
                return;
            }

            if (HasChunk(state))
            {
                CountOut(state.Kind);
                if (!ReferenceEquals(state.Chunk, result.Chunk)) _pool.Release(state.Chunk);
            }

            result.Chunk.gameObject.SetActive(false);
            if (state.Shown)
            {
                state.Shown = false;
                _shownCount--;
                Content?.Hide(result.Chunk);
            }

            state.Chunk     = result.Chunk;
            state.Kind      = result.Chunk.Kind;
            state.Order     = int.MinValue;
            CountIn(state.Kind);
            state.MinHeight = result.MinHeight;
            state.MaxHeight = result.MaxHeight;
            state.Sphere    = SphereOf(result.Node, result.MinHeight, result.MaxHeight);

            WarnIfTerrainIsTooRoughToCloseBoundaries(result);
        }

        // The terrain half of the LOD boundary budget, checked against terrain that exists.
        //
        // LodMath.MaxMorphStartFraction spends that budget on geometry -- node size spread and
        // hysteresis -- and Create refuses a configuration whose geometry alone overruns it.
        // Terrain draws on the same budget, because a node's bounding sphere is widened by half
        // its relief, but it cannot be checked at Create time: the relief of an fbm at a given
        // scale is a property of the noise, and an analytic bound safe across every persistence
        // runs several times the truth and would refuse worlds that are fine. So it is checked
        // here, against every chunk as it arrives: a warning on the first that overruns, so the
        // problem shows up at once, and the worst one reported at Dispose, because that is the
        // one a retune has to clear.
        //
        // A warning rather than a throw for the same reason it is not in Create: the bound is a
        // worst case over a whole face, the excess is usually small, and skirts cover a good
        // deal of it. What it costs when it is exceeded is a hairline seam along LOD boundaries
        // in the roughest terrain, which is worth knowing about and is very easy to misdiagnose.
        //
        // The relief judged is the one NodeDistance pads with: flattened by LodMath.Vertical, so
        // with a LodVerticalScale below 1 the figures reported are the flattened half-relief, the
        // true one times that scale.
        void WarnIfTerrainIsTooRoughToCloseBoundaries(in GenerationScheduler.Result result)
        {
            int    depth   = result.Node.Depth;
            double half    = _lod.Vertical.MapRelief(0.5 * (result.MaxHeight - result.MinHeight));
            double allowed = _lod.MaxHalfRelief(depth);
            if (half <= allowed) return;

            // Measured against node size rather than as a ratio to the allowance, which can
            // be zero or negative: a configuration with no room for terrain at a depth is a
            // real answer (MaxHalfRelief), and every chunk there overruns it.
            double excess = (half - allowed) / _lod.NominalSize(depth);
            if (excess > _worstReliefExcess)
            {
                _worstReliefExcess = excess;
                _worstReliefDepth  = depth;
                _worstReliefHalf   = half;
            }

            if (_reliefWarned) return;

            _reliefWarned = true;
            Debug.LogWarning(
                $"[LodSelector] terrain at depth {depth} has a half-relief of " +
                $"{half:F2} m{FlattenedNote()} where this configuration allows {allowed:F2} m " +
                $"(node size {_lod.NominalSize(depth):F2} m). LOD boundaries in the " +
                "roughest terrain may not close: the coarse side can begin morphing before the " +
                "fine side has finished, leaving a hairline seam that skirts will mostly, but " +
                "not always, cover. Lower MorphStartFraction or LodVerticalScale, raise " +
                "SplitFactor, lower HysteresisFactor, or reduce HeightScale or MaxDepth. See " +
                "LodMath.MaxHalfRelief. This is the first chunk to overrun, not the worst; the " +
                "worst is reported when the terrain shuts down.");
        }

        // Warning text only, so its allocation is no concern.
        string FlattenedNote() => _lod.Vertical.IsIdentity ? ""
            : $" as the LOD sees it, at LodVerticalScale {_lod.Vertical.Scale:G3}";

        // The bounding sphere, padded by the node's relief once it has been built. The arithmetic,
        // and why the pad moves the sphere rather than inflating it, live in LodMath.Sphere, whose
        // distance is LodMath.NodeDistance, which WorkingSetTests calls too. A node not yet built
        // has no height range, and zeros leave the sphere unpadded.
        LodMath.NodeSphere SphereOf(NodeId node, float minHeight, float maxHeight)
            => LodMath.Sphere(_surface, _roots[node.Quad], node, minHeight, maxHeight, _lod.Vertical);
        // Play-mode teardown. The pool destroys the meshes; this only drops the references,
        // so a domain reload does not find a half-populated tree.
        public void Dispose()
        {
            ReportWorstOverruns();
            _budgetWarned      = false;
            _reliefWarned      = false;
            _peakWanted        = 0;
            _worstReliefExcess = 0.0;
            _residentLand = _residentCoast = _residentOcean = 0;
            _peakLand     = _peakCoast     = _peakOcean     = 0;

            // _frame is left counting, so no stamp a pooled record keeps can match a later Run.
            foreach (var kv in _nodes)
            {
                var state = kv.Value;
                if (state.Chunk != null) _pool.Release(state.Chunk);
                state.Chunk = null;
                state.Shown = false;
                state.Alive = false;
                _free.Push(state);
            }

            _nodes.Clear();
            _visibleNow.Clear();
            _visiblePrev.Clear();
            _shownCount = 0;
        }

        // -- Test and debug access -------------------------------------------

        public bool TryGetState(NodeId node, out NodeState state) => _nodes.TryGetValue(node, out state);

        // The tree by depth, for the debug overlay (M6b, step 1): how many nodes each depth wants,
        // holds a chunk for and shows. A walk over every node, so only when the overlay asks, a
        // few times a second; it allocates nothing. Each array needs a slot for every depth to
        // MaxDepth; the counts in it are replaced.
        public void CountByDepth(int[] wanted, int[] resident, int[] visible)
        {
            System.Array.Clear(wanted, 0, wanted.Length);
            System.Array.Clear(resident, 0, resident.Length);
            System.Array.Clear(visible, 0, visible.Length);
            foreach (var kv in _nodes)
            {
                int d = kv.Key.Depth;
                wanted[d]++;
                if (HasChunk(kv.Value)) resident[d]++;
                if (kv.Value.Shown)     visible[d]++;
            }
        }
        // The drawn chunks that collide (M6c), appended to into, which the caller owns and clears:
        // what the NavMesh hook builds from. A walk over the drawn set alone; nothing allocates once
        // the list has grown to it.
        public void GatherDrawnColliders(List<TerrainChunk> into)
        {
            for (int i = 0; i < _visiblePrev.Count; i++)
            {
                var s = _visiblePrev[i];
                if (s.Alive && s.Shown && HasChunk(s) && s.Chunk.HasCollider) into.Add(s.Chunk);
            }
        }

        // How many drawn chunks collide, for the debug overlay. The same walk.
        public int CountColliders()
        {
            int n = 0;
            for (int i = 0; i < _visiblePrev.Count; i++)
            {
                var s = _visiblePrev[i];
                if (s.Alive && s.Shown && HasChunk(s) && s.Chunk.HasCollider) n++;
            }
            return n;
        }

        public bool IsVisible(NodeId node)  => _nodes.TryGetValue(node, out var s) && s.Shown;
        public bool IsResident(NodeId node) => _nodes.TryGetValue(node, out var s) && s.Chunk != null;

        // Allocates an iterator; for tests and debug overlays only, never the frame path.
        public IEnumerable<NodeId> ResidentNodes()
        {
            foreach (var kv in _nodes)
                if (kv.Value.Chunk != null) yield return kv.Key;
        }

        // Every node wanted this frame, built or not. Same caveat.
        public IEnumerable<NodeId> WantedNodes() => _nodes.Keys;
    }
}
