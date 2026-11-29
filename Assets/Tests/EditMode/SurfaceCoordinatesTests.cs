using NUnit.Framework;
using Unity.Mathematics;
using Sonoma.Core.Surface;

namespace Sonoma.Tests
{
    // The coordinates the debug overlay's jump takes (M6b, step 4): that they name a point on the
    // base surface, come back from it, and that the up they give is the surface's own normal there.
    // Pure.
    public class SurfaceCoordinatesTests
    {
        static readonly SurfaceDef Sphere   = SurfaceDef.CubeSphere(6371000.0);
        static readonly SurfaceDef Cylinder = SurfaceDef.Cylinder(1592750.0, 1250000.0, 8, 1);
        static readonly SurfaceDef Plane    = SurfaceDef.PlaneGrid(1000.0, 4, 2);

        [Test]
        public void SphereCoordinatesRoundTrip()
        {
            for (double lat = -89.5; lat <= 89.5; lat += 7.25)
            for (double lon = -179.0; lon <= 180.0; lon += 11.5)
            {
                double3 p = SurfaceCoordinates.BasePoint(Sphere, lat, lon);
                Assert.AreEqual(Sphere.Radius, math.length(p), 1e-6, "on the sphere");
                SurfaceCoordinates.Coordinates(Sphere, p * 1.25, out double a, out double b);
                Assert.AreEqual(lat, a, 1e-9, $"latitude at {lat}, {lon}");
                Assert.AreEqual(lon, b, 1e-9, $"longitude at {lat}, {lon}");
            }

            // The convention: +Y north, longitude 0 along +X, 90 along +Z.
            AssertNear(new double3(0, Sphere.Radius, 0), SurfaceCoordinates.BasePoint(Sphere, 90, 0));
            AssertNear(new double3(Sphere.Radius, 0, 0), SurfaceCoordinates.BasePoint(Sphere, 0, 0));
            AssertNear(new double3(0, 0, Sphere.Radius), SurfaceCoordinates.BasePoint(Sphere, 0, 90));
        }

        [Test]
        public void CylinderCoordinatesRoundTrip()
        {
            for (double angle = 0.0; angle < 360.0; angle += 13.5)
            for (double z = 0.0; z <= Cylinder.Length; z += Cylinder.Length / 7.0)
            {
                double3 p = SurfaceCoordinates.BasePoint(Cylinder, angle, z);
                Assert.AreEqual(Cylinder.Radius, math.length(p.xy), 1e-6, "on the wall");
                // Measured from a point off the wall, towards the axis.
                double3 off = p + SurfaceCoordinates.Up(Cylinder, p) * 5000.0;
                SurfaceCoordinates.Coordinates(Cylinder, off, out double a, out double b);
                Assert.AreEqual(angle, a, 1e-9, $"angle at {angle}, {z}");
                Assert.AreEqual(z, b, 1e-6, $"along at {angle}, {z}");
            }
        }

        [Test]
        public void PlaneCoordinatesRoundTrip()
        {
            double3 p = SurfaceCoordinates.BasePoint(Plane, -1234.5, 678.25);
            Assert.AreEqual(new double3(-1234.5, 0.0, 678.25), p);
            SurfaceCoordinates.Coordinates(Plane, p + new double3(0, 50, 0), out double a, out double b);
            Assert.AreEqual(-1234.5, a);
            Assert.AreEqual(678.25, b);
        }

        // The up a jump lifts the camera along is the normal SurfaceMath gives the same point, found
        // through SurfaceMath.Locate, on every topology: outward on the sphere, inward in the ring.
        [Test]
        public void UpIsTheSurfaceNormal()
        {
            var roots = new[] { SurfaceMath.BuildRoots(Sphere), SurfaceMath.BuildRoots(Cylinder), SurfaceMath.BuildRoots(Plane) };
            var surfaces = new[] { Sphere, Cylinder, Plane };
            var points = new[]
            {
                new[] { (10.0, 20.0), (-45.0, 135.0), (60.0, -80.0), (0.5, 179.0) },
                new[] { (5.0, 1000.0), (100.0, 600000.0), (271.0, 1200000.0), (359.0, 50.0) },
                new[] { (-1900.0, -900.0), (0.0, 0.0), (1500.0, 800.0), (250.0, -10.0) },
            };
            for (int t = 0; t < surfaces.Length; t++)
                foreach (var (a, b) in points[t])
                {
                    var s = surfaces[t];
                    double3 p = SurfaceCoordinates.BasePoint(s, a, b);
                    SurfaceMath.Locate(s, p, out int quad, out double u, out double v);
                    SurfaceMath.SurfaceFrame(s, roots[t][quad], u, v, out double3 onSurface, out float3 normal);
                    Assert.AreEqual(0.0, math.distance(p, onSurface), 1e-9 * math.max(1000.0, s.Radius),
                                    $"{s.Type} at {a}, {b}: the coordinates name a point on the base surface");
                    double3 up = SurfaceCoordinates.Up(s, p);
                    Assert.AreEqual(1.0, math.dot(up, (double3)normal), 1e-6, $"{s.Type} at {a}, {b}: up against the normal");
                }
        }

        static void AssertNear(double3 want, double3 got) =>
            Assert.AreEqual(0.0, math.distance(want, got), 1e-6, $"{got} where {want} was expected");
    }
}
