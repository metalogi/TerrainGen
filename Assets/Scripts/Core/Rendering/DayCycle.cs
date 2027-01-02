using System;
using System.Globalization;
using Unity.Mathematics;
using Sonoma.Core.Surface;

namespace Sonoma.Core.Rendering
{
    // The time of day, and where it puts the sun: a planet or a ring turning about its axis once a
    // Period. The world itself stays put, since its chunks, colliders and origin are all fixed to it;
    // the sun is turned the other way instead, which looks the same from the ground.
    //
    // 12:00 am is the sun as the scene placed it, whatever it lights there. The time is kept as a
    // share of a day, so a new Period changes how fast it runs and not what time it is, and the sun
    // is worked out from the start each time, so nothing drifts.
    //
    // Pure. TerrainRoot owns one and turns the light; DayCyclePanel has the controls.
    public sealed class DayCycle
    {
        public const double MinPeriod = 1.0;
        // Wound on or back, a day takes at least this many seconds, or it would only flicker.
        const double ShortestWoundDay = 5.0;
        static readonly int[] s_gears = { 1, 10, 60, 360 };

        readonly SurfaceType _type;
        double _period;
        int    _gear;      // into s_gears, negative for backwards

        public DayCycle(SurfaceType type, double period)
        {
            if (!Turns(type, false)) throw new ArgumentException("only a sphere or a cylinder turns about an axis");
            if (!TrySetPeriod(period)) throw new ArgumentException("a day must last at least a second");
            _type = type;
        }

        // A plane has no axis, and a cylinder lit by a tube along its own has no sun to turn.
        public static bool Turns(SurfaceType type, bool axialLight) =>
            type == SurfaceType.CubeSphere || (type == SurfaceType.Cylinder && !axialLight);

        // Seconds for one turn.
        public double Period => _period;

        // False, and no change, for a period under MinPeriod or not a number.
        public bool TrySetPeriod(double seconds)
        {
            if (!(seconds >= MinPeriod) || double.IsInfinity(seconds)) return false;
            _period = seconds;
            return true;
        }

        // The share of a day since 12:00 am, in [0, 1).
        public double Phase { get; private set; }
        public bool   Paused { get; private set; }

        // How many times its own pace the day runs at, paused or not: negative backwards.
        public double Speed
        {
            get
            {
                if (_gear == 0) return 1.0;
                double speed = math.min(s_gears[math.abs(_gear)], math.max(1.0, _period / ShortestWoundDay));
                return _gear < 0 ? -speed : speed;
            }
        }

        public void Pause() => Paused = true;

        // Runs on at the day's own pace.
        public void Play()
        {
            Paused = false;
            _gear  = 0;
        }

        // Each press winds a step faster, and the first after winding the other way turns it round.
        public void FastForward() => Wind(1);
        public void Rewind()      => Wind(-1);

        void Wind(int way)
        {
            Paused = false;
            _gear  = way * math.min(math.max(way * _gear, 0) + 1, s_gears.Length - 1);
        }

        public void Advance(double seconds)
        {
            if (Paused) return;
            double p = Phase + seconds * Speed / _period;
            p -= math.floor(p);
            Phase = p < 1.0 ? p : 0.0;    // a hair under 0 rounds up to a whole day
        }

        // The sun's rotation now, from the one it had at 12:00 am.
        //
        // A planet turns eastward, longitude 0 towards 90, which is +X towards +Z, so the sun goes the
        // other way and rises in the east. A ring turns the way its angle is measured, +X towards +Y.
        public quaternion Sun(quaternion start)
        {
            float angle = (float)(2.0 * Math.PI * Phase);
            quaternion turn = _type == SurfaceType.CubeSphere ? quaternion.RotateY(angle) : quaternion.RotateZ(-angle);
            return math.mul(turn, start);
        }

        public int MinuteOfDay => (int)(Phase * 1440.0);

        // A day's 24 hours, however long it lasts: "12:00 am", "1:05 pm".
        public static string Clock(int minuteOfDay)
        {
            int hour = minuteOfDay / 60;
            return string.Format(CultureInfo.InvariantCulture, "{0}:{1:00} {2}",
                                 (hour + 11) % 12 + 1, minuteOfDay % 60, hour < 12 ? "am" : "pm");
        }
    }
}
