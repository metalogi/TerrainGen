using Unity.Mathematics;
using Sonoma.Core.Surface;

namespace Sonoma.Core.Rendering
{
    // Where a ray is in the air (Docs/Atmosphere_Plan.md, A2). The air is a volume found by
    // intersection, with no geometry in the world:
    //
    //   sphere      the ball of radius R + Height about the absolute origin
    //   cylinder    the annulus from max(R - Height, 0) to R about the Z axis, z in [0, Length]: a
    //               band inside a ring, or the whole drum when Height reaches the axis. Its rims are
    //               open, and a ray leaves through them into space.
    //   plane grid  the slab y <= Height
    //
    // Below a sphere's or a plane's base surface is air too, as it is to the haze today: terrain in a
    // basin is hazed by the air above it. A cylinder's air stops at its wall, so ground in a basin
    // past the wall misses the last few kilometres of it; that is accepted.
    //
    // The ground that ends a ray in the skybox is the base surface, met from the side the world is
    // seen from: a sphere from outside, a cylinder's wall from inside, a plane from above
    // (GroundDistance). A skybox ray meets it only where no terrain was drawn.
    //
    // The shader repeats this in float (SonomaSky.hlsl). Every quadratic takes c as
    // (|q| - r)(|q| + r), so a ray near the surface keeps its intersection at Earth radius.
    //
    // UnityEngine-free, so it runs in the out-of-Editor harness.
    public static class AtmosphereShell
    {
        // A ray direction component smaller than this is parallel to the plane it would cross.
        const double Parallel = 1e-12;

        // The parts of the ray p + t d, t in [0, tMax], inside the air: up to two, because a ray across
        // a ring can leave the band through its inner surface and enter it again on the far side.
        // d must be a unit vector. Count is 0, 1 or 2; the intervals are ordered and disjoint.
        public struct Segments
        {
            public int    Count;
            public double T0, T1; // the first, valid when Count >= 1
            public double T2, T3; // the second, valid when Count == 2

            public double Length => (Count >= 1 ? T1 - T0 : 0.0) + (Count == 2 ? T3 - T2 : 0.0);

            internal void Add(double a, double b)
            {
                if (!(b > a)) return;
                if (Count == 0) { T0 = a; T1 = b; }
                else            { T2 = a; T3 = b; }
                Count++;
            }
        }

        public static Segments Air(in SurfaceDef s, double height, double3 p, double3 d, double tMax)
        {
            var result = new Segments();
            double lo = 0.0, hi = tMax;
            switch (s.Type)
            {
                case SurfaceType.CubeSphere:
                {
                    if (!Ball(p, d, s.Radius + height, out double a, out double b)) return result;
                    lo = math.max(lo, a);
                    hi = math.min(hi, b);
                    result.Add(lo, hi);
                    return result;
                }

                case SurfaceType.Cylinder:
                {
                    if (!Disc(p.xy, d.xy, s.Radius, out double a, out double b)) return result;
                    lo = math.max(lo, a);
                    hi = math.min(hi, b);
                    if (!Slab(p.z, d.z, 0.0, s.Length, out a, out b)) return result;
                    lo = math.max(lo, a);
                    hi = math.min(hi, b);
                    if (!(hi > lo)) return result;

                    // The vacuum about the axis, when the band does not reach it.
                    double inner = s.Radius - height;
                    if (inner > 0.0 && Disc(p.xy, d.xy, inner, out double c, out double e) && e > lo && c < hi)
                    {
                        result.Add(lo, math.min(c, hi));
                        result.Add(math.max(e, lo), hi);
                    }
                    else
                        result.Add(lo, hi);
                    return result;
                }

                default:
                {
                    if (math.abs(d.y) < Parallel)
                    {
                        if (p.y <= height) result.Add(lo, hi);
                        return result;
                    }
                    double top = (height - p.y) / d.y;
                    if (d.y > 0.0) hi = math.min(hi, top);
                    else           lo = math.max(lo, top);
                    result.Add(lo, hi);
                    return result;
                }
            }
        }

        // The distance along a unit ray to the base surface, met from the side the world is seen from,
        // or +infinity. A camera in a sphere's basin, or outside a cylinder, never meets it: from
        // there, a skybox ray is sky.
        public static double GroundDistance(in SurfaceDef s, double3 p, double3 d)
        {
            switch (s.Type)
            {
                case SurfaceType.CubeSphere:
                {
                    if (math.dot(p, p) < s.Radius * s.Radius) return double.PositiveInfinity;
                    if (!Ball(p, d, s.Radius, out double a, out _) || a < 0.0) return double.PositiveInfinity;
                    return a;
                }

                case SurfaceType.Cylinder:
                {
                    if (math.dot(p.xy, p.xy) > s.Radius * s.Radius) return double.PositiveInfinity;
                    if (!Disc(p.xy, d.xy, s.Radius, out _, out double b) || b < 0.0) return double.PositiveInfinity;
                    // Through a rim first, the ray is in space, not on the wall.
                    double z = p.z + b * d.z;
                    return z >= 0.0 && z <= s.Length ? b : double.PositiveInfinity;
                }

                default:
                    return d.y < -Parallel && p.y >= 0.0 ? -p.y / d.y : double.PositiveInfinity;
            }
        }

        // The share of the sun a point sees past its world's own body, from 0 in shadow to 1 in full sun,
        // for a sun of the given angular radius (radians) in the unit direction toSun. Only a cylinder
        // shadows itself here: a sphere's own shadow is the transmittance table's ground test, and a
        // plane casts none.
        //
        // Inside a cylinder the sun's ray from p either leaves through an open rim or meets the wall
        // first. p's radius is convex along the ray, so if the ray is inside the wall where it crosses the
        // rim's plane it was inside all the way: lit. The angle by which it clears the rim's edge, (R -
        // its radius there) / the distance, is smoothed over the sun's disc for a penumbra. A ray along no
        // axis never reaches a rim and is shadowed by the far wall; a point already past a rim is lit. A
        // point below the wall, in a basin, is tested from just inside it.
        public static double SunVisibility(in SurfaceDef s, double3 p, double3 toSun, double sunRadius)
        {
            if (s.Type != SurfaceType.Cylinder) return 1.0;
            double2 q   = p.xy;
            double  rho = math.length(q);
            double  r   = s.Radius - 1.0;
            if (rho > r) q *= r / rho;
            if (math.abs(toSun.z) < 1e-9) return 0.0;
            double tRim = (toSun.z > 0.0 ? s.Length - p.z : -p.z) / toSun.z;
            if (tRim <= 0.0) return 1.0;
            double margin = (s.Radius - math.length(q + toSun.xy * tRim)) / tRim;
            return math.smoothstep(-sunRadius, sunRadius, margin);
        }

        // The distance along a unit ray to the sun tube of the given radius about a cylinder's axis, within
        // its length, or +infinity; and how near the ray passes the axis, over the radius, for the tube's
        // soft edge. From inside the tube, +infinity. SonomaTubeDistance in float.
        public static double AxialTubeDistance(in SurfaceDef s, double3 p, double3 d, double radius, out double nearness)
        {
            double ee = math.max(math.dot(d.xy, d.xy), 1e-24);
            nearness = math.length(p.xy - math.dot(p.xy, d.xy) / ee * d.xy) / radius;
            if (s.Type != SurfaceType.Cylinder || !Disc(p.xy, d.xy, radius, out double t0, out _) || !(t0 > 0.0))
                return double.PositiveInfinity;
            double z = p.z + t0 * d.z;
            return z >= 0.0 && z <= s.Length ? t0 : double.PositiveInfinity;
        }

        // True when the absolute point p is in the air.
        public static bool Inside(in SurfaceDef s, double height, double3 p)
        {
            switch (s.Type)
            {
                case SurfaceType.CubeSphere:
                    return math.length(p) <= s.Radius + height;
                case SurfaceType.Cylinder:
                {
                    double rho = math.length(p.xy);
                    return rho <= s.Radius && rho >= s.Radius - height && p.z >= 0.0 && p.z <= s.Length;
                }
                default:
                    return p.y <= height;
            }
        }

        // The ray's interval inside the ball of radius r about the origin, unbounded in t.
        static bool Ball(double3 p, double3 d, double r, out double t0, out double t1)
        {
            double len = math.length(p);
            return Roots(math.dot(p, d), (len - r) * (len + r), 1.0, out t0, out t1);
        }

        // The 2D ray q + t e's interval inside the disc of radius r, unbounded in t; e need not be a
        // unit vector, and when it vanishes the ray is inside for every t or none.
        static bool Disc(double2 q, double2 e, double r, out double t0, out double t1)
        {
            double len = math.length(q);
            double c   = (len - r) * (len + r);
            double ee  = math.dot(e, e);
            if (ee < Parallel * Parallel)
            {
                t0 = double.NegativeInfinity;
                t1 = double.PositiveInfinity;
                return c <= 0.0;
            }
            return Roots(math.dot(q, e), c, ee, out t0, out t1);
        }

        // The interval of t for which z + t dz is in [z0, z1].
        static bool Slab(double z, double dz, double z0, double z1, out double t0, out double t1)
        {
            if (math.abs(dz) < Parallel)
            {
                t0 = double.NegativeInfinity;
                t1 = double.PositiveInfinity;
                return z >= z0 && z <= z1;
            }
            double a = (z0 - z) / dz, b = (z1 - z) / dz;
            t0 = math.min(a, b);
            t1 = math.max(a, b);
            return true;
        }

        // The roots of a t^2 + 2 b t + c = 0, ordered, by the form that keeps the smaller one exact.
        static bool Roots(double b, double c, double a, out double t0, out double t1)
        {
            double disc = b * b - a * c;
            if (disc < 0.0) { t0 = t1 = 0.0; return false; }
            double q = -(b + (b >= 0.0 ? 1.0 : -1.0) * math.sqrt(disc));
            double x = q / a;
            double y = q != 0.0 ? c / q : 0.0;
            t0 = math.min(x, y);
            t1 = math.max(x, y);
            return true;
        }
    }
}
