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
                double3 skyExact = model.SkyAmbient(p, toSun, 12, 16, 48);
                double3 skyRead  = AtmosphereTables.Sample(aTable, AtmosphereTables.AmbientWidth, AtmosphereTables.AmbientHeight,
                    AtmosphereTables.Coordinates(alt, mu, model.Air.Height, AtmosphereTables.AmbientWidth, AtmosphereTables.AmbientHeight));
                Assert.AreEqual(skyExact.z, skyRead.z, 0.002 + 0.08 * skyExact.z, $"the sky's blue ambient at {alt} m, {deg} degrees");
                Assert.AreEqual(skyExact.x, skyRead.x, 0.002 + 0.08 * skyExact.x, $"the sky's red ambient at {alt} m, {deg} degrees");
            }
        }

        // The scene's ambient probe (A7), read back through Unity's own SphericalHarmonicsL2.Evaluate,
        // which is what SampleSH draws in a Skybox-mode scene (AtmosphereSkyTests.AScriptSetProbeIsDrawn):
        // for a surface of any normal it is the terrain shader's ambient there, lerp(ground, sky,
        // (1 + n.up) / 2) + night, from the same tables, in the light's colour, on a sphere and a ring.
        [TestCase(0)]
        [TestCase(1)]
        public void TheProbeIsTheShadersAmbient(int world)
        {
            SurfaceDef surface = world == 0 ? Earth : Ring;
            var model = AtmosphereModel.Create(surface, AtmosphereScattering.EarthLike);
            _luts = new AtmosphereLuts();
            _luts.Bake(model);

            // On the ring, half way along: the tables assume the sky depends on the altitude and the sun's
            // angle alone, which inside a cylinder holds only where the table was baked. 125 km towards
            // a rim the probe facing up is 12% over the exact model with the sun 6 degrees up (A3).
            double3 p = world == 0 ? math.normalize(new double3(0.3, 0.8, -0.5)) * (Earth.Radius + 400.0)
                                   : new double3(math.cos(2.0), math.sin(2.0), 0.0) * (Ring.Radius - 400.0) + new double3(0, 0, 0.5 * Ring.Length);
            var light = new Color(1.2f, 1.0f, 0.7f);
            var normals = new Vector3[64];
            var rng = new Unity.Mathematics.Random(7);
            for (int i = 0; i < normals.Length; i++) normals[i] = (Vector3)(float3)math.normalize(rng.NextFloat3Direction());

            foreach (double sunDegrees in new[] { 50.0, 6.0, -15.0 })
            {
                model.Altitude(p, out double3 up);
                double3 helper = math.abs(up.z) < 0.9 ? new double3(0, 0, 1) : new double3(1, 0, 0);
                double3 east   = math.normalize(math.cross(helper, up));
                double  e      = math.radians(sunDegrees);
                // On the ring the sun leans along the axis, so it reaches the floor through a rim rather
                // than from behind the far wall, where the ring's own shadow would leave only the night.
                double3 level  = world == 0 ? east : math.normalize(east * 0.5 + new double3(0, 0, 0.866));
                double3 toSun  = up * math.sin(e) + level * math.cos(e);
                double  shadow = model.SunVisibility(p, toSun);
                if (sunDegrees > 0.0) Assert.Greater(shadow, 0.99, $"world {world}, sun {sunDegrees} degrees: the point is in shadow");

                var sh = _luts.AmbientProbe(model, p, toSun, light);
                var got = new Color[normals.Length];
                sh.Evaluate(normals, got);

                AtmosphereTables.AmbientAt(model, _luts.SunTable(model.Air.Height), _luts.AmbientTable, p, toSun,
                                           out double3 sky, out double3 ground, out _);
                for (int i = 0; i < normals.Length; i++)
                {
                    double  skyView = 0.5 + 0.5 * math.dot((double3)(float3)normals[i], up);
                    double3 want    = (math.lerp(ground, sky, skyView) * shadow + model.Air.NightAmbient) * new double3(light.r, light.g, light.b);
                    var     g       = new double3(got[i].r, got[i].g, got[i].b);
                    Assert.IsTrue(math.all(math.abs(g - want) <= 1e-6 + 1e-5 * want),
                        $"world {world}, sun {sunDegrees} degrees, normal {normals[i]}: {g} against {want}");
                }
                // Against the model integrated exactly, through the shader's split, where the sun is up:
                // within the ambient table's 8%, facing up. The table's sky is the one baked in its own
                // frame (AtmosphereTables.Frame), by altitude and the sun's angle alone.
                if (sunDegrees <= 0.0) continue;
                AtmosphereTables.Frame(surface, model.Air.Height, model.Altitude(p, out _), math.sin(e), out double3 fp, out double3 fs);
                double3 exact = model.SkyAmbient(fp, fs, 12, 16, 48) + model.Air.NightAmbient;
                var upward = new Color[1];
                sh.Evaluate(new[] { (Vector3)(float3)up }, upward);
                Assert.AreEqual(exact.z * light.b, upward[0].b, 0.002 + 0.08 * exact.z * light.b,
                    $"world {world}, sun {sunDegrees} degrees: the probe facing up against the model's sky ambient");
            }
        }

        // A ring's reflected light reaches the ambient probe as the light from one direction it is: within a
        // tenth of its clamped cosine for a surface of any normal, and nothing by day.
        [Test]
        public void TheProbeHoldsARingsReflectedLight()
        {
            var air  = AtmosphereScattering.EarthLike;
            var dark = AtmosphereModel.Create(Ring, air);
            air.ReflectedLight = new double3(0.3, 0.4, 0.5);
            var model = AtmosphereModel.Create(Ring, air);
            _luts = new AtmosphereLuts();
            _luts.Bake(model);

            var rng = new Unity.Mathematics.Random(11);
            var normals = new Vector3[256];
            for (int i = 0; i < normals.Length; i++) normals[i] = (Vector3)(float3)rng.NextFloat3Direction();
            var with = new Color[normals.Length]; var without = new Color[normals.Length];
            for (int a = 0; a < 12; a++)
            {
                double  turn  = a * math.PI_DBL / 6.0;
                double3 p     = new double3(0.6, -0.8, 0) * (Ring.Radius - 400.0) + new double3(0, 0, 0.5 * Ring.Length);
                double3 toSun = new double3(math.cos(turn), math.sin(turn), 1.0) * math.sqrt(0.5);
                model.Altitude(p, out double3 up);
                _luts.AmbientProbe(model, p, toSun, Color.white).Evaluate(normals, with);
                _luts.AmbientProbe(dark, p, toSun, Color.white).Evaluate(normals, without);
                double3 glow = model.ReflectedLight(up, toSun, out _);
                for (int i = 0; i < normals.Length; i++)
                    Assert.AreEqual(model.Reflected((float3)normals[i], up, toSun).z, with[i].b - without[i].b, 0.1 * glow.z + 1e-6,
                         $"turn {a}, normal {normals[i]}");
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
            // Measured on Earth with ozone and 32 ambient steps: 44-70 ms in the Editor, the higher with
            // its window in the background. A bake runs at a build and when the settings change, never a
            // frame; the ceiling catches a bake gone managed or a table grown, not a slow machine.
            Assert.Less(best, 100.0, "a bake, which the plan first put at 30 ms");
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
                Assert.IsTrue(math.all(math.abs(a.OzoneAbsorption - e.OzoneAbsorption) < 1e-6 * e.OzoneAbsorption + 1e-15), $"ozone {a.OzoneAbsorption}, to a float's precision");
                Assert.AreEqual(e.OzoneCentre, a.OzoneCentre);
                Assert.AreEqual(e.OzoneWidth, a.OzoneWidth);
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
