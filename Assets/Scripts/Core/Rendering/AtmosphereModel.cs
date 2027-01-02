using System;
using Unity.Mathematics;
using Sonoma.Core.Quadtree;
using Sonoma.Core.Surface;

namespace Sonoma.Core.Rendering
{
    // A world's air, as the scattering model reads it (Docs/Atmosphere_Plan.md, A4 and A8): what
    // AtmosphereSettings will hold, in the units the model works in. Linear colours; coefficients per
    // metre at the base surface. AtmosphereModel.Create validates it once.
    public struct AtmosphereScattering
    {
        public double  Height;              // metres: the top of the air above the base surface
        public double3 RayleighScatter;     // per metre, rgb
        public double  RayleighScaleHeight; // metres
        public double  MieScatter;          // per metre, grey
        public double  MieAbsorption;       // share of MieScatter: Mie extinction is MieScatter (1 + this)
        public double  MieScaleHeight;      // metres
        public double  MieAnisotropy;       // Henyey-Greenstein g, [0, 1)
        public double  SkyIntensity;        // multiplies what the air scatters
        public double  MultiScatter;        // the isotropic stand-in for light scattered more than once
        public double3 GroundAlbedo;        // the ground the sky's ambient bounces off, and the fallback ground
        public double3 NightSky;            // radiance added to every sky ray: dark, not black
        public double3 NightAmbient;        // added to the ground's ambient
        public double  RimStrength;         // raises what a ray entering from outside scatters at grazing incidence
        public double3 OzoneAbsorption;     // per metre at the ozone layer's peak, rgb; it absorbs and does not scatter
        public double  OzoneCentre;         // metres: the altitude of the layer's peak
        public double  OzoneWidth;          // metres: the layer's full width, a tent falling to 0 at half of it each side
        public double  SunAngularRadius;    // radians: the sun disc's, the width of a cylinder's shadow's penumbra
        public bool    AxialLight;          // a cylinder lit by a line along its axis, in place of a directional sun
        public double  AxialLightRadius;    // metres: that line's visible radius, the glowing tube the skybox draws
        public double3 ReflectedLight;      // a cylinder's night side lit by its day side, overhead: the light a surface
                                            // facing it takes, were the sun square to the axis; 0 is none

        // Earth's air at Earth's scale heights, with Mie for a visibility of about 120 km at the
        // surface, the haze the stress scenes ran before the model, and Earth's ozone: a layer peaking
        // at 25 km, from 10 to 40 km, which absorbs orange and keeps the twilight sky blue.
        public static AtmosphereScattering EarthLike => new AtmosphereScattering
        {
            Height              = 80000.0,
            RayleighScatter     = new double3(5.8e-6, 13.5e-6, 33.1e-6),
            RayleighScaleHeight = 8000.0,
            MieScatter          = 2.0e-5,
            MieAbsorption       = 0.1,
            MieScaleHeight      = 1200.0,
            MieAnisotropy       = 0.76,
            SkyIntensity        = 1.0,
            MultiScatter        = 0.5,
            GroundAlbedo        = new double3(0.2, 0.2, 0.2),
            NightSky            = new double3(0.0015, 0.002, 0.004),
            NightAmbient        = new double3(0.01, 0.012, 0.018),
            RimStrength         = 0.0,
            OzoneAbsorption     = new double3(0.650e-6, 1.881e-6, 0.085e-6),
            OzoneCentre         = 25000.0,
            OzoneWidth          = 30000.0,
            SunAngularRadius    = 0.5 * math.PI_DBL / 180.0,
        };
    }

    // The single-scattering model every sky shader evaluates (A1, A4), in double, UnityEngine-free.
    // SonomaSky.hlsl repeats it in float, reading the transmittance and ambient from tables
    // (AtmosphereLuts) that are baked from these functions.
    //
    // Units. Everything is per unit of the scene's directional light, whose colour is defined as the
    // sun seen at the zenith from the base surface: SunLight(0, 1) is exactly 1, and the sun above the
    // air is 1 / T(0, 1), bluer and brighter. Radiances are in Unity's units, where a white Lambert
    // surface lit by the light at normal incidence draws the light's colour: a physical radiance times
    // pi. A sky radiance and a lit ground colour are then directly comparable.
    //
    // In-scatter is integrated step by step: each step adds sigma_s / sigma_t x T_start x (1 - T_step),
    // the scattering integrated exactly against the extinction across the step, with the species
    // weighted by their own optical depths across it and the sun's light taken at its midpoint. That
    // stays within a few percent of a fine integration at the shader's 16 and 6 steps
    // (AtmosphereModelTests.FewStepsStayCloseToAFineIntegration); weighting by the midpoint's
    // densities instead missed Mie's 1.2 km layer under a 5 km step. The optical depth across a step
    // is exact for an altitude linear within it: exponentials for Rayleigh and Mie, and the tent's
    // piecewise quadratic for ozone, which absorbs and does not scatter. Densities read the altitude
    // clamped at 0, so a basin below the base surface has the air of the base surface rather than a
    // density that grows without bound.
    public readonly struct AtmosphereModel
    {
        // The sphere's sun transmittance integrates its ray in this many steps; the tables use it.
        public const int SunSteps = 64;

        public readonly SurfaceDef           Surface;
        public readonly AtmosphereScattering Air;
        public readonly double               MieExtinction;
        public readonly double3              ZenithTransmittance; // T(0, 1): the sun at noon, seen from the base surface

        AtmosphereModel(in SurfaceDef surface, in AtmosphereScattering air)
        {
            Surface             = surface;
            Air                 = air;
            MieExtinction       = air.MieScatter * (1.0 + air.MieAbsorption);
            ZenithTransmittance = new double3(1.0);
            ZenithTransmittance = SunTransmittance(0.0, 1.0);
        }

        public static AtmosphereModel Create(in SurfaceDef surface, in AtmosphereScattering air)
        {
            Check(air.Height > 0.0 && !double.IsInfinity(air.Height), nameof(air.Height), air.Height,
                "the top of the air must be finite and above the base surface");
            Check(NonNegative(air.RayleighScatter), nameof(air.RayleighScatter), air.RayleighScatter.x,
                "Rayleigh scattering must be finite and at least 0 in every channel");
            Check(air.RayleighScaleHeight > 0.0 && !double.IsInfinity(air.RayleighScaleHeight),
                nameof(air.RayleighScaleHeight), air.RayleighScaleHeight, "the Rayleigh scale height must be finite and above 0");
            Check(air.MieScatter >= 0.0 && !double.IsInfinity(air.MieScatter), nameof(air.MieScatter), air.MieScatter,
                "Mie scattering must be finite and at least 0");
            Check(air.MieAbsorption >= 0.0 && !double.IsInfinity(air.MieAbsorption), nameof(air.MieAbsorption), air.MieAbsorption,
                "Mie absorption is a share of Mie scattering, at least 0");
            Check(air.MieScaleHeight > 0.0 && !double.IsInfinity(air.MieScaleHeight), nameof(air.MieScaleHeight), air.MieScaleHeight,
                "the Mie scale height must be finite and above 0");
            Check(air.MieAnisotropy >= 0.0 && air.MieAnisotropy < 1.0, nameof(air.MieAnisotropy), air.MieAnisotropy,
                "the Mie anisotropy g must be in [0, 1); 1 is a beam");
            Check(air.SkyIntensity >= 0.0 && air.SkyIntensity <= MaxSkyIntensity, nameof(air.SkyIntensity), air.SkyIntensity,
                "the sky intensity must be at least 0 and at most 100, past which the ambient table overflows its half floats");
            Check(air.MultiScatter >= 0.0 && !double.IsInfinity(air.MultiScatter), nameof(air.MultiScatter), air.MultiScatter,
                "multiple scattering must be finite and at least 0");
            Check(NonNegative(air.GroundAlbedo) && math.all(air.GroundAlbedo <= 1.0), nameof(air.GroundAlbedo), air.GroundAlbedo.x,
                "the ground albedo is a reflectance, in [0, 1] in every channel");
            Check(NonNegative(air.NightSky), nameof(air.NightSky), air.NightSky.x, "the night sky must be finite and at least 0");
            Check(NonNegative(air.NightAmbient), nameof(air.NightAmbient), air.NightAmbient.x,
                "the night ambient must be finite and at least 0");
            Check(NonNegative(air.ReflectedLight), nameof(air.ReflectedLight), air.ReflectedLight.x,
                "the light a ring's day side reflects must be finite and at least 0");
            Check(air.RimStrength >= 0.0 && !double.IsInfinity(air.RimStrength), nameof(air.RimStrength), air.RimStrength,
                "the rim strength must be finite and at least 0");
            Check(NonNegative(air.OzoneAbsorption), nameof(air.OzoneAbsorption), air.OzoneAbsorption.y,
                "ozone absorption must be finite and at least 0 in every channel");
            Check(air.OzoneWidth > 0.0 && !double.IsInfinity(air.OzoneWidth), nameof(air.OzoneWidth), air.OzoneWidth,
                "the ozone layer's width must be finite and above 0");
            Check(!double.IsNaN(air.OzoneCentre) && !double.IsInfinity(air.OzoneCentre), nameof(air.OzoneCentre), air.OzoneCentre,
                "the ozone layer's centre must be finite");
            Check(air.SunAngularRadius > 0.0 && air.SunAngularRadius < 0.5 * math.PI_DBL, nameof(air.SunAngularRadius), air.SunAngularRadius,
                "the sun's angular radius must be above 0 and under a right angle, in radians");
            Check(!air.AxialLight || surface.Type == SurfaceType.Cylinder, nameof(air.AxialLight), surface.Radius,
                "an axial light needs a cylinder, which has an axis");
            Check(!air.AxialLight || (air.AxialLightRadius > 0.0 && air.AxialLightRadius < surface.Radius),
                nameof(air.AxialLightRadius), air.AxialLightRadius, "an axial light's radius must be above 0 and inside the drum");

            var model = new AtmosphereModel(surface, air);
            // The sunlight is divided by this, and the tables are half floats, which end at 65,504:
            // past 1 / 5e4 the sun above the air overflows them and the shaders read infinities.
            Check(math.all(model.ZenithTransmittance > MinZenithTransmittance), nameof(air.RayleighScatter), air.RayleighScatter.z,
                "the air is so thick that the noon sun barely reaches the ground, and the light's colour, defined there, " +
                "would overflow the tables");
            return model;
        }

        // The least share of the noon sun the base surface may get (Create).
        public const double MinZenithTransmittance = 2e-5;

        // The most the sky's scattering may be multiplied by (Create): the ambient table is half floats too.
        public const double MaxSkyIntensity = 100.0;

        static bool NonNegative(double3 v) => math.all(v >= 0.0) && math.all(v < double.PositiveInfinity);

        static void Check(bool ok, string name, double value, string why)
        {
            if (!ok) throw new ArgumentOutOfRangeException(name, value, "AtmosphereModel: " + why + ".");
        }

        // ---- Densities and depths -----------------------------------------------------------------

        public static double Density(double altitude, double scaleHeight) => math.exp(-math.max(altitude, 0.0) / scaleHeight);

        // Optical depths are (Rayleigh, Mie, ozone), each in metres of that species at its reference
        // density: the base surface's for the two that scatter, the layer's peak for ozone.
        public double3 Extinction(double3 depth) =>
            Air.RayleighScatter * depth.x + MieExtinction * depth.y + Air.OzoneAbsorption * depth.z;

        public double3 Transmittance(double3 depth) => math.exp(-Extinction(depth));

        // The optical depth of one step from altitude a to altitude b, of length len, for each species:
        // exact for an altitude linear along the step.
        public double3 StepDepth(double a, double b, double len) =>
            new double3(StepDepth(a, b, len, Air.RayleighScaleHeight), StepDepth(a, b, len, Air.MieScaleHeight),
                        OzoneStepDepth(a, b, len, Air.OzoneCentre, 0.5 * Air.OzoneWidth));

        // The ozone layer's density at an altitude: a tent, 1 at the centre, 0 half its width either side.
        public static double OzoneDensity(double h, double centre, double halfWidth) =>
            math.max(0.0, 1.0 - math.abs(h - centre) / halfWidth);

        // The integral of OzoneDensity from below the layer up to h: piecewise quadratic, so a step's
        // mean density is the difference of two of these over the climb.
        public static double OzoneColumn(double h, double centre, double halfWidth)
        {
            double x = h - (centre - halfWidth);
            if (x <= 0.0) return 0.0;
            if (x <= halfWidth) return x * x / (2.0 * halfWidth);
            if (x >= 2.0 * halfWidth) return halfWidth;
            double y = 2.0 * halfWidth - x;
            return halfWidth - y * y / (2.0 * halfWidth);
        }

        // A step's ozone depth, exact for an altitude linear along it. Below a climb of a metre, the
        // tent at the step's middle, which is exact unless the step straddles a corner of the tent.
        public static double OzoneStepDepth(double a, double b, double len, double centre, double halfWidth)
        {
            double db = b - a;
            return len * (math.abs(db) > 1.0
                ? (OzoneColumn(b, centre, halfWidth) - OzoneColumn(a, centre, halfWidth)) / db
                : OzoneDensity(0.5 * (a + b), centre, halfWidth));
        }

        static double StepDepth(double a, double b, double len, double scaleHeight)
        {
            a = math.max(a, 0.0) / scaleHeight;
            b = math.max(b, 0.0) / scaleHeight;
            double db = b - a;
            return len * (math.abs(db) > 1e-4 ? (math.exp(-a) - math.exp(-b)) / db : math.exp(-0.5 * (a + b)));
        }

        public double Altitude(double3 p, out double3 up)
        {
            LodVertical.Altitude(Surface, p, out double altitude, out up);
            return altitude;
        }

        // ---- The sun ------------------------------------------------------------------------------

        // The sun's transmittance from a point at the given altitude, the sun at zenith cosine mu
        // there, out to the top of the air. 0 where its ray meets the ground. A sphere integrates the
        // real ray; a plane grid and a cylinder take the plane-parallel form, which is exact for the
        // plane and approximate inside a cylinder (A3): there mu <= 0 is night.
        public double3 SunTransmittance(double altitude, double mu)
        {
            double h = math.max(altitude, 0.0);
            mu = math.clamp(mu, -1.0, 1.0);

            // The ground first: at the top of the air (the tables' last row) a sun below the
            // planet, or below a plane's horizon, is still night.
            if (Surface.Type == SurfaceType.CubeSphere)
            {
                double  r = Surface.Radius + h;
                var     p = new double3(0.0, r, 0.0);
                var     d = new double3(math.sqrt(math.max(1.0 - mu * mu, 0.0)), mu, 0.0);
                if (AtmosphereShell.GroundDistance(Surface, p, d) < double.PositiveInfinity) return new double3(0.0);
                if (h >= Air.Height) return new double3(1.0);
                var seg = AtmosphereShell.Air(Surface, Air.Height, p, d, double.PositiveInfinity);
                if (seg.Count == 0) return new double3(1.0);
                return Transmittance(Depth(p, d, seg.T0, seg.T1, SunSteps));
            }

            if (mu <= 0.0) return new double3(0.0);
            if (h >= Air.Height) return new double3(1.0);
            double halfWidth = 0.5 * Air.OzoneWidth;
            double3 depth = new double3(PlaneDepth(h, Air.RayleighScaleHeight), PlaneDepth(h, Air.MieScaleHeight),
                                        OzoneColumn(Air.Height, Air.OzoneCentre, halfWidth) - OzoneColumn(h, Air.OzoneCentre, halfWidth)) / mu;
            return Transmittance(depth);
        }

        // The vertical optical depth from altitude h to the top of the air, exact.
        double PlaneDepth(double h, double scaleHeight) =>
            scaleHeight * (math.exp(-h / scaleHeight) - math.exp(-Air.Height / scaleHeight));

        // The sun's light at a point, per unit of the scene's light: 1 at the zenith on the base surface.
        public double3 SunLight(double altitude, double mu) => SunTransmittance(altitude, mu) / ZenithTransmittance;

        // The share of the sun the absolute point p sees past its world's own body: inside a cylinder,
        // whether its ray leaves through a rim before meeting the wall (AtmosphereShell.SunVisibility); 1
        // elsewhere. SunLight is the table's, by altitude and angle alone; this is the position's part,
        // multiplied in wherever the sun lights something.
        public double SunVisibility(double3 p, double3 toSun) =>
            Axial ? 1.0 : AtmosphereShell.SunVisibility(Surface, p, toSun, Air.SunAngularRadius);

        // True when the light is a line along a cylinder's axis (AtmosphereScattering.AxialLight).
        public bool Axial => Air.AxialLight && Surface.Type == SurfaceType.Cylinder;

        // The direction from p to the light: the sun's, toSun, or, under an axial light, straight to
        // the axis, p's own up, so every point has the light overhead. Nothing inside the drum stands
        // between a point and its axis, so an axial light casts no self-shadow, and its light's path
        // through the air is the sunlight table's at the zenith, from the point up to the top of the
        // air, which in a drum the air fills is the axis.
        public double3 LightDirection(double3 p, double3 toSun)
        {
            if (!Axial) return toSun;
            Altitude(p, out double3 up);
            return up;
        }

        // The optical depth along p + t d from ta to tb in the given number of steps.
        public double3 Depth(double3 p, double3 d, double ta, double tb, int steps)
        {
            double  len   = (tb - ta) / steps;
            double  a     = Altitude(p + d * ta, out _);
            double3 depth = 0.0;
            for (int i = 1; i <= steps; i++)
            {
                double b = Altitude(p + d * (ta + len * i), out _);
                depth += StepDepth(a, b, len);
                a = b;
            }
            return depth;
        }

        // ---- Phase functions ----------------------------------------------------------------------

        public static double RayleighPhase(double cosTheta) => 3.0 / (16.0 * math.PI_DBL) * (1.0 + cosTheta * cosTheta);

        public static double MiePhase(double cosTheta, double g)
        {
            double denom = 1.0 + g * g - 2.0 * g * cosTheta;
            return (1.0 - g * g) / (4.0 * math.PI_DBL * denom * math.sqrt(denom));
        }

        // ---- The sky ------------------------------------------------------------------------------

        // What the air scatters towards p along the unit ray p + t d, t in [0, tMax], from a sun in the
        // unit direction toSun, and the transmittance of the whole stretch. Steps are shared between
        // the ray's pieces in the air by length. Neither the night sky nor the ground is included.
        public double3 InScatter(double3 p, double3 d, double3 toSun, double tMax, int steps, out double3 transmittance) =>
            InScatter(p, d, toSun, tMax, steps, out transmittance, Exact);

        // The same, with the sun's light from the given source: a baked table, for the ambient bake.
        public double3 InScatter<TSun>(double3 p, double3 d, double3 toSun, double tMax, int steps,
                                       out double3 transmittance, in TSun sunLight, bool selfShadow = true)
            where TSun : struct, ISunLight
        {
            transmittance = new double3(1.0);
            var seg = AtmosphereShell.Air(Surface, Air.Height, p, d, tMax);
            double total = seg.Length;
            if (seg.Count == 0 || !(total > 0.0)) return 0.0;

            // The stand-in for multiple scattering: an isotropic phase, lit by the same sun.
            double  iso      = Air.MultiScatter / (4.0 * math.PI_DBL);

            double3 light = 0.0;
            for (int k = 0; k < seg.Count; k++)
            {
                double ta = k == 0 ? seg.T0 : seg.T2, tb = k == 0 ? seg.T1 : seg.T3;
                int    n  = seg.Count == 1 ? steps : math.max(1, (int)math.round(steps * (tb - ta) / total));
                double len = (tb - ta) / n;
                double a   = Altitude(p + d * ta, out _);
                for (int i = 0; i < n; i++)
                {
                    double  tm    = ta + len * (i + 0.5);
                    double  b     = Altitude(p + d * (ta + len * (i + 1)), out _);
                    double3 mid   = p + d * tm;
                    double  hm    = Altitude(mid, out double3 up);
                    double3 depth = StepDepth(a, b, len);

                    // The light's direction at the step: the sun's, or, under an axial light, the
                    // step's own up, so the phases are taken per step.
                    double3 toLight  = LightDirection(mid, toSun);
                    double  cosTheta = math.dot(d, toLight);
                    double3 phaseR   = Air.RayleighScatter * RayleighPhase(cosTheta);
                    double  phaseM   = Air.MieScatter * MiePhase(cosTheta, Air.MieAnisotropy);

                    // The species weighted by their own depths across the step, not by their
                    // densities at its midpoint: Mie's scale height is a fraction of a long step's.
                    // Ozone only absorbs, so it is in the extinction and not the scattering.
                    double3 sigmaT = Extinction(depth);
                    double3 sigmaS = (phaseR + iso * Air.RayleighScatter) * depth.x + (phaseM + iso * Air.MieScatter) * depth.y;
                    double3 stepT  = math.exp(-sigmaT);
                    double3 sun    = sunLight.Light(hm, math.dot(up, toLight));
                    if (selfShadow) sun *= SunVisibility(mid, toLight);

                    light += transmittance * sun * Ratio(sigmaS, sigmaT) * (1.0 - stepT);
                    transmittance *= stepT;
                    a = b;
                }
            }

            double rim = 1.0;
            if (Air.RimStrength > 0.0 && seg.T0 > 0.0)
            {
                Altitude(p + d * seg.T0, out double3 upAtEntry);
                rim += Air.RimStrength * math.pow(1.0 - math.abs(math.dot(d, upAtEntry)), 5.0);
            }
            return light * (math.PI_DBL * Air.SkyIntensity * rim);
        }

        // sigma_s / sigma_t, channel by channel, and 0 where the air is too thin to divide by (a channel
        // with no extinction scatters nothing either).
        static double3 Ratio(double3 sigmaS, double3 sigmaT)
        {
            double3 r;
            r.x = sigmaT.x > 1e-30 ? sigmaS.x / sigmaT.x : 0.0;
            r.y = sigmaT.y > 1e-30 ? sigmaS.y / sigmaT.y : 0.0;
            r.z = sigmaT.z > 1e-30 ? sigmaS.z / sigmaT.z : 0.0;
            return r;
        }

        // The sky seen from p along the unit ray d (A5): the air's light out to the ground or into
        // space, the night sky, and the ground where the ray meets it, as the skybox draws them where
        // no terrain was drawn. The sun's disc is the shader's.
        public double3 Sky(double3 p, double3 d, double3 toSun, int steps) => Sky(p, d, toSun, steps, Exact);

        public double3 Sky<TSun>(double3 p, double3 d, double3 toSun, int steps, in TSun sunLight, bool selfShadow = true)
            where TSun : struct, ISunLight
        {
            double  ground = AtmosphereShell.GroundDistance(Surface, p, d);
            double3 light  = InScatter(p, d, toSun, ground, steps, out double3 t, sunLight, selfShadow) + Air.NightSky;
            if (ground < double.PositiveInfinity)
                light += t * GroundColor(p + d * ground, toSun, sunLight, selfShadow);
            return light;
        }

        // The fallback ground at a point on the base surface: GroundAlbedo lit by the sun and the night
        // ambient. The sky's own ambient is left out, so the ground does not depend on the sky it is part
        // of; where it shows, the haze in front of it dominates.
        public double3 GroundColor(double3 p, double3 toSun) => GroundColor(p, toSun, Exact);

        public double3 GroundColor<TSun>(double3 p, double3 toSun, in TSun sunLight, bool selfShadow = true)
            where TSun : struct, ISunLight
        {
            Altitude(p, out double3 up);
            double3 toLight = LightDirection(p, toSun);
            double mu = math.dot(up, toLight);
            double shadow = selfShadow ? SunVisibility(p, toLight) : 1.0;
            return Air.GroundAlbedo * (sunLight.Light(0.0, mu) * math.max(mu, 0.0) * shadow + Air.NightAmbient
                                       + Reflected(up, up, toSun));
        }

        // ---- A ring's reflected light ---------------------------------------------------------------

        // The cosine of the day side's height overhead at which its glow is whole. Below it the glow fades,
        // to nothing at the horizon, so none comes up through the floor on the day side.
        public const double ReflectedFade = 0.2;

        // The light the day side of a cylinder sheds on its night side, like a moon's, at a point whose up is
        // up: its colour, before the cosine of the surface it falls on, and the direction it comes from. The
        // floor the sun shines on faces it, so it lies away from the sun across the axis, and one direction
        // serves the whole night side: straight overhead at midnight, on the horizon at the terminators. It
        // goes by the share of the sun across the axis, as the floor's own light does, which also takes it to
        // nothing where a sun along the axis leaves it no direction. 0 on a sphere or a plane, whose day side
        // is not in view of the night's, and under an axial light, which has no night.
        public double3 ReflectedLight(double3 up, double3 toSun, out double3 toGlow)
        {
            double across = math.length(toSun.xy);
            toGlow = across > 1e-6 ? new double3(-toSun.xy / across, 0.0) : up;
            if (Surface.Type != SurfaceType.Cylinder || Axial || across <= 1e-6) return 0.0;
            return Air.ReflectedLight * (across * math.smoothstep(0.0, ReflectedFade, math.dot(up, toGlow)));
        }

        // That light on a surface of normal n.
        public double3 Reflected(double3 n, double3 up, double3 toSun)
        {
            double3 glow = ReflectedLight(up, toSun, out double3 toGlow);
            return glow * math.max(math.dot(n, toGlow), 0.0);
        }

        // The model's own sunlight, as a source.
        public ExactSun Exact => new ExactSun { Model = this };

        // ---- Ambient ------------------------------------------------------------------------------

        // The sky's ambient at p: the cosine-weighted mean of the sky's radiance over the hemisphere
        // about the local up, what a surface facing straight up receives in Unity's units. Integrated
        // in rings of equal weight, each sampled round its azimuth. Unshadowed: the ambient table holds
        // it by altitude and angle alone, and a cylinder's shadow, which depends on the position along
        // its axis, is applied where it is read (SonomaAmbient, AtmosphereLuts.AmbientProbe).
        public double3 SkyAmbient(double3 p, double3 toSun, int rings, int azimuths, int steps) =>
            SkyAmbient(p, toSun, rings, azimuths, steps, Exact);

        public double3 SkyAmbient<TSun>(double3 p, double3 toSun, int rings, int azimuths, int steps, in TSun sunLight)
            where TSun : struct, ISunLight
        {
            Altitude(p, out double3 up);
            double3 helper = math.abs(up.y) < 0.9 ? new double3(0, 1, 0) : new double3(1, 0, 0);
            double3 east   = math.normalize(math.cross(helper, up));
            double3 north  = math.cross(up, east);

            double3 sum = 0.0;
            for (int i = 0; i < rings; i++)
            {
                double sinT = math.sqrt((i + 0.5) / rings), cosT = math.sqrt(1.0 - sinT * sinT);
                for (int j = 0; j < azimuths; j++)
                {
                    double  phi = 2.0 * math.PI_DBL * (j + 0.5 * (i & 1)) / azimuths;
                    double3 d   = up * cosT + (east * math.cos(phi) + north * math.sin(phi)) * sinT;
                    sum += Sky(p, d, toSun, steps, sunLight, selfShadow: false);
                }
            }
            return sum / (rings * azimuths);
        }

        // The ground's ambient at p, which a surface facing straight down receives: the ground's
        // albedo lit by the sun on it and by the sky's ambient.
        public double3 GroundAmbient(double3 p, double3 toSun, double3 skyAmbient)
        {
            double h  = Altitude(p, out double3 up);
            double mu = math.dot(up, LightDirection(p, toSun));
            return Air.GroundAlbedo * (SunLight(h, mu) * math.max(mu, 0.0) + skyAmbient);
        }

        // The ambient a surface of normal n receives at p, by the hemisphere it faces, as the shader
        // splits it: the sky's from above and the ground's from below, and the night ambient. A ring's
        // reflected light comes from one direction and is apart (Reflected).
        public double3 Ambient(double3 n, double3 p, double3 skyAmbient, double3 groundAmbient)
        {
            Altitude(p, out double3 up);
            double skyView = 0.5 + 0.5 * math.dot(n, up);
            return math.lerp(groundAmbient, skyAmbient, skyView) + Air.NightAmbient;
        }
    }
}
