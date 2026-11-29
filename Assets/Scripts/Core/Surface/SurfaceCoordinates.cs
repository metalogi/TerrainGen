using Unity.Mathematics;

namespace Sonoma.Core.Surface
{
    // The two numbers a person types to say where on a surface they mean, and back (M6b, step 4).
    // Pure, for the debug overlay's jump and its tests.
    //
    // - Cube sphere: latitude and longitude in degrees. +Y is the north pole, longitude 0 lies
    //   along +X and longitude 90 along +Z.
    // - Cylinder: the angle round the axis in degrees, from +X towards +Y as SurfaceMath sweeps
    //   it, and the distance along the axis, Z, in metres from the ring's first rim.
    // - Plane grid: x and z in metres.
    //
    // These name points on the base surface, before any terrain. The base surface of a cube sphere
    // is the sphere itself, so a latitude and longitude name the same point whichever face holds it.
    public static class SurfaceCoordinates
    {
        public static double3 BasePoint(in SurfaceDef s, double a, double b)
        {
            switch (s.Type)
            {
                case SurfaceType.CubeSphere:
                {
                    double lat = math.radians(a), lon = math.radians(b);
                    double c   = math.cos(lat);
                    return s.Radius * new double3(c * math.cos(lon), math.sin(lat), c * math.sin(lon));
                }
                case SurfaceType.Cylinder:
                {
                    double angle = math.radians(a);
                    return new double3(s.Radius * math.cos(angle), s.Radius * math.sin(angle), b);
                }
                default:
                    return new double3(a, 0.0, b);
            }
        }

        // The coordinates of a point, which need not be on the base surface: it is projected onto
        // it along the surface's own up. A longitude or angle comes back in (-180, 180] and [0, 360)
        // respectively. At a pole the longitude is whatever atan2 makes of a zero, 0.
        public static void Coordinates(in SurfaceDef s, double3 point, out double a, out double b)
        {
            switch (s.Type)
            {
                case SurfaceType.CubeSphere:
                {
                    double r = math.length(point);
                    a = r > 0.0 ? math.degrees(math.asin(math.clamp(point.y / r, -1.0, 1.0))) : 0.0;
                    b = math.degrees(math.atan2(point.z, point.x));
                    return;
                }
                case SurfaceType.Cylinder:
                {
                    double angle = math.degrees(math.atan2(point.y, point.x));
                    a = angle < 0.0 ? angle + 360.0 : angle;
                    b = point.z;
                    return;
                }
                default:
                    a = point.x;
                    b = point.z;
                    return;
            }
        }

        // The surface's up at a point on or off it: outward on a sphere, towards the axis inside a
        // cylinder, +Y on a plane. SurfaceMath.SurfaceFrame's normal, without needing the quad.
        public static double3 Up(in SurfaceDef s, double3 point)
        {
            switch (s.Type)
            {
                case SurfaceType.CubeSphere:
                    return math.lengthsq(point) > 0.0 ? math.normalize(point) : new double3(0.0, 1.0, 0.0);
                case SurfaceType.Cylinder:
                {
                    double3 radial = new double3(point.x, point.y, 0.0);
                    return math.lengthsq(radial) > 0.0 ? -math.normalize(radial) : new double3(0.0, 1.0, 0.0);
                }
                default:
                    return new double3(0.0, 1.0, 0.0);
            }
        }

        // What the two coordinates are called on this topology, for a label.
        public static string FirstName(SurfaceType type) =>
            type == SurfaceType.CubeSphere ? "Latitude" : type == SurfaceType.Cylinder ? "Angle" : "X";

        public static string SecondName(SurfaceType type) =>
            type == SurfaceType.CubeSphere ? "Longitude" : type == SurfaceType.Cylinder ? "Along" : "Z";
    }
}
