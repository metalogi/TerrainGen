using Unity.Mathematics;
using Sonoma.Core.Surface;

namespace Sonoma.Core.Rendering
{
    // Where the model's sunlight comes from: computed exactly, or read from the baked table. The ambient
    // bake reads the table it has just baked, as the shader will, rather than integrating each sample's
    // sun ray again; that is what keeps a bake inside its budget (Docs/Atmosphere_Plan.md, A3).
    public interface ISunLight
    {
        // The sun's light at a point of the given altitude with the sun at zenith cosine mu there, per
        // unit of the scene's light (AtmosphereModel.SunLight).
        double3 Light(double altitude, double mu);
    }

    // A baked table, read texel by texel.
    public interface IAtmosphereTable
    {
        double3 Texel(int x, int y);
    }

    // The model's own sunlight, integrated for every sample.
    public struct ExactSun : ISunLight
    {
        public AtmosphereModel Model;
        public double3 Light(double altitude, double mu) => Model.SunLight(altitude, mu);
    }

    // The sunlight read bilinearly from a baked transmittance table, as the shader reads it.
    public struct TableSun<T> : ISunLight where T : struct, IAtmosphereTable
    {
        public T      Table;
        public double Top;

        public double3 Light(double altitude, double mu) =>
            AtmosphereTables.Sample(Table, AtmosphereTables.TransmittanceWidth, AtmosphereTables.TransmittanceHeight,
                AtmosphereTables.Coordinates(altitude, mu, Top, AtmosphereTables.TransmittanceWidth, AtmosphereTables.TransmittanceHeight));
    }

    // A table held in a managed array: the reference bake's and the tests'. Not for jobs.
    public struct ArrayTable : IAtmosphereTable
    {
        public double3[] Data;
        public int       Width;
        public double3 Texel(int x, int y) => Data[y * Width + x];
    }

    // The two tables the sky shaders read (A3), their layout, and the functions that fill one texel.
    // AtmosphereLutJob runs these under Burst; ManagedBake is the reference the tests hold it to.
    //
    //   transmittance  256 x 64: the sun's light, AtmosphereModel.SunLight, so already divided by the
    //                  noon sun's transmittance. x runs mu, the sun's zenith cosine, linearly over
    //                  [-1, 1]; y runs the altitude as sqrt(h / Height), which puts rows near the ground.
    //   ambient         64 x 16: the sky's ambient, AtmosphereModel.SkyAmbient, the cosine-weighted mean
    //                  of the sky's radiance over the hemisphere about the local up, night sky included.
    //                  The same axes.
    //
    // Texel (x, y) holds the value at its own coordinates exactly; a read between texels is bilinear,
    // the shader's at uv = (coordinate + 0.5) / size. Both tables assume the sky depends on the altitude
    // and the sun's zenith cosine alone, which is exact on a sphere and a plane grid. Inside a cylinder
    // it ignores the sun's angle to the axis: the ambient is baked with the sun across it.
    //
    // UnityEngine-free, so the layout and the texels run in the out-of-Editor harness.
    public static class AtmosphereTables
    {
        public const int TransmittanceWidth  = 256;
        public const int TransmittanceHeight = 64;
        public const int AmbientWidth        = 64;
        public const int AmbientHeight       = 16;

        // The ambient's hemisphere: rings of equal cosine weight, each sampled round its azimuth, and the
        // steps along each ray. The steps decide the error, not the directions: with the sun low the
        // long rays near the horizon dominate, and 12 steps along a ring's chords overcounted the sky's
        // ambient by 18% (Earth's by 6%) at a sun 6 degrees up; 32 are within 2%.
        public const int AmbientRings    = 6;
        public const int AmbientAzimuths = 8;
        public const int AmbientSteps    = 32;

        public static double TexelMu(int x, int width) => -1.0 + 2.0 * x / (width - 1);

        public static double TexelAltitude(int y, int height, double top)
        {
            double v = y / (double)(height - 1);
            return v * v * top;
        }

        // The continuous texel coordinates of (altitude, mu): texel (x, y) is at (x, y) exactly.
        public static double2 Coordinates(double altitude, double mu, double top, int width, int height)
        {
            double u = (math.clamp(mu, -1.0, 1.0) + 1.0) * 0.5;
            double v = math.sqrt(math.saturate(altitude / top));
            return new double2(u * (width - 1), v * (height - 1));
        }

        public static double3 Sample<T>(in T table, int width, int height, double2 xy) where T : struct, IAtmosphereTable
        {
            double x  = math.clamp(xy.x, 0.0, width - 1);
            double y  = math.clamp(xy.y, 0.0, height - 1);
            int    x0 = math.min((int)x, width - 2), y0 = math.min((int)y, height - 2);
            double fx = x - x0, fy = y - y0;
            double3 a = math.lerp(table.Texel(x0, y0),     table.Texel(x0 + 1, y0),     fx);
            double3 b = math.lerp(table.Texel(x0, y0 + 1), table.Texel(x0 + 1, y0 + 1), fx);
            return math.lerp(a, b, fy);
        }

        public static double3 TransmittanceTexel(in AtmosphereModel model, int x, int y) =>
            model.SunLight(TexelAltitude(y, TransmittanceHeight, model.Air.Height), TexelMu(x, TransmittanceWidth));

        public static double3 AmbientTexel<TSun>(in AtmosphereModel model, int x, int y, in TSun sun)
            where TSun : struct, ISunLight
        {
            double h  = TexelAltitude(y, AmbientHeight, model.Air.Height);
            double mu = TexelMu(x, AmbientWidth);
            Frame(model.Surface, model.Air.Height, h, mu, out double3 p, out double3 toSun);
            return model.SkyAmbient(p, toSun, AmbientRings, AmbientAzimuths, AmbientSteps, sun);
        }

        // A point at altitude h whose local up is +Y, and a sun at zenith cosine mu there: on a sphere
        // above its north pole; inside a cylinder on its floor, half way along, with the sun across the
        // axis and the point kept a metre off the axis; on a plane above the origin.
        public static void Frame(in SurfaceDef s, double top, double h, double mu, out double3 p, out double3 toSun)
        {
            toSun = new double3(math.sqrt(math.max(1.0 - mu * mu, 0.0)), mu, 0.0);
            switch (s.Type)
            {
                case SurfaceType.CubeSphere:
                    p = new double3(0.0, s.Radius + h, 0.0);
                    return;
                case SurfaceType.Cylinder:
                    p = new double3(0.0, -(s.Radius - math.min(h, s.Radius - 1.0)), 0.5 * s.Length);
                    return;
                default:
                    p = new double3(0.0, h, 0.0);
                    return;
            }
        }

        // The ambient at p as the tables give it, SonomaAmbient's two halves (A6): the sky's, which a
        // surface facing straight up receives, from the ambient table, and the ground's, facing straight
        // down, its albedo lit by the sun on it and by the sky. The night ambient is not included.
        public static void AmbientAt<TSun, TAmbient>(in AtmosphereModel model, in TSun sun, in TAmbient ambient,
                                                     double3 p, double3 toSun,
                                                     out double3 sky, out double3 ground, out double3 up)
            where TSun : struct, ISunLight where TAmbient : struct, IAtmosphereTable
        {
            double h  = model.Altitude(p, out up);
            double mu = math.dot(up, model.LightDirection(p, toSun));
            sky    = Sample(ambient, AmbientWidth, AmbientHeight, Coordinates(h, mu, model.Air.Height, AmbientWidth, AmbientHeight));
            ground = model.Air.GroundAlbedo * (sun.Light(h, mu) * math.max(mu, 0.0) + sky);
        }

        // The scene's ambient probe at p (A7), in the convention Unity's SphericalHarmonicsL2 holds:
        // coefficients already convolved for a diffuse surface, so that Evaluate(n), and the shader's
        // SampleSH(n), is c0 + c1 n.y + c2 n.z + c3 n.x plus the L2 terms. The shader's ambient,
        // lerp(ground, sky, (1 + n.up) / 2) + night, is linear in n, so L0 and L1 hold it exactly:
        // L0 = (sky + ground) / 2 + night, and L1 = (sky - ground) / 2 along up, per channel. The L2
        // terms are 0. Per unit of the scene's light.
        public static void ProbeCoefficients(double3 sky, double3 ground, double3 night, out double3 l0, out double3 l1)
        {
            l0 = 0.5 * (sky + ground) + night;
            l1 = 0.5 * (sky - ground);
        }

        // The reference bake, managed and in double: what AtmosphereLutJob computes, texel for texel,
        // with the ambient reading the transmittance it has just baked.
        public static void ManagedBake(in AtmosphereModel model, out double3[] transmittance, out double3[] ambient)
        {
            transmittance = new double3[TransmittanceWidth * TransmittanceHeight];
            for (int y = 0; y < TransmittanceHeight; y++)
            for (int x = 0; x < TransmittanceWidth; x++)
                transmittance[y * TransmittanceWidth + x] = TransmittanceTexel(model, x, y);

            var sun = new TableSun<ArrayTable>
            {
                Table = new ArrayTable { Data = transmittance, Width = TransmittanceWidth },
                Top   = model.Air.Height,
            };
            ambient = new double3[AmbientWidth * AmbientHeight];
            for (int y = 0; y < AmbientHeight; y++)
            for (int x = 0; x < AmbientWidth; x++)
                ambient[y * AmbientWidth + x] = AmbientTexel(model, x, y, sun);
        }
    }
}
