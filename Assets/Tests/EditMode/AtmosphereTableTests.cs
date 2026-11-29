using NUnit.Framework;
using Unity.Mathematics;
using Sonoma.Core.Rendering;
using Sonoma.Core.Surface;

namespace Sonoma.Tests
{
    // The tables' layout (Docs/Atmosphere_Plan.md, A3): texel coordinates and their inverse, the
    // bilinear read the shader repeats, and the frame each ambient texel is baked in. Pure, so it runs
    // out of the Editor too; the bake itself is AtmosphereLutTests'.
    public class AtmosphereTableTests
    {
        const double Top = 80000.0;

        struct Ramp : IAtmosphereTable
        {
            public double3 Texel(int x, int y) => new double3(x, y, x * 1000.0 + y);
        }

        [Test]
        public void TexelsSitAtTheirOwnCoordinates()
        {
            foreach (var (w, h) in new[] { (AtmosphereTables.TransmittanceWidth, AtmosphereTables.TransmittanceHeight),
                                           (AtmosphereTables.AmbientWidth, AtmosphereTables.AmbientHeight) })
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                double2 c = AtmosphereTables.Coordinates(AtmosphereTables.TexelAltitude(y, h, Top),
                                                         AtmosphereTables.TexelMu(x, w), Top, w, h);
                Assert.AreEqual(x, c.x, 1e-9, $"{w} x {h}: texel ({x}, {y}) in x");
                Assert.AreEqual(y, c.y, 1e-9, $"{w} x {h}: texel ({x}, {y}) in y");
            }

            Assert.AreEqual(-1.0, AtmosphereTables.TexelMu(0, 256));
            Assert.AreEqual(1.0, AtmosphereTables.TexelMu(255, 256));
            Assert.AreEqual(0.0, AtmosphereTables.TexelAltitude(0, 64, Top));
            Assert.AreEqual(Top, AtmosphereTables.TexelAltitude(63, 64, Top));
            Assert.Less(AtmosphereTables.TexelAltitude(8, 64, Top), 0.02 * Top, "rows crowd towards the ground");

            double2 outside = AtmosphereTables.Coordinates(-500.0, 2.0, Top, 256, 64);
            Assert.AreEqual(new double2(255, 0), outside, "below the base surface and past the zenith clamp to the edge");
        }

        [Test]
        public void TheReadIsExactOnTexelsAndBilinearBetween()
        {
            var t = new Ramp();
            Assert.AreEqual(t.Texel(17, 5), AtmosphereTables.Sample(t, 64, 16, new double2(17, 5)), "on a texel");
            Assert.AreEqual(t.Texel(63, 15), AtmosphereTables.Sample(t, 64, 16, new double2(63, 15)), "on the last texel");
            Assert.AreEqual(new double3(17.25, 5.5, 17255.5), AtmosphereTables.Sample(t, 64, 16, new double2(17.25, 5.5)), "between");
            Assert.AreEqual(t.Texel(0, 0), AtmosphereTables.Sample(t, 64, 16, new double2(-3, -1)), "clamped below");
            Assert.AreEqual(t.Texel(63, 15), AtmosphereTables.Sample(t, 64, 16, new double2(70, 20)), "clamped above");
        }

        // Every ambient texel is baked at a point whose local up is +Y, with the sun at the texel's mu
        // there, on every topology.
        [Test]
        public void EveryAmbientTexelIsBakedUnderItsOwnSun()
        {
            foreach (var s in new[] { SurfaceDef.CubeSphere(6371000.0), SurfaceDef.Cylinder(1592750.0, 1250000.0, 8, 1),
                                      SurfaceDef.Cylinder(10000.0, 30000.0, 8, 4), SurfaceDef.PlaneGrid(1000.0, 4, 4) })
            {
                double top = s.Type == SurfaceType.Cylinder ? math.min(Top, s.Radius) : Top;
                foreach (double h in new[] { 0.0, 0.3 * top, top })
                foreach (double mu in new[] { -1.0, -0.2, 0.0, 0.4, 1.0 })
                {
                    AtmosphereTables.Frame(s, top, h, mu, out double3 p, out double3 toSun);
                    Sonoma.Core.Quadtree.LodVertical.Altitude(s, p, out double altitude, out double3 up);
                    Assert.AreEqual(1.0, math.dot(up, new double3(0, 1, 0)), 1e-12, $"{s.Type}: up at h {h}");
                    Assert.AreEqual(mu, math.dot(up, toSun), 1e-12, $"{s.Type}: mu at h {h}");
                    double expected = s.Type == SurfaceType.Cylinder ? math.min(h, s.Radius - 1.0) : h;
                    Assert.AreEqual(expected, altitude, 1e-6 * math.max(1.0, s.Radius), $"{s.Type}: the altitude");
                }
            }
        }

        // The probe's L0 and L1 (A7) are the shader's ambient, lerp(ground, sky, (1 + n.up) / 2) + night,
        // for every normal and up, since that is linear in n: Unity's convolved convention evaluates them
        // as L0 + L1 (n . up).
        [Test]
        public void ProbeCoefficientsAreTheShadersAmbient()
        {
            var rng = new Unity.Mathematics.Random(11);
            for (int i = 0; i < 200; i++)
            {
                double3 sky = rng.NextDouble3(), ground = rng.NextDouble3(), night = 0.02 * rng.NextDouble3();
                double3 up = math.normalize(rng.NextDouble3Direction()), n = math.normalize(rng.NextDouble3Direction());
                AtmosphereTables.ProbeCoefficients(sky, ground, night, out double3 l0, out double3 l1);
                double3 want = math.lerp(ground, sky, 0.5 + 0.5 * math.dot(n, up)) + night;
                double3 got  = l0 + l1 * math.dot(n, up);
                Assert.IsTrue(math.all(math.abs(got - want) < 1e-12), $"{got} against {want}");
            }
        }

        // The sun read from a table baked by the texel function agrees with the model between texels,
        // away from the horizon, where the sphere's ground cuts it off within a texel.
        [Test]
        public void TheTableSunFollowsTheModel()
        {
            var model = AtmosphereModel.Create(SurfaceDef.PlaneGrid(1000.0, 4, 4), AtmosphereScattering.EarthLike);
            int w = AtmosphereTables.TransmittanceWidth, h = AtmosphereTables.TransmittanceHeight;
            var data = new double3[w * h];
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                data[y * w + x] = AtmosphereTables.TransmittanceTexel(model, x, y);
            var sun = new TableSun<ArrayTable> { Table = new ArrayTable { Data = data, Width = w }, Top = model.Air.Height };

            foreach (double alt in new[] { 10.0, 1500.0, 7000.0, 30000.0 })
            foreach (double deg in new[] { 3.0, 10.0, 33.3, 71.0 })
            {
                double  mu    = math.sin(math.radians(deg));
                double3 exact = model.SunLight(alt, mu);
                double3 read  = sun.Light(alt, mu);
                Assert.AreEqual(exact.x, read.x, 0.01 + 0.02 * exact.x, $"red at {alt} m, sun {deg} degrees");
                Assert.AreEqual(exact.z, read.z, 0.01 + 0.02 * exact.z, $"blue at {alt} m, sun {deg} degrees");
            }
            Assert.AreEqual(new double3(0.0), sun.Light(0.0, -0.5), "night on a plane");
        }
    }
}
