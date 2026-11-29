using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using Sonoma.Core.Rendering;
using Sonoma.Core.Surface;
using Sonoma.Systems.Configuration;

namespace Sonoma.Tests
{
    // The atmosphere's tables as Burst bakes them (Docs/Atmosphere_Plan.md, A3): against the managed
    // texel functions, against the model between texels, the bake's time, and the globals. Editor-only:
    // it runs the Burst jobs and makes textures.
    public class AtmosphereLutTests
    {
        static readonly SurfaceDef Earth = SurfaceDef.CubeSphere(6371000.0);
        static readonly SurfaceDef Ring  = SurfaceDef.Cylinder(1592750.0, 1250000.0, 8, 1);

        AtmosphereLuts _luts;

        [TearDown]
        public void TearDown()
        {
            _luts?.Dispose();
            _luts = null;
        }

        internal static double3[] Read(Texture2D t)
        {
            NativeArray<half4> data = t.GetPixelData<half4>(0);
            var result = new double3[data.Length];
            for (int i = 0; i < data.Length; i++)
                result[i] = new double3(data[i].x, data[i].y, data[i].z);
            return result;
        }

        static void Close(double3 expected, double3 actual, string what)
        {
            // Half precision holds 11 bits: 5e-4 of a value. Burst's exp adds nothing that shows.
            double3 tolerance = 1e-5 + 2e-3 * math.abs(expected);
            Assert.IsTrue(math.all(math.abs(expected - actual) <= tolerance), $"{what}: {actual} against {expected}");
        }

        [TestCase(0)]
        [TestCase(1)]
        public void BurstBakeMatchesTheManagedTexels(int world)
        {
            var model = AtmosphereModel.Create(world == 0 ? Earth : Ring, AtmosphereScattering.EarthLike);
            _luts = new AtmosphereLuts();
            _luts.Bake(model);
            double3[] transmittance = Read(_luts.Transmittance);
            double3[] ambient       = Read(_luts.Ambient);

            int tw = AtmosphereTables.TransmittanceWidth, th = AtmosphereTables.TransmittanceHeight;
            for (int i = 0; i < transmittance.Length; i += 7)
                Close(AtmosphereTables.TransmittanceTexel(model, i % tw, i / tw), transmittance[i], $"transmittance texel {i}");

            // The ambient read against the transmittance the bake stored, so only the ambient's own
            // arithmetic is compared.
            var sun = new TableSun<ArrayTable> { Table = new ArrayTable { Data = transmittance, Width = tw }, Top = model.Air.Height };
            int aw = AtmosphereTables.AmbientWidth;
            for (int i = 0; i < ambient.Length; i += 5)
                Close(AtmosphereTables.AmbientTexel(model, i % aw, i / aw, sun), ambient[i], $"ambient texel {i}");

            Assert.Greater(transmittance[th / 2 * tw + tw - 1].z, 0.5, "the sun reaches the middle of the air");
        }

        // The tables read between texels, as the shader reads them, against the model integrated
        // exactly: within a few percent, away from the sphere's horizon.
        [Test]
        public void TheTablesFollowTheModel()
        {
            var model = AtmosphereModel.Create(Earth, AtmosphereScattering.EarthLike);
            _luts = new AtmosphereLuts();
            _luts.Bake(model);
            var tTable = new ArrayTable { Data = Read(_luts.Transmittance), Width = AtmosphereTables.TransmittanceWidth };
            var aTable = new ArrayTable { Data = Read(_luts.Ambient), Width = AtmosphereTables.AmbientWidth };

            foreach (double alt in new[] { 5.0, 2500.0, 12000.0 })
            foreach (double deg in new[] { 6.0, 25.0, 60.0 })
            {
                double mu = math.sin(math.radians(deg));
                double3 sunExact = model.SunLight(alt, mu);
                double3 sunRead  = AtmosphereTables.Sample(tTable, AtmosphereTables.TransmittanceWidth, AtmosphereTables.TransmittanceHeight,
                    AtmosphereTables.Coordinates(alt, mu, model.Air.Height, AtmosphereTables.TransmittanceWidth, AtmosphereTables.TransmittanceHeight));
                Assert.AreEqual(sunExact.x, sunRead.x, 0.005 + 0.02 * sunExact.x, $"the sun's red at {alt} m, {deg} degrees");
                Assert.AreEqual(sunExact.z, sunRead.z, 0.005 + 0.02 * sunExact.z, $"the sun's blue at {alt} m, {deg} degrees");

                AtmosphereTables.Frame(Earth, model.Air.Height, alt, mu, out double3 p, out double3 toSun);
                double3 skyExact = model.SkyAmbient(p, toSun, 8, 12, 24);
                double3 skyRead  = AtmosphereTables.Sample(aTable, AtmosphereTables.AmbientWidth, AtmosphereTables.AmbientHeight,
                    AtmosphereTables.Coordinates(alt, mu, model.Air.Height, AtmosphereTables.AmbientWidth, AtmosphereTables.AmbientHeight));
                Assert.AreEqual(skyExact.z, skyRead.z, 0.002 + 0.08 * skyExact.z, $"the sky's blue ambient at {alt} m, {deg} degrees");
                Assert.AreEqual(skyExact.x, skyRead.x, 0.002 + 0.08 * skyExact.x, $"the sky's red ambient at {alt} m, {deg} degrees");
            }
        }

        // Quick enough to bake again whenever the settings change, during play and in edit mode.
        [Test]
        public void ABakeIsQuick()
        {
            var model = AtmosphereModel.Create(Earth, AtmosphereScattering.EarthLike);
            _luts = new AtmosphereLuts();
            _luts.Bake(model); // compiles and warms the jobs
            double best = double.MaxValue;
            for (int i = 0; i < 3; i++)
            {
                _luts.Bake(model);
                best = math.min(best, _luts.LastBakeMs);
            }
            TestContext.WriteLine($"Best of three bakes: {best:F1} ms");
            Assert.Less(best, 60.0, "a bake, which the plan's target puts at 30 ms");
        }

        [Test]
        public void TheTablesAreBoundAsGlobalsAndUnboundWhenFreed()
        {
            var model = AtmosphereModel.Create(Earth, AtmosphereScattering.EarthLike);
            _luts = new AtmosphereLuts();
            _luts.Bake(model);
            _luts.Push();
            AtmosphereLuts.PushModel(model, new Vector4(0.99f, 20f, 0.5f, 0f));

            Assert.AreSame(_luts.Transmittance, Shader.GetGlobalTexture(AtmosphereLuts.TransmittanceGlobal));
            Assert.AreSame(_luts.Ambient, Shader.GetGlobalTexture(AtmosphereLuts.AmbientGlobal));
            Assert.AreEqual(AtmosphereTables.TransmittanceWidth, _luts.Transmittance.width);
            Assert.AreEqual(AtmosphereTables.AmbientHeight, _luts.Ambient.height);
            Assert.AreEqual(TextureFormat.RGBAHalf, _luts.Transmittance.format);
            Assert.AreEqual(1f, Shader.GetGlobalVector("_SonomaSunAbove").w, "air");
            Assert.AreEqual(80000f, Shader.GetGlobalVector("_SonomaAirShape").x, "the top of the air");

            _luts.Dispose();
            _luts = null;
            Assert.AreSame(Texture2D.blackTexture, Shader.GetGlobalTexture(AtmosphereLuts.TransmittanceGlobal), "freed tables are unbound");
            Assert.AreEqual(0f, Shader.GetGlobalVector("_SonomaSunAbove").w, "and the shader reads no air");
        }

        // A new AtmosphereSettings describes AtmosphereScattering.EarthLike: its colours are the defaults
        // in sRGB, to the rounding of four decimals.
        [Test]
        public void TheSettingsDefaultsAreEarthLike()
        {
            var settings = ScriptableObject.CreateInstance<AtmosphereSettings>();
            try
            {
                AtmosphereScattering a = settings.ToScattering(linear: true), e = AtmosphereScattering.EarthLike;
                Assert.AreEqual(e.Height, a.Height);
                Assert.IsTrue(math.all(math.abs(a.RayleighScatter - e.RayleighScatter) < 1e-6 * e.RayleighScatter), $"Rayleigh {a.RayleighScatter}, to a float's precision");
                Assert.AreEqual(e.MieScatter, a.MieScatter, 1e-6 * e.MieScatter);
                Assert.AreEqual(e.MieAbsorption, a.MieAbsorption, 1e-7);
                Assert.AreEqual(e.MieScaleHeight, a.MieScaleHeight);
                Assert.AreEqual(e.MieAnisotropy, a.MieAnisotropy, 1e-7);
                Assert.AreEqual(e.MultiScatter, a.MultiScatter);
                Assert.IsTrue(math.all(math.abs(a.GroundAlbedo - e.GroundAlbedo) < 1e-3), $"albedo {a.GroundAlbedo}");
                Assert.IsTrue(math.all(math.abs(a.NightSky - e.NightSky) < 1e-4), $"night sky {a.NightSky}");
                Assert.IsTrue(math.all(math.abs(a.NightAmbient - e.NightAmbient) < 1e-4), $"night ambient {a.NightAmbient}");
                Assert.DoesNotThrow(() => AtmosphereModel.Create(Earth, a));
            }
            finally
            {
                Object.DestroyImmediate(settings);
            }
        }
    }
}
