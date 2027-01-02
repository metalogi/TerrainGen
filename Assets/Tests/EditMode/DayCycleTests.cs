using NUnit.Framework;
using Unity.Mathematics;
using Sonoma.Core.Rendering;
using Sonoma.Core.Surface;

namespace Sonoma.Tests
{
    // The time of day and the sun it gives (DayCycle). Pure. TerrainRootTests turns a real light by it.
    public class DayCycleTests
    {
        static readonly quaternion Start = math.normalize(new quaternion(0.408f, -0.235f, 0.109f, 0.875f));

        static DayCycle At(SurfaceType type, double phase, double period = 3600.0)
        {
            var day = new DayCycle(type, period);
            day.Advance(phase * period);
            return day;
        }

        static float3 ToSun(quaternion q) => -math.mul(q, new float3(0f, 0f, 1f));

        // The sun over a still world is where a still sun would be over the turning one: a point carried
        // round by the world's turn sees its sun at the same height as the same point left alone sees this
        // one. The turn is written out here by coordinate, eastward and up the ring's angle.
        [Test]
        public void TheSunTurnsAgainstTheWorld([Values(SurfaceType.CubeSphere, SurfaceType.Cylinder)] SurfaceType type)
        {
            var surface = type == SurfaceType.CubeSphere ? SurfaceDef.CubeSphere(1000.0) : SurfaceDef.Cylinder(1000.0, 500.0, 8, 1);
            for (double phase = 0.0; phase < 1.0; phase += 0.09)
            {
                double3 sun = ToSun(At(type, phase).Sun(Start)), still = ToSun(Start);
                foreach (double at in new[] { -130.0, 0.0, 77.0 })
                {
                    double turned = at + 360.0 * phase;
                    bool   sphere = type == SurfaceType.CubeSphere;
                    double3 here  = SurfaceCoordinates.Up(surface, sphere ? SurfaceCoordinates.BasePoint(surface, 35.0, at)     : SurfaceCoordinates.BasePoint(surface, at, 100.0));
                    double3 there = SurfaceCoordinates.Up(surface, sphere ? SurfaceCoordinates.BasePoint(surface, 35.0, turned) : SurfaceCoordinates.BasePoint(surface, turned, 100.0));
                    Assert.AreEqual(math.dot(there, still), math.dot(here, sun), 1e-6, $"phase {phase}, at {at}");
                }
            }
        }

        [Test]
        public void MidnightIsTheScenesOwnSun()
        {
            var day = new DayCycle(SurfaceType.CubeSphere, 3600.0);
            Assert.AreEqual(Start, day.Sun(Start));
            Assert.AreEqual("12:00 am", DayCycle.Clock(day.MinuteOfDay));
            day.Advance(1800.0);
            Assert.AreEqual("12:00 pm", DayCycle.Clock(day.MinuteOfDay));
            Assert.AreEqual("1:05 am",  DayCycle.Clock(65));
            Assert.AreEqual("11:59 pm", DayCycle.Clock(1439));
        }

        [Test]
        public void TheControlsWindPauseAndPlay()
        {
            var day = At(SurfaceType.CubeSphere, 0.25);
            day.Pause();
            day.Advance(100.0);
            Assert.AreEqual(0.25, day.Phase, 1e-12, "it ran while paused");

            day.FastForward();
            Assert.IsFalse(day.Paused);
            Assert.AreEqual(10.0, day.Speed);
            day.Advance(36.0);
            Assert.AreEqual(0.35, day.Phase, 1e-12);
            for (int i = 0; i < 5; i++) day.FastForward();
            Assert.AreEqual(360.0, day.Speed, "the last step");

            day.Rewind();
            Assert.AreEqual(-10.0, day.Speed, "rewinding does not turn it round");
            day.Advance(180.0);
            Assert.AreEqual(0.85, day.Phase, 1e-12, "it does not wind back past 12:00 am");

            day.Play();
            Assert.AreEqual(1.0, day.Speed);

            // However short the day, winding never shows more than one in five seconds, nor runs slower than playing.
            day.TrySetPeriod(60.0);
            for (int i = 0; i < 3; i++) day.Rewind();
            Assert.AreEqual(-12.0, day.Speed);
            day.TrySetPeriod(2.0);
            Assert.AreEqual(-1.0, day.Speed);
        }

        [Test]
        public void ANewPeriodKeepsTheTime()
        {
            var day = At(SurfaceType.Cylinder, 0.4);
            Assert.IsTrue(day.TrySetPeriod(600.0));
            Assert.AreEqual(0.4, day.Phase, 1e-12);
            day.Advance(60.0);
            Assert.AreEqual(0.5, day.Phase, 1e-12);
            foreach (double bad in new[] { 0.0, -5.0, double.NaN, double.PositiveInfinity })
                Assert.IsFalse(day.TrySetPeriod(bad), $"{bad} was taken");
            Assert.AreEqual(600.0, day.Period);
        }

        [Test]
        public void TheTimeStaysInsideADay()
        {
            var day = new DayCycle(SurfaceType.CubeSphere, 3600.0);
            day.Rewind();
            day.Advance(1e-18);
            Assert.That(day.Phase, Is.InRange(0.0, 1.0).And.LessThan(1.0));
            Assert.Less(day.MinuteOfDay, 1440);
        }

        [Test]
        public void OnlyPlanetsAndSunlitRingsTurn()
        {
            Assert.IsTrue(DayCycle.Turns(SurfaceType.CubeSphere, false));
            Assert.IsTrue(DayCycle.Turns(SurfaceType.Cylinder, false));
            Assert.IsFalse(DayCycle.Turns(SurfaceType.Cylinder, true), "the terrarium");
            Assert.IsFalse(DayCycle.Turns(SurfaceType.PlaneGrid, false));
        }
    }
}
