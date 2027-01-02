using Unity.Mathematics;
using Sonoma.Core.Surface;

namespace Sonoma.Core.Rendering
{
    // How much light the eye has to see by where the camera is, which decides how far night vision
    // (NightVisionFeature) takes over. Pure.
    //
    // Level is the light a level surface at the camera gets from the sun and the sky, per unit of the
    // scene's light: about 1 or more at noon, 0 at night. The night ambient and a ring's reflected light are
    // left out, since they are what there is to see by at night. Above is how far the camera is out of the
    // air, 0 to 1: up there the planet's night side is in the picture whatever the sun does at the camera.
    public struct EyeLight
    {
        public double Level, Above;

        // Broad day, where night vision does nothing: a world with no air or no night, or no world at all.
        public static readonly EyeLight Day = new EyeLight { Level = 1e6, Above = 0.0 };

        public static EyeLight At<TSun, TAmbient>(in AtmosphereModel model, in TSun sun, in TAmbient ambient, double3 p, double3 toSun)
            where TSun : struct, ISunLight where TAmbient : struct, IAtmosphereTable
        {
            if (model.Axial) return Day;
            AtmosphereTables.AmbientAt(model, sun, ambient, p, toSun, out double3 sky, out _, out double3 up);
            double  h     = model.Altitude(p, out _), mu = math.dot(up, toSun);
            double3 light = (sun.Light(h, mu) * math.max(mu, 0.0) + sky) * model.SunVisibility(p, toSun);
            return new EyeLight
            {
                Level = math.dot(light, new double3(0.2126, 0.7152, 0.0722)),
                Above = math.smoothstep(0.5, 1.5, h / model.Air.Height),
            };
        }

        // The share of night vision, 0 to 1: all of it in the dark, none once the level reaches daylight, and
        // at least space's share above the air.
        public double Night(double daylight, double space) =>
            math.max(1.0 - math.smoothstep(0.0, math.max(daylight, 1e-6), Level), space * Above);
    }
}
