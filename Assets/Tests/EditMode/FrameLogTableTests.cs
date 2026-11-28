using System.IO;
using NUnit.Framework;
using Sonoma.Core.Quadtree;

namespace Sonoma.Tests
{
    // The frame log's table (M6a, step 5): what it keeps, what it writes and what it sums up.
    // The recorders that fill it are TerrainFrameLog's and need a player or the Editor; this is
    // the arithmetic, pure.
    public class FrameLogTableTests
    {
        static FrameLogRow Row(int frame, float run, int inFlight = 0, int uploads = 0) => new FrameLogRow
        {
            Frame = frame, Time = frame * 0.01, FrameMs = 5f,
            PushMs = 0.01f, RunMs = run, GenerateMs = 0.05f,
            InFlight = inFlight, Uploads = uploads, Wanted = 100 + frame,
        };

        [Test]
        public void ATableKeepsWhatFitsAndCountsTheRest()
        {
            var t = new FrameLogTable(3);
            for (int i = 0; i < 5; i++) t.Add(Row(i, 1f));
            Assert.AreEqual(3, t.Count);
            Assert.AreEqual(2, t.Dropped);
            Assert.AreEqual(2, t[2].Frame, "the first frames are kept, not the last");
            StringAssert.Contains("the last 2 frames are not in it", t.Summary());
        }

        [Test]
        public void EveryCsvLineHasEveryColumn()
        {
            var t = new FrameLogTable(4);
            for (int i = 0; i < 4; i++) t.Add(Row(i, 1.5f, inFlight: i % 2));
            var w = new StringWriter();
            t.WriteCsv(w);
            string[] lines = w.ToString().TrimEnd().Split('\n');
            Assert.AreEqual(5, lines.Length);
            Assert.AreEqual(string.Join(",", FrameLogTable.Columns), lines[0].TrimEnd('\r'));
            for (int i = 1; i < lines.Length; i++)
                Assert.AreEqual(FrameLogTable.Columns.Length, lines[i].TrimEnd('\r').Split(',').Length, $"line {i}");
            // The terrain's time is the three phases TerrainRoot.Update marks.
            Assert.AreEqual("1.5600", lines[1].Split(',')[3]);
        }

        [Test]
        public void PercentileIsTheNearestRank()
        {
            float[] v = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };
            Assert.AreEqual(5f,  FrameLogTable.Percentile(v, 0.5));
            Assert.AreEqual(9f,  FrameLogTable.Percentile(v, 0.9));
            Assert.AreEqual(10f, FrameLogTable.Percentile(v, 0.99));
            Assert.AreEqual(1f,  FrameLogTable.Percentile(v, 0.0));
        }

        [Test]
        public void SummarySplitsSettledFromGenerating()
        {
            var t = new FrameLogTable(10);
            for (int i = 0; i < 6; i++) t.Add(Row(i, 1f));                     // settled, 1.06 ms
            for (int i = 6; i < 10; i++) t.Add(Row(i, 3f, inFlight: 2));       // generating, 3.06 ms
            string s = t.Summary();
            StringAssert.Contains("Settled, 6 frames: median 1.06 ms", s);
            StringAssert.Contains("Generating, 4 frames: median 3.06 ms", s);
            StringAssert.Contains("40.0 % of frames over 2 ms", s);
            StringAssert.Contains("Peak working set 109", s);
        }
    }
}
