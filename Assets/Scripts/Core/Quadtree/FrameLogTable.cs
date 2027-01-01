using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace Sonoma.Core.Quadtree
{
    // One frame of TerrainFrameLog: the main thread's time, the terrain's phases as
    // TerrainRoot.Update and its parts mark them, and the state the frame left (M6a, step 5).
    // Times are milliseconds.
    public struct FrameLogRow
    {
        public int    Frame;
        public double Time;          // seconds since startup, unscaled
        public float  FrameMs;       // the main thread's CPU time
        public float  PushMs, RunMs, DescendMs, ReleaseMs, EvictMs, AssignMs, ApplyMs;
        public float  GenerateMs, ScheduleMs, CollectMs, UploadMs;
        public int    Uploads;
        public float  ShiftMs;
        public int    Rebases;
        public long   GcBytes;       // every main-thread allocation in the frame, not only the terrain's
        public int    GcCount;
        public int    Wanted, Resident, Visible, Land, Coast, Ocean, InFlight, Queued;
        // The scatter's main-thread time (M7d), beside the terrain's and not in it, and its things on
        // resident chunks and drawn; 0 without one.
        public float  ScatterMs;
        public int    Scattered, ScatterDrawn;
        // The forest's share of that time (M7e), and its tiles on resident chunks and drawn.
        public float  ForestMs;
        public int    ForestTiles, ForestDrawn;
        // The grass's (M7g), its chunks and the groups of cells it looked at.
        public float  GrassMs;
        public int    GrassChunks, GrassGroups;
        // The trunks' and rocks' colliders (M7g), and the chunks that have theirs.
        public float  SolidMs;
        public int    SolidChunks;
        public float  Altitude;      // the camera above the base surface, metres
        public float  Clearance;     // above the ground, as the fly camera reports it; 0 if nothing does

        // The terrain's own main-thread time: the three phases TerrainRoot.Update marks, which
        // are all of it but the camera read.
        public float TerrainMs => PushMs + RunMs + GenerateMs;

        // A frame the scheduler did work in or still had work out, as against a settled tree.
        public bool Generating => InFlight > 0 || Uploads > 0;
    }

    // The rows of a session, preallocated so that recording a frame allocates nothing, and what
    // is made of them when the session ends: a CSV and a summary. Pure, so it is tested out of the
    // Editor; TerrainFrameLog fills it from the Profiler's recorders.
    public sealed class FrameLogTable
    {
        public const double BudgetMs = 2.0;

        public static readonly string[] Columns =
        {
            "frame", "time", "frameMs", "terrainMs",
            "pushMs", "runMs", "descendMs", "releaseMs", "evictMs", "assignMs", "applyMs",
            "generateMs", "scheduleMs", "collectMs", "uploadMs", "uploads",
            "shiftMs", "rebases", "gcBytes", "gcCount",
            "wanted", "resident", "visible", "land", "coast", "ocean", "inFlight", "queued",
            "altitude", "clearance", "scatterMs", "scattered", "scatterDrawn",
            "forestMs", "forestTiles", "forestDrawn", "grassMs", "grassChunks", "grassGroups",
            "solidMs", "solidChunks",
        };

        readonly FrameLogRow[] _rows;

        public FrameLogTable(int capacity)
        {
            if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity), "A frame log needs room for a frame.");
            _rows = new FrameLogRow[capacity];
        }

        public int Count    { get; private set; }
        public int Capacity => _rows.Length;
        // Frames offered after the table filled, which it dropped; the summary says so.
        public int Dropped  { get; private set; }

        public FrameLogRow this[int i] => i < Count ? _rows[i] : throw new ArgumentOutOfRangeException(nameof(i));

        public void Add(in FrameLogRow row)
        {
            if (Count == _rows.Length) { Dropped++; return; }
            _rows[Count++] = row;
        }

        public void WriteCsv(TextWriter w)
        {
            w.WriteLine(string.Join(",", Columns));
            var c  = CultureInfo.InvariantCulture;
            var sb = new StringBuilder(256);
            for (int i = 0; i < Count; i++)
            {
                ref readonly FrameLogRow r = ref _rows[i];
                sb.Clear();
                sb.Append(r.Frame.ToString(c)).Append(',')
                  .Append(r.Time.ToString("F4", c)).Append(',')
                  .Append(Ms(r.FrameMs)).Append(',').Append(Ms(r.TerrainMs)).Append(',')
                  .Append(Ms(r.PushMs)).Append(',').Append(Ms(r.RunMs)).Append(',')
                  .Append(Ms(r.DescendMs)).Append(',').Append(Ms(r.ReleaseMs)).Append(',')
                  .Append(Ms(r.EvictMs)).Append(',').Append(Ms(r.AssignMs)).Append(',')
                  .Append(Ms(r.ApplyMs)).Append(',')
                  .Append(Ms(r.GenerateMs)).Append(',').Append(Ms(r.ScheduleMs)).Append(',')
                  .Append(Ms(r.CollectMs)).Append(',').Append(Ms(r.UploadMs)).Append(',')
                  .Append(r.Uploads.ToString(c)).Append(',')
                  .Append(Ms(r.ShiftMs)).Append(',').Append(r.Rebases.ToString(c)).Append(',')
                  .Append(r.GcBytes.ToString(c)).Append(',').Append(r.GcCount.ToString(c)).Append(',')
                  .Append(r.Wanted.ToString(c)).Append(',').Append(r.Resident.ToString(c)).Append(',')
                  .Append(r.Visible.ToString(c)).Append(',').Append(r.Land.ToString(c)).Append(',')
                  .Append(r.Coast.ToString(c)).Append(',').Append(r.Ocean.ToString(c)).Append(',')
                  .Append(r.InFlight.ToString(c)).Append(',').Append(r.Queued.ToString(c)).Append(',')
                  .Append(r.Altitude.ToString("F1", c)).Append(',').Append(r.Clearance.ToString("F1", c)).Append(',')
                  .Append(Ms(r.ScatterMs)).Append(',').Append(r.Scattered.ToString(c)).Append(',').Append(r.ScatterDrawn.ToString(c)).Append(',')
                  .Append(Ms(r.ForestMs)).Append(',').Append(r.ForestTiles.ToString(c)).Append(',').Append(r.ForestDrawn.ToString(c)).Append(',')
                  .Append(Ms(r.GrassMs)).Append(',').Append(r.GrassChunks.ToString(c)).Append(',').Append(r.GrassGroups.ToString(c)).Append(',')
                  .Append(Ms(r.SolidMs)).Append(',').Append(r.SolidChunks.ToString(c));
                w.WriteLine(sb.ToString());
            }

            string Ms(float v) => v.ToString("F4", c);
        }

        // The figures the profiler pass asks for, over the whole session: the terrain against its
        // budget, settled and generating apart, each phase, the rebases and the allocations.
        public string Summary()
        {
            if (Count == 0) return "no frames recorded.";
            var c = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();

            int over = 0, settled = 0, peakWanted = 0, gcFrames = 0, rebases = 0;
            float slowestShift = 0f;
            long gcBytes = 0;
            for (int i = 0; i < Count; i++)
            {
                ref readonly FrameLogRow r = ref _rows[i];
                if (r.TerrainMs > BudgetMs) over++;
                if (!r.Generating) settled++;
                if (r.Wanted > peakWanted) peakWanted = r.Wanted;
                if (r.GcCount > 0) { gcFrames++; gcBytes += r.GcBytes; }
                rebases += r.Rebases;
                if (r.ShiftMs > slowestShift) slowestShift = r.ShiftMs;
            }

            double seconds = _rows[Count - 1].Time - _rows[0].Time;
            sb.AppendFormat(c, "{0:N0} frames over {1:F0} s", Count, seconds);
            if (Dropped > 0) sb.AppendFormat(c, " (the log filled; the last {0:N0} frames are not in it)", Dropped);
            sb.Append(". Terrain, ").Append(Stats(r => r.TerrainMs, _ => true, c))
              .AppendFormat(c, "; {0:P1} of frames over {1} ms. ", over / (double)Count, BudgetMs);
            sb.AppendFormat(c, "Settled, {0:N0} frames: {1}. ", settled,
                            settled > 0 ? Stats(r => r.TerrainMs, r => !r.Generating, c) : "none");
            sb.AppendFormat(c, "Generating, {0:N0} frames: {1}. ", Count - settled,
                            Count - settled > 0 ? Stats(r => r.TerrainMs, r => r.Generating, c) : "none");
            sb.Append("Phases, median / p99 ms: ")
              .Append("descend ").Append(Pair(r => r.DescendMs, c))
              .Append(", release ").Append(Pair(r => r.ReleaseMs, c))
              .Append(", evict ").Append(Pair(r => r.EvictMs, c))
              .Append(", assign ").Append(Pair(r => r.AssignMs, c))
              .Append(", apply ").Append(Pair(r => r.ApplyMs, c))
              .Append(", generate ").Append(Pair(r => r.GenerateMs, c))
              .Append(", globals ").Append(Pair(r => r.PushMs, c)).Append(". ");
            sb.AppendFormat(c, "Main thread {0}. ", Stats(r => r.FrameMs, _ => true, c));
            sb.AppendFormat(c, "Peak working set {0:N0}. {1} rebases, the slowest {2:F2} ms. ", peakWanted, rebases, slowestShift);
            sb.AppendFormat(c, "Main-thread GC in {0:N0} frames, {1:N0} bytes.", gcFrames, gcBytes);
            return sb.ToString();
        }

        string Stats(Func<FrameLogRow, float> value, Func<FrameLogRow, bool> keep, CultureInfo c)
        {
            float[] v = Sorted(value, keep);
            return string.Format(c, "median {0:F2} ms, p90 {1:F2}, p99 {2:F2}, max {3:F2}",
                                 Percentile(v, 0.5), Percentile(v, 0.9), Percentile(v, 0.99), v[v.Length - 1]);
        }

        string Pair(Func<FrameLogRow, float> value, CultureInfo c)
        {
            float[] v = Sorted(value, _ => true);
            return string.Format(c, "{0:F3}/{1:F3}", Percentile(v, 0.5), Percentile(v, 0.99));
        }

        float[] Sorted(Func<FrameLogRow, float> value, Func<FrameLogRow, bool> keep)
        {
            int n = 0;
            for (int i = 0; i < Count; i++) if (keep(_rows[i])) n++;
            var v = new float[n];
            for (int i = 0, k = 0; i < Count; i++) if (keep(_rows[i])) v[k++] = value(_rows[i]);
            Array.Sort(v);
            return v;
        }

        // Nearest rank: the smallest value at least a fraction p of the values are at or below.
        public static float Percentile(float[] sorted, double p)
        {
            if (sorted.Length == 0) throw new ArgumentException("No values.", nameof(sorted));
            int rank = (int)Math.Ceiling(p * sorted.Length);
            return sorted[Math.Min(Math.Max(rank, 1), sorted.Length) - 1];
        }
    }
}
