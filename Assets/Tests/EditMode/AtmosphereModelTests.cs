using System;
using NUnit.Framework;
using Unity.Mathematics;
using Sonoma.Core.Rendering;
using Sonoma.Core.Surface;

namespace Sonoma.Tests
{
    // The air shell and the scattering model (Docs/Atmosphere_Plan.md, A2 and A4): where a ray is in
    // the air on every topology, the transmittance, and the user's requirements of the sky held as
    // numbers. Pure, so it runs out of the Editor too.
    public class AtmosphereModelTests
    {
        static readonly SurfaceDef Earth     = SurfaceDef.CubeSphere(6371000.0);
        static readonly SurfaceDef Small     = SurfaceDef.CubeSphere(1592750.0);
        static readonly SurfaceDef Ring      = SurfaceDef.Cylinder(1592750.0, 1250000.0, 8, 1);
        static readonly SurfaceDef Terrarium = SurfaceDef.Cylinder(10000.0, 30000.0, 8, 4);
        static readonly SurfaceDef Plane     = SurfaceDef.PlaneGrid(1000.0, 4, 4);

        static readonly AtmosphereScattering Air = AtmosphereScattering.EarthLike;
        static double Top => Air.Height;

        static AtmosphereModel Model(in SurfaceDef s) => AtmosphereModel.Create(s, Air);

        // A sun at the given elevation over a point whose up is +Y, from +X.
        static double3 Sun(double elevationDeg)
        {
            double e = math.radians(elevationDeg);
            return new double3(math.cos(e), math.sin(e), 0.0);
        }

        // The ray from an eye on the -Z axis whose closest approach to the centre is `radius`, passing
        // above the centre on the +Y side.
        static double3 Tangent(double3 eye, double radius)
        {
            double sin = radius / math.length(eye);
            return new double3(0.0, sin, math.sqrt(1.0 - sin * sin));
        }

        static double Luminance(double3 c) => 0.2126 * c.x + 0.7152 * c.y + 0.0722 * c.z;

        static double Saturation(double3 c)
        {
            double hi = math.cmax(c), lo = math.cmin(c);
            return hi > 0.0 ? (hi - lo) / hi : 0.0;
        }

        static void BlueDominant(double3 c, string what) =>
            Assert.IsTrue(c.z > c.y && c.y > c.x, $"{what} should be blue-dominant, b > g > r: {c}");

        // ---- The shell ----------------------------------------------------------------------------

        [Test]
        public void ASphereHoldsItsAirInABall()
        {
            var ground = new double3(0, Earth.Radius, 0);

            var up = AtmosphereShell.Air(Earth, Top, ground, new double3(0, 1, 0), double.PositiveInfinity);
            Assert.AreEqual(1, up.Count, "straight up from the ground");
            Assert.AreEqual(0.0, up.T0);
            Assert.AreEqual(Top, up.T1, 1e-6, "out through the top of the air");

            var bounded = AtmosphereShell.Air(Earth, Top, ground, new double3(0, 1, 0), 1000.0);
            Assert.AreEqual(1000.0, bounded.T1, "ended by tMax, as a fragment ends it");

            var orbit = new double3(0, 0, -3 * Earth.Radius);
            var through = AtmosphereShell.Air(Earth, Top, orbit, new double3(0, 0, 1), double.PositiveInfinity);
            Assert.AreEqual(1, through.Count, "from orbit, through the centre");
            Assert.AreEqual(2 * Earth.Radius - Top, through.T0, 1e-6, "entering at the top of the air");

            var miss = AtmosphereShell.Air(Earth, Top, orbit,
                Tangent(orbit, Earth.Radius + Top + 1000.0), double.PositiveInfinity);
            Assert.AreEqual(0, miss.Count, "a ray passing a kilometre above the top misses the air");

            Assert.AreEqual(3 * Earth.Radius - Earth.Radius,
                AtmosphereShell.GroundDistance(Earth, orbit, new double3(0, 0, 1)), 1e-6, "the ground from orbit");
            Assert.AreEqual(double.PositiveInfinity,
                AtmosphereShell.GroundDistance(Earth, new double3(0, Earth.Radius - 500.0, 0), new double3(1, 0, 0)),
                "a camera in a basin never meets the base surface");
            Assert.AreEqual(double.PositiveInfinity,
                AtmosphereShell.GroundDistance(Earth, ground + new double3(0, 2, 0), new double3(0, 1, 0)), "straight up is sky");
        }

        [Test]
        public void ARingHoldsItsAirInABand()
        {
            var floor = new double3(0, -Ring.Radius + 2.0, 300000.0);

            // Across the ring through its axis: out of the band near the floor, through the vacuum,
            // into the band again on the far side, and onto the far wall.
            var across = AtmosphereShell.Air(Ring, Top, floor, new double3(0, 1, 0), double.PositiveInfinity);
            Assert.AreEqual(2, across.Count, "two pieces across the ring");
            Assert.AreEqual(Top - 2.0, across.T1, 1e-6, "leaving the band at its inner surface");
            Assert.AreEqual(2 * Ring.Radius - 2.0 - Top, across.T2, 1e-6, "entering it again on the far side");
            Assert.AreEqual(2 * Ring.Radius - 2.0, across.T3, 1e-6, "ended by the far wall");
            Assert.AreEqual(2 * Ring.Radius - 2.0,
                AtmosphereShell.GroundDistance(Ring, floor, new double3(0, 1, 0)), 1e-6, "the far wall is the ground");

            // Along the ring, out through a rim into space.
            var along = AtmosphereShell.Air(Ring, Top, floor, new double3(0, 0, 1), double.PositiveInfinity);
            Assert.AreEqual(1, along.Count);
            Assert.AreEqual(Ring.Length - 300000.0, along.T1, 1e-6, "out through the rim");
            Assert.AreEqual(double.PositiveInfinity,
                AtmosphereShell.GroundDistance(Ring, floor, math.normalize(new double3(0, -1e-6, 1))),
                "a ray leaving through the rim before it meets the wall is in space");

            // From outside, a ray enters through the wall, and the base surface is not ground from there.
            var outside = new double3(0, -Ring.Radius - 5000.0, 300000.0);
            var inward  = AtmosphereShell.Air(Ring, Top, outside, new double3(0, 1, 0), double.PositiveInfinity);
            Assert.AreEqual(5000.0, inward.T0, 1e-6, "entering at the wall from outside");
            Assert.AreEqual(double.PositiveInfinity, AtmosphereShell.GroundDistance(Ring, outside, new double3(0, 1, 0)));
        }

        [Test]
        public void ATerrariumIsAirToTheAxis()
        {
            var air   = Terrarium.Radius;
            var floor = new double3(0, -Terrarium.Radius + 1.0, 15000.0);
            var seg   = AtmosphereShell.Air(Terrarium, air, floor, new double3(0, 1, 0), double.PositiveInfinity);
            Assert.AreEqual(1, seg.Count, "one piece: no vacuum about the axis");
            Assert.AreEqual(2 * Terrarium.Radius - 1.0, seg.T1, 1e-6, "to the far wall");
        }

        [Test]
        public void APlaneHoldsItsAirInASlab()
        {
            var ground = new double3(10, 0, 20);
            var up = AtmosphereShell.Air(Plane, Top, ground, math.normalize(new double3(1, 1, 0)), double.PositiveInfinity);
            Assert.AreEqual(Top * math.SQRT2_DBL, up.T1, 1e-6, "out through the top at 45 degrees");

            var high = new double3(0, 2 * Top, 0);
            var down = AtmosphereShell.Air(Plane, Top, high, new double3(0, -1, 0), 3 * Top);
            Assert.AreEqual(Top, down.T0, 1e-6, "entering at the top");
            Assert.AreEqual(3 * Top, down.T1, "below the plane is air too, to tMax");
            Assert.AreEqual(2 * Top, AtmosphereShell.GroundDistance(Plane, high, new double3(0, -1, 0)), 1e-6);
            Assert.AreEqual(double.PositiveInfinity, AtmosphereShell.GroundDistance(Plane, high, new double3(0, 1, 0)));
        }

        // Segments agree with a point test along random rays on every topology: whatever the
        // intersections get right or wrong, a point is in the air exactly where Inside says.
        [Test]
        public void SegmentsAreWhereThePointsAreInTheAir()
        {
            var rng = new Unity.Mathematics.Random(0x5eed1234u);
            foreach (var (s, height, scale) in new[]
                     {
                         (Earth, Top, Earth.Radius), (Ring, Top, Ring.Radius),
                         (Terrarium, Terrarium.Radius, Terrarium.Radius), (Plane, Top, 4 * Top),
                     })
            {
                int checkedPoints = 0;
                for (int ray = 0; ray < 400; ray++)
                {
                    double3 p = (rng.NextDouble3() * 2.0 - 1.0) * scale * 1.3;
                    if (s.Type == SurfaceType.Cylinder) p.z = rng.NextDouble(-0.2, 1.2) * s.Length;
                    double3 d    = math.normalize(rng.NextDouble3Direction());
                    double  tMax = scale * 3.0;
                    var     seg  = AtmosphereShell.Air(s, height, p, d, tMax);
                    for (int i = 0; i <= 200; i++)
                    {
                        double t = tMax * i / 200.0;
                        bool inSeg = (seg.Count >= 1 && t >= seg.T0 && t <= seg.T1) ||
                                     (seg.Count == 2 && t >= seg.T2 && t <= seg.T3);
                        bool near  = (seg.Count >= 1 && (math.abs(t - seg.T0) < 1e-6 * scale || math.abs(t - seg.T1) < 1e-6 * scale)) ||
                                     (seg.Count == 2 && (math.abs(t - seg.T2) < 1e-6 * scale || math.abs(t - seg.T3) < 1e-6 * scale));
                        if (near) continue;
                        Assert.AreEqual(AtmosphereShell.Inside(s, height, p + d * t), inSeg,
                            $"{s.Type}: ray {ray} at t = {t}, the segments and the point disagree");
                        checkedPoints++;
                    }
                }
                Assert.Greater(checkedPoints, 70000, $"{s.Type}: enough points checked");
            }
        }

        // ---- Transmittance ------------------------------------------------------------------------

        [Test]
        public void TransmittanceIsAShareThatFallsAlongARay()
        {
            var m  = Model(Earth);
            var p  = new double3(0, Earth.Radius + 10.0, 0);
            var d  = math.normalize(new double3(1, 0.05, 0));
            double3 last = new double3(1.0);
            for (double t = 1000.0; t <= 400000.0; t *= 1.5)
            {
                m.InScatter(p, d, Sun(40), t, 16, out double3 tr);
                Assert.IsTrue(math.all(tr >= 0.0) && math.all(tr <= 1.0), $"a share at {t} m: {tr}");
                Assert.IsTrue(math.all(tr <= last + 1e-12), $"falling along the ray at {t} m: {tr} after {last}");
                last = tr;
            }

            Assert.AreEqual(new double3(1.0), m.SunLight(0.0, 1.0), "the light's colour is the noon sun at the base surface, exactly");
            BlueDominant(1.0 - m.ZenithTransmittance, "what the noon sun loses");

            var none = Air;
            none.RayleighScatter = 0.0;
            none.MieScatter      = 0.0;
            none.OzoneAbsorption = 0.0;
            var vacuum = AtmosphereModel.Create(Earth, none);
            Assert.AreEqual(new double3(1.0), vacuum.ZenithTransmittance, "no air, nothing lost");
            vacuum.InScatter(p, d, Sun(40), 400000.0, 16, out double3 clear);
            Assert.AreEqual(new double3(1.0), clear);
            Assert.AreEqual(new double3(0.0), vacuum.InScatter(p, d, Sun(40), 400000.0, 16, out _), "and nothing scattered");
        }

        // The tables' last row is the top of the air, and a sun below the ground from there is night:
        // a sphere's shadow and a plane's horizon come before the top's full sun.
        [Test]
        public void TheTopOfTheAirIsNightUnderTheHorizon()
        {
            var earth = Model(Earth);
            double grazing = -math.sqrt(1.0 - math.pow(Earth.Radius / (Earth.Radius + Air.Height), 2.0));
            Assert.AreEqual(new double3(0.0), earth.SunTransmittance(Air.Height, grazing - 0.01), "a sun behind the planet");
            Assert.AreEqual(new double3(0.0), earth.SunTransmittance(Air.Height + 1000.0, -0.5), "above the air too");
            Assert.AreEqual(new double3(1.0), earth.SunTransmittance(Air.Height, grazing + 0.01), "a sun past the limb");
            Assert.AreEqual(new double3(1.0), earth.SunTransmittance(Air.Height, 1.0), "the sun overhead");

            var plane = Model(Plane);
            Assert.AreEqual(new double3(0.0), plane.SunTransmittance(Air.Height, -0.1), "a plane's sun under its horizon");
            Assert.AreEqual(new double3(1.0), plane.SunTransmittance(Air.Height, 0.1), "and above it");
        }

        // The shader takes 16 steps for the sky and 6 for a fragment (A4). The step rule integrates
        // the scattering exactly against the extinction across each step, which is what keeps so few
        // steps close to a fine integration.
        [Test]
        public void FewStepsStayCloseToAFineIntegration()
        {
            var m = Model(Earth);
            var p = new double3(0, Earth.Radius + 2.0, 0);
            foreach (var (d, tMax, steps, tolerance, what) in new[]
                     {
                         (new double3(0, 1, 0), double.PositiveInfinity, 16, 0.03, "the zenith"),
                         (math.normalize(new double3(-1, 0.02, 0)), double.PositiveInfinity, 16, 0.05, "the horizon"),
                         (math.normalize(new double3(-1, -0.01, 0)), 30000.0, 6, 0.03, "ground 30 km off"),
                         (math.normalize(new double3(-1, 0.003, 0)), 120000.0, 6, 0.05, "a ridge 120 km off"),
                     })
            {
                var fine   = m.InScatter(p, d, Sun(30), tMax, 512, out double3 tFine);
                var coarse = m.InScatter(p, d, Sun(30), tMax, steps, out double3 tCoarse);
                Assert.AreEqual(Luminance(fine), Luminance(coarse), tolerance * Luminance(fine), $"{what}: in-scatter at {steps} steps");
                Assert.AreEqual(Luminance(tFine), Luminance(tCoarse), 1e-3 + 0.05 * Luminance(tFine), $"{what}: transmittance at {steps} steps");
            }
        }

        // ---- What the user asked of the sky -------------------------------------------------------

        // At the ground by day the zenith is sky blue and the horizon paler, and the sky is brighter
        // than the ground under it.
        [TestCase(0)]
        [TestCase(1)]
        public void TheDaySkyIsBlueOverheadAndPalerAtTheHorizon(int world)
        {
            var s = world == 0 ? Earth : Small;
            var m = Model(s);
            var p = new double3(0, s.Radius + 2.0, 0);
            var L = Sun(60);

            var zenith  = m.Sky(p, new double3(0, 1, 0), L, 16);
            var horizon = m.Sky(p, math.normalize(new double3(-1, 0.02, 0)), L, 16);
            BlueDominant(zenith, "the zenith at noon");
            Assert.Less(Saturation(horizon), Saturation(zenith), "the horizon is paler than the zenith");
            Assert.Greater(Luminance(horizon), Luminance(zenith), "and brighter");

            var sky    = m.SkyAmbient(p, L, 6, 8, 12);
            var ground = m.GroundAmbient(p, L, sky);
            Assert.Greater(Luminance(horizon), Luminance(ground), "the horizon is brighter than the ground lit by the same sun and sky");
            BlueDominant(sky, "the sky's ambient");
        }

        [Test]
        public void TheSunReddensAtSunset()
        {
            var m = Model(Earth);
            var low = m.SunLight(0.0, math.sin(math.radians(2.0)));
            Assert.IsTrue(low.x > low.y && low.y > low.z, $"the setting sun is red-dominant: {low}");
            Assert.Less(Luminance(low), 0.5, "and dimmer than at noon");
            Assert.AreEqual(new double3(0.0), m.SunLight(0.0, math.sin(math.radians(-1.0))), "below the horizon, the planet hides it");
        }

        // Dark, not black: twilight brightens the sky above the night floor, and well into the night
        // the floor is all that is left.
        [Test]
        public void TheNightSkyIsDarkButNotBlack()
        {
            var m   = Model(Earth);
            var p   = new double3(0, Earth.Radius + 2.0, 0);
            var up  = new double3(0, 1, 0);
            var day = m.Sky(p, up, Sun(60), 16);

            var twilight = m.Sky(p, up, Sun(-3), 16);
            Assert.Greater(Luminance(twilight), Luminance(Air.NightSky) * 1.2, "twilight is above the night floor");

            var night = m.Sky(p, up, Sun(-20), 16);
            Assert.AreEqual(Luminance(Air.NightSky), Luminance(night), 1e-9, "deep night is the night floor");
            Assert.Greater(Luminance(night), 0.0, "which is not black");
            Assert.Less(Luminance(night), 0.05 * Luminance(day), "and much darker than day");

            var sky = m.SkyAmbient(p, Sun(-20), 4, 6, 8);
            var n   = m.Ambient(up, p, sky, m.GroundAmbient(p, Sun(-20), sky));
            Assert.Greater(Luminance(n), Luminance(Air.NightAmbient), "the ground still has its night ambient");
        }

        // From orbit the air is a blue rim round the planet, and above it the sky is the night floor
        // alone: no fade, just nothing to scatter.
        [Test]
        public void FromOrbitTheLimbIsBlueAndSpaceIsDark()
        {
            var m   = Model(Earth);
            var eye = new double3(0, 0, -3 * Earth.Radius);
            var L   = math.normalize(new double3(0.3, 1.0, -0.2));

            var limb = m.Sky(eye, Tangent(eye, Earth.Radius + 15000.0), L, 16);
            BlueDominant(limb, "the lit limb from orbit");
            Assert.Greater(Luminance(limb), 10 * Luminance(Air.NightSky), "and visible against space");

            var space = m.Sky(eye, new double3(0, 0, -1), L, 16);
            Assert.AreEqual(Air.NightSky, space, "above the air, the night floor alone");

            var disc = m.Sky(eye, math.normalize(new double3(0, 0.4 * Earth.Radius, 0) - eye), L, 16);
            Assert.Greater(Luminance(disc), Luminance(limb) * 0.2, "the disc is lit through the air");
        }

        [Test]
        public void TheRimStrengthRaisesOnlyGrazingRaysFromOutside()
        {
            var plain = Model(Earth);
            var rimmed = Air;
            rimmed.RimStrength = 2.0;
            var rim = AtmosphereModel.Create(Earth, rimmed);

            var eye  = new double3(0, 0, -3 * Earth.Radius);
            var L    = math.normalize(new double3(0.3, 1.0, -0.2));
            var limb = Tangent(eye, Earth.Radius + 15000.0);
            Assert.Greater(Luminance(rim.Sky(eye, limb, L, 16)), 1.5 * Luminance(plain.Sky(eye, limb, L, 16)), "the limb is raised");

            var ground = new double3(0, Earth.Radius + 2.0, 0);
            Assert.AreEqual(plain.Sky(ground, new double3(0, 1, 0), Sun(60), 16), rim.Sky(ground, new double3(0, 1, 0), Sun(60), 16),
                "a ray from inside the air is untouched");
        }

        // The ambient crosses the terminator without a step: twilight sky lights the ground after the
        // sun has set.
        [Test]
        public void TheAmbientIsContinuousAcrossTheTerminator()
        {
            var m = Model(Earth);
            var p = new double3(0, Earth.Radius + 2.0, 0);
            double last = Luminance(m.SkyAmbient(p, Sun(4.0), 4, 8, 12)), largest = 0.0, peak = last;
            for (double e = 3.75; e >= -4.0; e -= 0.25)
            {
                double now = Luminance(m.SkyAmbient(p, Sun(e), 4, 8, 12));
                largest = math.max(largest, math.abs(now - last));
                peak    = math.max(peak, now);
                last    = now;
            }
            Assert.Less(largest, 0.1 * peak, "no quarter degree of the sun moves the ambient by a tenth of its value at 4 degrees");
        }

        // Inside a ring and over a plane the same model gives a blue day sky: it is the topology's
        // geometry that changes, not the sky's rules.
        [Test]
        public void EveryTopologyHasABlueDaySky()
        {
            // The ring's sun leans along its axis, so it reaches the floor through a rim; across the axis it
            // is behind the far wall, and the same sky is the night's.
            var ringFloor = new double3(0, -Ring.Radius + 2.0, 300000.0);
            var ringUp    = new double3(0, 1, 0);
            var ring      = Model(Ring);
            double3 ringDay = ring.Sky(ringFloor, ringUp, math.normalize(new double3(0.2, 0.6, -0.8)), 16);
            BlueDominant(ringDay, "the ring's zenith");
            Assert.Greater(Luminance(ringDay), 10.0 * Luminance(Air.NightSky), "the ring's day sky is lit");
            double3 ringShadowed = ring.Sky(ringFloor, ringUp, math.normalize(new double3(0.5, 1, 0)), 16);
            Assert.Less(Luminance(ringShadowed), 0.1 * Luminance(ringDay), "behind the far wall the ring's sky is still lit");

            var plane = Model(Plane);
            BlueDominant(plane.Sky(new double3(0, 2, 0), new double3(0, 1, 0), Sun(60), 16), "the plane's zenith");

            var terrariumAir = Air;
            terrariumAir.Height = Terrarium.Radius;
            var drum = AtmosphereModel.Create(Terrarium, terrariumAir);
            var drumSky = drum.Sky(new double3(0, -Terrarium.Radius + 2.0, 15000.0), new double3(0, 1, 0), math.normalize(new double3(0.3, 1, 0)), 16);
            Assert.Greater(Luminance(drumSky), Luminance(Air.NightSky), "the terrarium's air scatters");
        }

        // ---- What Create refuses ------------------------------------------------------------------

        [Test]
        public void CreateRefusesAirItCannotDraw()
        {
            AssertRefused("no height", (ref AtmosphereScattering a) => a.Height = 0.0);
            AssertRefused("an infinite height", (ref AtmosphereScattering a) => a.Height = double.PositiveInfinity);
            AssertRefused("negative Rayleigh", (ref AtmosphereScattering a) => a.RayleighScatter = new double3(-1e-6, 1e-5, 3e-5));
            AssertRefused("NaN Rayleigh", (ref AtmosphereScattering a) => a.RayleighScatter = new double3(double.NaN, 1e-5, 3e-5));
            AssertRefused("no Rayleigh scale height", (ref AtmosphereScattering a) => a.RayleighScaleHeight = 0.0);
            AssertRefused("negative Mie", (ref AtmosphereScattering a) => a.MieScatter = -1e-6);
            AssertRefused("negative Mie absorption", (ref AtmosphereScattering a) => a.MieAbsorption = -0.1);
            AssertRefused("no Mie scale height", (ref AtmosphereScattering a) => a.MieScaleHeight = 0.0);
            AssertRefused("a beam", (ref AtmosphereScattering a) => a.MieAnisotropy = 1.0);
            AssertRefused("negative anisotropy", (ref AtmosphereScattering a) => a.MieAnisotropy = -0.2);
            AssertRefused("negative intensity", (ref AtmosphereScattering a) => a.SkyIntensity = -1.0);
            AssertRefused("negative multiple scattering", (ref AtmosphereScattering a) => a.MultiScatter = -0.1);
            AssertRefused("an albedo over 1", (ref AtmosphereScattering a) => a.GroundAlbedo = new double3(1.2, 0.2, 0.2));
            AssertRefused("a negative night sky", (ref AtmosphereScattering a) => a.NightSky = new double3(-0.1, 0, 0));
            AssertRefused("a negative night ambient", (ref AtmosphereScattering a) => a.NightAmbient = new double3(0, -0.1, 0));
            AssertRefused("a negative reflected light", (ref AtmosphereScattering a) => a.ReflectedLight = new double3(0, 0, -0.1));
            AssertRefused("a negative rim", (ref AtmosphereScattering a) => a.RimStrength = -1.0);
            AssertRefused("air too thick for the noon sun", (ref AtmosphereScattering a) => a.RayleighScatter = new double3(1e-2));
            AssertRefused("air thick enough to overflow the tables", (ref AtmosphereScattering a) => a.RayleighScatter = new double3(5.8e-6, 13.5e-6, 1.5e-3));
            AssertRefused("an intensity past the tables", (ref AtmosphereScattering a) => a.SkyIntensity = 1e4);
            AssertRefused("negative ozone", (ref AtmosphereScattering a) => a.OzoneAbsorption = new double3(0, -1e-6, 0));
            AssertRefused("an ozone layer of no width", (ref AtmosphereScattering a) => a.OzoneWidth = 0.0);
            AssertRefused("a NaN ozone centre", (ref AtmosphereScattering a) => a.OzoneCentre = double.NaN);
            Assert.DoesNotThrow(() => AtmosphereModel.Create(Earth, Air), "the defaults");
        }

        // ---- A cylinder's own shadow --------------------------------------------------------------------

        // Inside a cylinder the sun reaches a point only through a rim. A sun across the axis is behind the
        // far wall everywhere; leaning along the axis it lights the floor near the rim it shines in through
        // and not the floor far from it, by a margin smoothed over the sun's disc; and a sphere or a plane
        // never shadows itself here.
        [Test]
        public void ACylinderShadowsItselfButNotThroughItsRims()
        {
            double r = Air.SunAngularRadius;
            double3 Floor(double z) => new double3(0, -Ring.Radius + 2.0, z);
            double3 Leaning(double fromAxisDeg)
            {
                double b = math.radians(fromAxisDeg);
                return new double3(0, math.sin(b), -math.cos(b)); // up from the floor, and towards the z = 0 rim
            }

            Assert.AreEqual(0.0, AtmosphereShell.SunVisibility(Ring, Floor(625000.0), math.normalize(new double3(0.3, 1, 0)), r),
                "a sun across the axis lights nothing inside");
            Assert.AreEqual(1.0, AtmosphereShell.SunVisibility(Ring, Floor(100000.0), Leaning(30.0), r),
                "near the rim the sun leans in through, the floor is lit");
            Assert.AreEqual(0.0, AtmosphereShell.SunVisibility(Ring, Floor(1200000.0), Leaning(70.0), r),
                "far from that rim, with the sun steep, the far wall is in the way");
            Assert.AreEqual(0.0, AtmosphereShell.SunVisibility(Ring, Floor(100000.0), new double3(0, -0.6, -0.8), r),
                "a sun below the floor's horizon");

            // Along the floor from the rim the sun shines in through, the light goes once, smoothly: no step
            // between neighbouring points is more than a small share, and it ends in shadow.
            double last = 1.0;
            int fallingSteps = 0;
            for (double z = 0.0; z <= Ring.Length; z += 1000.0)
            {
                double v = AtmosphereShell.SunVisibility(Ring, Floor(z), Leaning(80.0), r);
                Assert.LessOrEqual(v, last + 1e-12, $"the light comes back at z = {z}");
                Assert.Less(last - v, 0.2, $"a hard edge at z = {z}");
                if (v < last) fallingSteps++;
                last = v;
            }
            Assert.AreEqual(0.0, last, "the far end of the floor is lit");
            Assert.Greater(fallingSteps, 5, "the penumbra is not spread over several points");

            Assert.AreEqual(1.0, AtmosphereShell.SunVisibility(Earth, new double3(0, Earth.Radius, 0), new double3(0, -1, 0), r),
                "a sphere's own shadow is the table's, not this");
            Assert.AreEqual(1.0, AtmosphereShell.SunVisibility(Plane, new double3(0, 2, 0), new double3(0, -1, 0), r));
        }

        // ---- A ring's reflected light -----------------------------------------------------------------

        // The day side lights the night side from overhead: whole at midnight, falling to nothing at the
        // terminators and by day, whatever way the surface faces; always from away from the sun across the
        // axis, as the sun turns; less as the sun leans along the axis, and nothing where it has no
        // direction. No other world has any.
        [Test]
        public void ARingsDaySideLightsItsNightSide()
        {
            var air = Air;
            air.ReflectedLight = new double3(0.04, 0.05, 0.06);
            var ring = AtmosphereModel.Create(Ring, air);
            double lean = math.sqrt(0.5);

            for (int hour = 0; hour < 24; hour++)
            {
                double  a     = hour * math.PI_DBL / 12.0;
                double3 toSun = new double3(math.cos(a), math.sin(a), 1.0) * lean;
                double3 midnight = new double3(-math.cos(a), -math.sin(a), 0.0); // up, where the sun is under the floor
                double3 noon = -midnight, dawn = new double3(-midnight.y, midnight.x, 0.0);

                double3 overhead = ring.ReflectedLight(midnight, toSun, out double3 toGlow);
                Assert.AreEqual(1.0, math.dot(toGlow, midnight), 1e-12, "the glow comes from away from the sun");
                Assert.AreEqual(air.ReflectedLight.y * lean, overhead.y, 1e-12, "midnight, by the sun's share across the axis");
                Assert.AreEqual(air.ReflectedLight.y * lean, ring.Reflected(midnight, midnight, toSun).y, 1e-12, "level ground at midnight");

                foreach (double3 n in new[] { noon, -noon, dawn, -dawn, toSun, -toSun })
                {
                    Assert.AreEqual(0.0, math.cmax(ring.Reflected(n, noon, toSun)), "nothing on the day side, whichever way it faces");
                    Assert.AreEqual(0.0, math.cmax(ring.Reflected(n, dawn, toSun)), 1e-12, "nothing at the terminator");
                }

                // Round the floor from midnight to the terminator it only falls.
                double last = double.PositiveInfinity;
                for (int i = 0; i <= 90; i++)
                {
                    double  b = math.radians((double)i);
                    double3 u = midnight * math.cos(b) + dawn * math.sin(b);
                    double  v = ring.Reflected(u, u, toSun).y;
                    Assert.Less(v, last + 1e-15, $"{i} degrees from midnight");
                    last = v;
                }
            }

            var floor = new double3(0, 1, 0);
            Assert.Greater(ring.Reflected(floor, floor, new double3(0, -1, 0)).y, ring.Reflected(floor, floor, math.normalize(new double3(0, -1, 2))).y,
                "a sun leaning along the axis lights the day side less");
            double3 along = ring.ReflectedLight(floor, new double3(0, 0, 1), out double3 none);
            Assert.AreEqual(0.0, math.cmax(along), "a sun along the axis");
            Assert.IsTrue(math.all(math.isfinite(none)), "and no NaN with it");

            double3 below = new double3(0, -1, 0);
            Assert.AreEqual(0.0, math.cmax(AtmosphereModel.Create(Earth, air).Reflected(floor, floor, below)), "a planet");
            Assert.AreEqual(0.0, math.cmax(AtmosphereModel.Create(Plane, air).Reflected(floor, floor, below)), "a plane");
            air.AxialLight = true; air.AxialLightRadius = 200.0; air.Height = Terrarium.Radius;
            Assert.AreEqual(0.0, math.cmax(AtmosphereModel.Create(Terrarium, air).Reflected(floor, floor, below)), "an axial light");
        }

        // ---- An axial light -------------------------------------------------------------------------

        // A drum lit by a line along its axis: every point's light is its own up, nothing shadows it,
        // the sky overhead is as lit near a rim as half way along, whatever the scene's sun direction,
        // and the sun tube is where a ray up meets it. Create refuses one off a cylinder or outside it.
        [Test]
        public void AnAxialLightLightsTheDrumFromItsAxis()
        {
            var air = Air;
            air.Height           = Terrarium.Radius;
            air.AxialLight       = true;
            air.AxialLightRadius = 200.0;
            var drum = AtmosphereModel.Create(Terrarium, air);
            Assert.IsTrue(drum.Axial);

            double3 Floor(double angle, double z) =>
                new double3(math.cos(angle), math.sin(angle), 0) * (Terrarium.Radius - 2.0) + new double3(0, 0, z);
            var anySun = math.normalize(new double3(0.3, -0.2, 0.9));
            foreach (double angle in new[] { 0.0, 1.0, 4.0 })
            foreach (double z in new[] { 500.0, 15000.0, 29500.0 })
            {
                double3 p = Floor(angle, z);
                drum.Altitude(p, out double3 up);
                Assert.AreEqual(1.0, math.dot(drum.LightDirection(p, anySun), up), 1e-12, "the light is overhead");
                Assert.AreEqual(1.0, drum.SunVisibility(p, anySun), "an axial light casts no self-shadow");
            }

            var upMiddle = new double3(0, 1, 0);
            double3 middle = drum.Sky(new double3(0, -Terrarium.Radius + 2.0, 15000.0), upMiddle, anySun, 32);
            double3 nearRim = drum.Sky(new double3(0, -Terrarium.Radius + 2.0, 500.0), upMiddle, anySun, 32);
            BlueDominant(middle, "the drum's zenith");
            Assert.Greater(Luminance(middle), 10.0 * Luminance(Air.NightSky), "the drum's sky is lit");
            Assert.AreEqual(Luminance(middle), Luminance(nearRim), 0.05 * Luminance(middle), "near a rim the sky is as lit");

            double tube = AtmosphereShell.AxialTubeDistance(Terrarium, new double3(0, -Terrarium.Radius + 2.0, 15000.0), upMiddle, 200.0, out double nearness);
            Assert.AreEqual(Terrarium.Radius - 2.0 - 200.0, tube, 1e-6, "a ray up meets the tube");
            Assert.AreEqual(0.0, nearness, 1e-9);
            Assert.AreEqual(double.PositiveInfinity,
                AtmosphereShell.AxialTubeDistance(Terrarium, new double3(0, -Terrarium.Radius + 2.0, 15000.0), new double3(0, 0, 1), 200.0, out _),
                "a ray along the floor misses it");

            var onSphere = Air;
            onSphere.AxialLight = true;
            onSphere.AxialLightRadius = 200.0;
            Assert.Throws<ArgumentOutOfRangeException>(() => AtmosphereModel.Create(Earth, onSphere), "an axial light on a sphere");
            var tooWide = air;
            tooWide.AxialLightRadius = Terrarium.Radius;
            Assert.Throws<ArgumentOutOfRangeException>(() => AtmosphereModel.Create(Terrarium, tooWide), "a tube as wide as the drum");
        }

        // ---- Ozone ---------------------------------------------------------------------------------

        // The layer's column is the tent's integral: half its width in all, and a step's depth is exact
        // for an altitude linear along it, against a fine sum, on climbs across the tent's corners.
        [Test]
        public void TheOzoneColumnIsTheTentsIntegral()
        {
            const double centre = 25000.0, half = 15000.0;
            Assert.AreEqual(0.0, AtmosphereModel.OzoneColumn(9000.0, centre, half));
            Assert.AreEqual(half / 2.0, AtmosphereModel.OzoneColumn(centre, centre, half), 1e-9);
            Assert.AreEqual(half, AtmosphereModel.OzoneColumn(41000.0, centre, half));
            foreach (var (a, b) in new[] { (0.0, 80000.0), (5000.0, 12000.0), (24000.0, 26000.0), (38000.0, 45000.0), (25000.0, 25000.5), (60000.0, 20000.0) })
            {
                const int n = 200000;
                double sum = 0.0, len = 1000.0;
                for (int i = 0; i < n; i++)
                    sum += AtmosphereModel.OzoneDensity(a + (b - a) * (i + 0.5) / n, centre, half) * len / n;
                Assert.AreEqual(sum, AtmosphereModel.OzoneStepDepth(a, b, len, centre, half), 1e-6 * len,
                    $"a step from {a} m to {b} m");
            }
        }

        // Ozone absorbs orange, so with the sun just set the zenith, lit through the long low path of
        // the sun's light, keeps its blue against red and green; and it changes the noon zenith little.
        [Test]
        public void OzoneKeepsTheTwilightZenithBlue()
        {
            var with = Model(Earth);
            var noOzone = Air;
            noOzone.OzoneAbsorption = 0.0;
            var without = AtmosphereModel.Create(Earth, noOzone);
            var eye = new double3(0, Earth.Radius + 2.0, 0);
            var up  = new double3(0, 1, 0);

            double3 twilightWith    = with.Sky(eye, up, Sun(-2.0), 32);
            double3 twilightWithout = without.Sky(eye, up, Sun(-2.0), 32);
            double BlueShare(double3 c) => c.z / (c.x + c.y + c.z);
            Assert.Greater(BlueShare(twilightWith), BlueShare(twilightWithout) + 0.05,
                $"twilight zenith with ozone {twilightWith}, without {twilightWithout}");

            double3 noonWith = with.Sky(eye, up, Sun(60.0), 32), noonWithout = without.Sky(eye, up, Sun(60.0), 32);
            Assert.AreEqual(noonWithout.z, noonWith.z, 0.05 * noonWithout.z, "the noon zenith's blue");
        }

        delegate void Mutation(ref AtmosphereScattering a);

        static void AssertRefused(string what, Mutation mutate)
        {
            var a = Air;
            mutate(ref a);
            Assert.Throws<ArgumentOutOfRangeException>(() => AtmosphereModel.Create(Earth, a), what);
        }
    }
}
