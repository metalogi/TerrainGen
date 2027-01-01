using System;
using System.IO;
using Unity.Mathematics;
using Unity.Profiling;
using UnityEngine;
using Sonoma.Core.CoordinateSpace;
using Sonoma.Core.Surface;

namespace Sonoma.Core.Quadtree
{
    // When TerrainRoot keeps a frame log.
    public enum FrameLogMode
    {
        Off,
        // In a development player only: the build the profiler pass measures.
        DevelopmentBuilds,
        // In Editor play mode too. Not in a release player, where the markers do not record.
        Always,
    }

    // Records the terrain's frame for the whole session and writes it out when the session ends
    // (M6a, step 5). The Profiler window keeps at most 2,000 frames, about 10 s of a descent that
    // takes two minutes, so a capture holds only its last few seconds; this holds all of it.
    //
    // It reads the Profiler's markers through ProfilerRecorders, which a development player runs
    // without the Profiler attached. Leave the Profiler disconnected while it records: attached,
    // the Profiler cost the main thread 0.8 ms a frame of its own (Profiler.FlushMemoryCounters).
    //
    // A recorder's LastValue is the last completed frame's, so each Update records the frame
    // before it, with the state that frame left. The first frame is skipped: it is Start's, the
    // macro build. Recording a frame allocates nothing; the rows are preallocated, and the CSV and
    // the summary are made once, at teardown.
    //
    // Not recorded: the generation jobs' time on the workers, which ProfilerCaptureExport reads
    // from a capture. A recorder would need each job's exact marker name, which differs with Burst.
    public sealed class TerrainFrameLog : IDisposable
    {
        readonly FrameLogTable _table;
        readonly string        _scene;

        ProfilerRecorder _mainThread, _gcBytes, _gcCount;
        ProfilerRecorder _push, _run, _descend, _release, _evict, _assign, _apply;
        ProfilerRecorder _generate, _schedule, _collect, _upload, _shift;
        bool _primed, _finished;

        public FrameLogTable Table => _table;

        public static bool Active(FrameLogMode mode) =>
            Debug.isDebugBuild && (mode == FrameLogMode.Always ||
                                   mode == FrameLogMode.DevelopmentBuilds && !Application.isEditor);

        public TerrainFrameLog(int capacity, string scene)
        {
            _table = new FrameLogTable(capacity);
            _scene = string.IsNullOrEmpty(scene) ? "Scene" : scene;

            _mainThread = ProfilerRecorder.StartNew(ProfilerCategory.Internal, "Main Thread");
            _gcBytes    = ProfilerRecorder.StartNew(ProfilerCategory.Memory,   "GC Allocated In Frame");
            _gcCount    = ProfilerRecorder.StartNew(ProfilerCategory.Memory,   "GC Allocation In Frame Count");

            _push     = Marker("TerrainRoot.PushShaderGlobals");
            _run      = Marker("LodSelector.Run");
            _descend  = Marker("LodSelector.Descend");
            _release  = Marker("LodSelector.ReleaseUnwanted");
            _evict    = Marker("LodSelector.EvictToBudget");
            _assign   = Marker("LodSelector.AssignVisible");
            _apply    = Marker("LodSelector.ApplyVisibility");
            _generate = Marker("GenerationScheduler.Update");
            _schedule = Marker("GenerationScheduler.ScheduleWork");
            _collect  = Marker("GenerationScheduler.CollectResults");
            _upload   = Marker("GenerationScheduler.Upload");
            _shift    = Marker("WorldOriginSystem.ShiftOrigin");
        }

        // A ProfilerMarker made with only a name is in the Scripts category.
        static ProfilerRecorder Marker(string name) => ProfilerRecorder.StartNew(ProfilerCategory.Scripts, name);

        // Called at the top of TerrainRoot.Update, before anything runs this frame, so the
        // selector's and scheduler's counts are what the previous frame left.
        public void Sample(LodSelector selector, GenerationScheduler scheduler, in SurfaceDef surface,
                           double3 camera, float clearance, Content.TerrainScatter scatter = null)
        {
            if (_finished) return;
            if (!_primed) { _primed = true; return; }

            LodVertical.Altitude(surface, camera, out double altitude, out _);
            var row = new FrameLogRow
            {
                Frame      = Time.frameCount - 1,
                Time       = Time.realtimeSinceStartupAsDouble,
                FrameMs    = Ms(_mainThread),
                PushMs     = Ms(_push),
                RunMs      = Ms(_run),
                DescendMs  = Ms(_descend),
                ReleaseMs  = Ms(_release),
                EvictMs    = Ms(_evict),
                AssignMs   = Ms(_assign),
                ApplyMs    = Ms(_apply),
                GenerateMs = Ms(_generate),
                ScheduleMs = Ms(_schedule),
                CollectMs  = Ms(_collect),
                UploadMs   = Ms(_upload),
                Uploads    = Calls(_upload),
                ShiftMs    = Ms(_shift),
                Rebases    = Calls(_shift),
                GcBytes    = _gcBytes.Valid ? _gcBytes.LastValue : 0,
                GcCount    = _gcCount.Valid ? (int)_gcCount.LastValue : 0,
                Wanted     = selector.WantedCount,
                Resident   = selector.ResidentCount,
                Visible    = selector.VisibleCount,
                Land       = selector.ResidentLand,
                Coast      = selector.ResidentCoast,
                Ocean      = selector.ResidentOcean,
                InFlight   = scheduler.InFlightCount,
                Queued     = scheduler.QueuedCount,
                Altitude   = (float)altitude,
                Clearance  = clearance,
                ScatterMs    = scatter?.LastFrameMs ?? 0f,
                Scattered    = scatter?.Resident ?? 0,
                ScatterDrawn = scatter?.Drawn ?? 0,
                ForestMs     = scatter?.Forest?.LastFrameMs ?? 0f,
                ForestTiles  = scatter?.Forest?.Resident ?? 0,
                ForestDrawn  = scatter?.Forest?.Drawn ?? 0,
                GrassMs      = scatter?.Grass?.LastFrameMs ?? 0f,
                GrassChunks  = scatter?.Grass?.Resident ?? 0,
                GrassGroups  = scatter?.Grass?.Groups ?? 0,
                SolidMs      = scatter?.Solids?.LastFrameMs ?? 0f,
                SolidChunks  = scatter?.Solids?.Solid ?? 0,
            };
            _table.Add(row);
        }

        // Nanoseconds to milliseconds. A recorder on a marker can read long.MinValue for a frame
        // (CLAUDE.md, Non-Obvious), which is skipped as nothing.
        static float Ms(ProfilerRecorder r)
        {
            if (!r.Valid) return 0f;
            long ns = r.LastValue;
            return ns > 0 ? ns * 1e-6f : 0f;
        }

        // How many times the marker ran in the last frame: the samples its total sums.
        static int Calls(ProfilerRecorder r) =>
            r.Valid && r.Count > 0 ? (int)r.GetSample(r.Count - 1).Count : 0;

        // Writes the CSV and logs the summary, once. In a player the file goes to
        // persistentDataPath/FrameLogs, next to Player.log; in the Editor to Logs/FrameLogs.
        public void Finish()
        {
            if (_finished) return;
            _finished = true;
            Dispose();
            if (_table.Count == 0) return;

            string dir = Application.isEditor
                ? Path.Combine(Path.GetDirectoryName(Application.dataPath) ?? ".", "Logs", "FrameLogs")
                : Path.Combine(Application.persistentDataPath, "FrameLogs");
            string path = Path.Combine(dir, $"{_scene}_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
            try
            {
                Directory.CreateDirectory(dir);
                using (var w = new StreamWriter(path)) _table.WriteCsv(w);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                Debug.LogWarning($"[TerrainFrameLog] Could not write {path}: {e.Message}");
                path = null;
            }
            Debug.Log($"[TerrainFrameLog] {_scene}: {_table.Summary()}" +
                      (path != null ? $" Written to {path}." : ""));
        }

        public void Dispose()
        {
            _mainThread.Dispose(); _gcBytes.Dispose(); _gcCount.Dispose();
            _push.Dispose(); _run.Dispose(); _descend.Dispose(); _release.Dispose();
            _evict.Dispose(); _assign.Dispose(); _apply.Dispose();
            _generate.Dispose(); _schedule.Dispose(); _collect.Dispose(); _upload.Dispose(); _shift.Dispose();
        }
    }
}
