using System.Collections.Generic;
using Unity.Mathematics;
using Sonoma.Core.Quadtree;
using Sonoma.Core.Rendering;
using Sonoma.Core.Surface;

namespace Sonoma.Tests
{
    // LodSelector's selection as M6a step 2 left it (ed4eb98), before step 3 pooled its records and
    // replaced its sets with frame stamps: struct states written back, and HashSets for the wanted
    // nodes, the covered splits and the two visible sets.
    //
    // A shadow. It makes every decision the selector makes and has none of its side effects: it
    // enqueues nothing, cancels nothing, releases no chunk and shows none. So it can run beside the
    // real selector, on the same scheduler's results, and LodSelectorTests compares the two frame
    // by frame: the same nodes in the same dictionary order, the same states, the same visible set,
    // and the real chunks active exactly where this says visible. That is M6a's first ground rule,
    // selection does not change, checked directly rather than through the pinned counts.
    //
    // Frozen. Never edit it to follow LodSelector: a change to selection that is meant should fail
    // the comparison, and then this is replaced, deliberately, with the reason recorded.
    sealed class ReferenceSelector
    {
        public struct State
        {
            public TerrainChunk       Chunk;
            public bool               HasChildren;
            public float              MinHeight, MaxHeight;
            public double             Distance;
            public LodMath.NodeSphere Sphere;
        }

        readonly SurfaceDef _surface;
        readonly RootQuad[] _roots;
        readonly LodMath    _lod;
        readonly int        _maxResident;

        public readonly Dictionary<NodeId, State> Nodes = new Dictionary<NodeId, State>();
        readonly HashSet<NodeId> _wanted      = new HashSet<NodeId>();
        readonly HashSet<NodeId> _frameSplit  = new HashSet<NodeId>();
        readonly List<NodeId>    _scratch     = new List<NodeId>();
        readonly List<NodeId>    _collapsible = new List<NodeId>();
        HashSet<NodeId>          _visibleNow  = new HashSet<NodeId>();

        // What LodSelector's _visiblePrev held: the visible set, as of the last Run, less any node
        // forgotten or given a new chunk since.
        public HashSet<NodeId> Visible { get; private set; } = new HashSet<NodeId>();
        public int ResidentCount { get; private set; }

        double3 _camera;

        public ReferenceSelector(in SurfaceDef surface, RootQuad[] roots, in LodMath lod, int maxResidentChunks)
        {
            _surface     = surface;
            _roots       = roots;
            _lod         = lod;
            _maxResident = maxResidentChunks;
        }

        public void Run(double3 camera)
        {
            _camera = camera;
            _wanted.Clear();
            _frameSplit.Clear();
            _visibleNow.Clear();

            for (int q = 0; q < _roots.Length; q++) Descend(new NodeId(q, 0, 0, 0), 0);
            ReleaseUnwanted();
            EvictToBudget();
            for (int q = 0; q < _roots.Length; q++) AssignVisible(new NodeId(q, 0, 0, 0));

            (Visible, _visibleNow) = (_visibleNow, Visible);
        }

        bool Descend(NodeId node, int depth)
        {
            var    state = Want(node);
            double dist  = state.Distance;
            bool split = _lod.ShouldSplit(dist, depth, state.HasChildren);
            if (split != state.HasChildren)
            {
                state.HasChildren = split;
                Nodes[node] = state;
            }

            if (!split)
            {
                if (depth < _lod.MaxDepth && dist < _lod.PreloadDistance(depth))
                    for (int i = 0; i < 4; i++) Want(node.Child(i));
                return state.Chunk != null;
            }

            bool childrenCovered = true;
            for (int i = 0; i < 4; i++)
                childrenCovered &= Descend(node.Child(i), depth + 1);

            if (childrenCovered)
            {
                _frameSplit.Add(node);
                return true;
            }
            return state.Chunk != null;
        }

        State Want(NodeId node)
        {
            _wanted.Add(node);
            if (!Nodes.TryGetValue(node, out var state)) state = new State { Sphere = SphereOf(node, 0f, 0f) };
            state.Distance = LodMath.SphereDistance(state.Sphere, _camera);
            Nodes[node] = state;
            return state;
        }

        void ReleaseUnwanted()
        {
            _scratch.Clear();
            foreach (var kv in Nodes)
                if (!_wanted.Contains(kv.Key)) _scratch.Add(kv.Key);
            for (int i = 0; i < _scratch.Count; i++) Forget(_scratch[i]);
        }

        void Forget(NodeId node)
        {
            Nodes.Remove(node);
            _frameSplit.Remove(node);
            _visibleNow.Remove(node);
            Visible.Remove(node);
        }

        void EvictToBudget()
        {
            ResidentCount = CountResident();
            if (_maxResident <= 0 || ResidentCount <= _maxResident) return;

            _collapsible.Clear();
            foreach (var kv in Nodes)
                if (kv.Value.Chunk != null && IsCollapsible(kv.Key)) _collapsible.Add(kv.Key);

            bool evicted = false;
            while (ResidentCount > _maxResident && _collapsible.Count > 0)
            {
                int best = 0;
                for (int i = 1; i < _collapsible.Count; i++)
                    if (Nodes[_collapsible[i]].Distance > Nodes[_collapsible[best]].Distance) best = i;

                var parent = _collapsible[best];
                for (int i = 0; i < 4; i++) Forget(parent.Child(i));
                var state = Nodes[parent];
                state.HasChildren = false;
                Nodes[parent] = state;
                _frameSplit.Remove(parent);

                _collapsible[best] = _collapsible[_collapsible.Count - 1];
                _collapsible.RemoveAt(_collapsible.Count - 1);
                ResidentCount -= 4;
                evicted = true;
            }
            if (evicted) ResidentCount = CountResident();
        }

        int CountResident()
        {
            int n = 0;
            foreach (var kv in Nodes) if (kv.Value.Chunk != null) n++;
            return n;
        }

        bool IsCollapsible(NodeId parent)
        {
            for (int i = 0; i < 4; i++)
            {
                var child = parent.Child(i);
                if (!Nodes.TryGetValue(child, out var state) || state.Chunk == null) return false;
                for (int j = 0; j < 4; j++)
                    if (Nodes.ContainsKey(child.Child(j))) return false;
            }
            return true;
        }

        void AssignVisible(NodeId node)
        {
            if (_frameSplit.Contains(node))
            {
                for (int i = 0; i < 4; i++) AssignVisible(node.Child(i));
                return;
            }
            if (Nodes.TryGetValue(node, out var state) && state.Chunk != null) _visibleNow.Add(node);
        }

        // Subscribed to the same scheduler as the real selector, after it.
        public void OnChunkReady(GenerationScheduler.Result result)
        {
            if (!Nodes.TryGetValue(result.Node, out var state)) return;

            Visible.Remove(result.Node);
            state.Chunk     = result.Chunk;
            state.MinHeight = result.MinHeight;
            state.MaxHeight = result.MaxHeight;
            state.Sphere    = SphereOf(result.Node, result.MinHeight, result.MaxHeight);
            Nodes[result.Node] = state;
        }

        LodMath.NodeSphere SphereOf(NodeId node, float minHeight, float maxHeight)
            => LodMath.Sphere(_surface, _roots[node.Quad], node, minHeight, maxHeight, _lod.Vertical);
    }
}
