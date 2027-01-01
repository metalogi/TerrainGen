using System.Collections.Generic;
using Unity.Jobs.LowLevel.Unsafe;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.AI;
using Sonoma.Core.CoordinateSpace;
using Sonoma.Core.Quadtree;

namespace Sonoma.Core.Navigation
{
    // A NavMesh kept round a target on the terrain's colliders (M6c, step 5): the hook a game builds
    // agents' navigation on. It uses only the engine's AI module, not the AI Navigation package.
    //
    // - Sources: TerrainRoot.CollectNavMeshSources, the drawn colliders round the target, so the
    //   NavMesh exists where collision does, at the finest depths, near the camera and the ground.
    // - Rebuilds: NavMeshBuilder.UpdateNavMeshDataAsync into the same data, when the colliders have
    //   changed (TerrainChunk.ColliderVersion) or the target has moved RebuildDistance, at most every
    //   MinInterval seconds, and one at a time.
    // - The frame: built turned to the surface's up at an anchor near the target, because on a planet
    //   or inside a ring world Y is up only at one point. When the target is ReanchorDistance from
    //   the anchor, or the up there has turned ReanchorAngle, a new data is built at the target in its
    //   own frame and swapped in when it is done, so there is never a frame with no NavMesh.
    // - The floating origin: the anchor is an absolute double3, and the data is placed at it against
    //   the current origin whenever it is added, and again after every rebase, so the NavMesh stays on
    //   the ground the world moved. A rebase during a build is applied when the build lands.
    //
    // What it does not do: agents are game code. A NavMeshAgent the origin moves (in
    // WorldOriginSystem.Tracked) has to be warped to its new position after the rebase, or it walks
    // back to where it was.
    //
    // The automatic physics step has to be off (Physics.simulationMode Script), as this project has it:
    // the step waits for the job workers a build occupies, and froze a frame for half a second at nearly
    // every rebuild. Off, frames of 0.3 s were left, because the build's tiles, one job each, were so large
    // that the frame's own jobs found no worker. So the tiles are small here and one worker is left free
    // (TileSize, MaxWorkers), which also builds ten times as fast (M7g, amendment 24).
    //
    // ExecuteAlways only so that OnEnable and OnDisable run in edit mode too, where a test drives it
    // through Tick and its teardown has to take the NavMesh away; it builds by itself only in play.
    [ExecuteAlways]
    public class TerrainNavMesh : MonoBehaviour
    {
        [Tooltip("The terrain to build on; the first in the scene if empty.")]
        public TerrainRoot Terrain;
        [Tooltip("What the NavMesh follows; the camera the world is rebased around if empty.")]
        public Transform Target;
        [Tooltip("The agent type the NavMesh is built for (NavMesh.GetSettingsByID).")]
        public int AgentTypeId = 0;
        [Tooltip("Half the side of the box built round the target, along the ground, in metres.")]
        public float Extent = 64f;
        [Tooltip("Half the height of that box, along the surface's up, in metres.")]
        public float HeightExtent = 64f;
        [Tooltip("How far the target moves before the NavMesh is rebuilt round it, in metres.")]
        public float RebuildDistance = 8f;
        [Tooltip("The least time between two builds, in seconds.")]
        public float MinInterval = 0.25f;
        [Tooltip("How far the target moves from the frame's anchor before a new frame is made, in metres.")]
        public float ReanchorDistance = 2000f;
        [Tooltip("How far the surface's up turns from the frame's before a new frame is made, in degrees.")]
        public float ReanchorAngle = 5f;

        [Tooltip("The side of a tile in voxels (16 to 1024), or 0 for the agent type's own, 256 by default. A tile is one job.")]
        public int TileSize = 64;
        [Tooltip("The most job workers a build may take at once, or 0 for all but one.")]
        public int MaxWorkers = 0;

        // The data drawn now and its frame, and one being built in a new frame, swapped in when done.
        NavMeshData         _data, _pending;
        NavMeshDataInstance _instance;
        double3             _anchor, _pendingAnchor;
        Quaternion          _rotation, _pendingRotation;
        AsyncOperation      _op;
        bool                _placementStale;

        readonly List<NavMeshBuildSource> _sources = new List<NavMeshBuildSource>();
        int     _builtVersion = int.MinValue;
        Vector3 _builtAt;
        float   _builtTime = float.NegativeInfinity;

        // For tests and tools: the data the NavMesh draws now, whether a build is running, and the
        // sources the last build used.
        public NavMeshData Data => _data;
        public bool Building => _op != null && !_op.isDone;
        public int  SourceCount => _sources.Count;
        public int  Builds { get; private set; }            // that have landed
        public float LastBuildSeconds { get; private set; }  // from its start to its landing

        void OnEnable()  => WorldOriginSystem.OriginShifted += OnOriginShifted;
        void OnDisable()
        {
            WorldOriginSystem.OriginShifted -= OnOriginShifted;
            Clear();
        }

        void Update()
        {
            if (Application.isPlaying) Tick(Time.realtimeSinceStartup, synchronous: false);
        }

        // One step: lands a finished build, then starts another if one is due. synchronous builds at
        // once with NavMeshBuilder.UpdateNavMeshData, for tests in edit mode, where Update does not run
        // and an async build would need frames. Returns whether it started a build.
        public bool Tick(float now, bool synchronous)
        {
            if (_op != null)
            {
                if (!_op.isDone) return false;
                _op = null;
                LastBuildSeconds = now - _builtTime;
                Land();
            }

            if (Terrain == null) Terrain = FindAnyObjectByType<TerrainRoot>();
            Transform target = Target != null ? Target
                             : WorldOriginSystem.ActiveCamera != null ? WorldOriginSystem.ActiveCamera.transform : null;
            if (Terrain == null || target == null || Terrain.Settings == null) return false;

            Vector3 at  = target.position;
            double3 abs = WorldOriginSystem.WorldOrigin + new double3(at.x, at.y, at.z);
            Quaternion up = FrameAt(abs);

            bool reanchor = _data == null
                         || math.distance(abs, _anchor) > ReanchorDistance
                         || Quaternion.Angle(up, _rotation) > ReanchorAngle;
            bool due = reanchor
                    || TerrainChunkVersion() != _builtVersion
                    || (at - _builtAt).sqrMagnitude > RebuildDistance * RebuildDistance;
            if (!due || now - _builtTime < MinInterval) return false;

            // Collected first, and the version with them, so a change after this is seen next time.
            _sources.Clear();
            int version = TerrainChunkVersion();
            Terrain.CollectNavMeshSources(at, math.sqrt(2f * Extent * Extent + HeightExtent * HeightExtent), _sources);

            NavMeshData data;
            if (reanchor)
            {
                _pendingAnchor   = abs;
                _pendingRotation = up;
                _pending = new NavMeshData(AgentTypeId) { position = Render(abs), rotation = up };
                data = _pending;
            }
            else data = _data;

            // The box round the target, in the data's own frame.
            Vector3 local = Quaternion.Inverse(data.rotation) * (at - data.position);
            var bounds    = new Bounds(local, new Vector3(2f * Extent, 2f * HeightExtent, 2f * Extent));
            var settings  = NavMesh.GetSettingsByID(AgentTypeId);
            if (TileSize > 0) { settings.overrideTileSize = true; settings.tileSize = TileSize; }
            settings.maxJobWorkers = (uint)(MaxWorkers > 0 ? MaxWorkers : math.max(JobsUtility.JobWorkerCount - 1, 1));

            _builtVersion = version;
            _builtAt      = at;
            _builtTime    = now;
            if (synchronous)
            {
                NavMeshBuilder.UpdateNavMeshData(data, settings, _sources, bounds);
                Land();
            }
            else _op = NavMeshBuilder.UpdateNavMeshDataAsync(data, settings, _sources, bounds);
            return true;
        }

        // A build has finished: a new frame's data replaces the old, and data the origin moved under
        // is placed again.
        void Land()
        {
            Builds++;
            if (_pending != null)
            {
                Remove();
                if (_data != null) DestroyData(_data);
                _data     = _pending;
                _anchor   = _pendingAnchor;
                _rotation = _pendingRotation;
                _pending  = null;
                _placementStale = true;
            }
            if (_placementStale) Place();
        }

        void OnOriginShifted()
        {
            // Never moved while it is being built into: the build's frame is the one it started with.
            if (_op != null && !_op.isDone) { _placementStale = true; return; }
            if (_data != null) Place();
        }

        // Puts the data at its anchor against the current origin, which re-adds it.
        void Place()
        {
            Remove();
            _data.position  = Render(_anchor);
            _data.rotation  = _rotation;
            _instance       = NavMesh.AddNavMeshData(_data);
            _placementStale = false;
        }

        void Remove()
        {
            if (_instance.valid) _instance.Remove();
            _instance = default;
        }

        void Clear()
        {
            Remove();
            if (_data != null)    DestroyData(_data);
            if (_pending != null) DestroyData(_pending);
            _data = _pending = null;
            _op = null;
            _builtVersion = int.MinValue;
            _builtTime    = float.NegativeInfinity;
        }

        Quaternion FrameAt(double3 abs)
        {
            double3 u = Terrain.SurfaceUp(abs);
            return Quaternion.FromToRotation(Vector3.up, new Vector3((float)u.x, (float)u.y, (float)u.z));
        }

        static Vector3 Render(double3 abs)
        {
            double3 r = abs - WorldOriginSystem.WorldOrigin;
            return new Vector3((float)r.x, (float)r.y, (float)r.z);
        }

        static int TerrainChunkVersion() => Sonoma.Core.Rendering.TerrainChunk.ColliderVersion;

        static void DestroyData(Object o)
        {
            if (Application.isPlaying) Object.Destroy(o);
            else                       Object.DestroyImmediate(o);
        }
    }
}
