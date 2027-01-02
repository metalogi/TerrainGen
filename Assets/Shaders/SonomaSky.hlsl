// The sky: the atmosphere's scattering model (Docs/Atmosphere_Plan.md). The skybox draws it along the
// view ray, and the terrain and sea are lit, ambient-lit, hazed and, for the sea, reflect by it, so
// the ground, the water and the sky above them come from one source. Shared by
// SonomaTerrainTriplanar, SonomaOcean and SonomaSkybox rather than copied, because a sea hazed by
// other arithmetic than the coast behind it shows a seam at the waterline that no tuning removes, and
// ground hazed by other arithmetic than the sky shows one at the horizon. Two copies would drift.
//
// Include it from each ForwardLit pass, after Lighting.hlsl, with
// `#pragma shader_feature_local _SONOMA_SKY` declared, and after SonomaCommon.hlsl. Everything here
// is under the keyword, so a material without it, SampleScene's, compiles none of it. The skybox
// defines the keyword itself. The globals are documented below.
#ifndef SONOMA_SKY_INCLUDED
#define SONOMA_SKY_INCLUDED

#if defined(_SONOMA_SKY)
    // From TerrainRoot.PushShaderGlobals, every frame.
    float4 _SonomaSurface;       // x: SurfaceType (0 plane grid, 1 cube sphere, 2 cylinder);
                                 // y: radius; w: a cylinder's length, where its air's rims are

    // Altitude above the base surface of a point in absolute coordinates. SurfaceMath's
    // sphere is centred on the absolute origin, its cylinder runs along the Z axis and
    // is seen from inside, and its plane grid lies at y = 0. In float, so at Earth
    // radius it is good to about half a metre, which haze with a scale height of
    // kilometres does not notice.
    float SonomaAltitude(float3 p)
    {
        if (_SonomaSurface.x > 1.5) return _SonomaSurface.y - length(p.xy);
        if (_SonomaSurface.x > 0.5) return length(p) - _SonomaSurface.y;
        return p.y;
    }

    // The base surface's up at a point in absolute coordinates, as LodVertical.Altitude gives it:
    // radial on a sphere, towards the axis from a cylinder's wall, +Y on a plane. The skybox's up
    // at the camera; the terrain and sea have theirs as an attribute.
    float3 SonomaUp(float3 p)
    {
        // On the axis, or at the centre, there is no up: +X on the axis and +Y at the centre, as
        // LodVertical gives. A nudge to the vector instead underflows: 1e-30 squared is 0 in float,
        // and normalize divides by it.
        if (_SonomaSurface.x > 1.5)
        {
            float rho = length(p.xy);
            return rho > 1e-6 ? float3(-p.xy / rho, 0.0) : float3(1.0, 0.0, 0.0);
        }
        if (_SonomaSurface.x > 0.5)
        {
            float r = length(p);
            return r > 1e-6 ? p / r : float3(0.0, 1.0, 0.0);
        }
        return float3(0.0, 1.0, 0.0);
    }

    // ---- The scattering model (Docs/Atmosphere_Plan.md, A1-A5) ------------------------------------
    //
    // AtmosphereModel and AtmosphereShell in float. Positions are absolute, centre-relative:
    // render space plus _SonomaWorldOrigin, about half a metre at Earth radius, against scale heights
    // of kilometres. Everything is per unit of the scene's light, whose colour is the sun at the
    // zenith seen from the base surface; radiances are in Unity's units (a physical radiance times
    // pi). The sun's light comes from the transmittance table, which AtmosphereLuts bakes from the
    // model, so the shader and the C# share every number but the march's own float rounding.
    // AtmosphereSkyTests' render check holds them to each other.
    //
    // The model's globals, from AtmosphereLuts.PushModel, every frame:
    float4 _SonomaAirRayleigh;     // rgb: Rayleigh scattering per metre at the base surface; w: 1 / its scale height
    float4 _SonomaAirMie;          // x: Mie scattering; y: Mie extinction, per metre; z: 1 / its scale height; w: g
    float4 _SonomaAirShape;        // x: the top of the air, metres; y: sky intensity; z: multiple scattering; w: rim
    float4 _SonomaAirNight;        // rgb: the night sky's radiance
    float4 _SonomaAirNightAmbient; // rgb: the night ambient
    float4 _SonomaAirReflected;    // rgb: the light a ring's day side sheds on its night side, 0 elsewhere
    float4 _SonomaAirGround;       // rgb: the ground's albedo
    float4 _SonomaSunAbove;        // rgb: the sun's light above the air, 1 / T(0, 1); w: 1 with air, 0 without
    float4 _SonomaSunDisc;         // x: cos of the disc's angular radius; y: its intensity; z: the glow's strength
    float4 _SonomaAirOzone;        // rgb: ozone's absorption per metre at the layer's peak
    float4 _SonomaAirOzoneLayer;   // x: the layer's centre, metres; y: its half width
    TEXTURE2D(_SonomaTransmittanceLut);
    SAMPLER(sampler_SonomaTransmittanceLut);
    TEXTURE2D(_SonomaAmbientLut);
    SAMPLER(sampler_SonomaAmbientLut);

    // AtmosphereTables' sizes; AtmosphereSkyTests holds them to the C#.
    #define SONOMA_TRANSMITTANCE_SIZE float2(256.0, 64.0)
    #define SONOMA_AMBIENT_SIZE       float2(64.0, 16.0)
    // Steps along a skybox ray, a fragment's view ray and the sea's reflected ray (A4, A6).
    #define SONOMA_SKYBOX_STEPS     16
    #define SONOMA_FRAGMENT_STEPS   6
    #define SONOMA_REFLECTION_STEPS 4
    // Further than any ray goes: the ray's end when nothing ends it.
    #define SONOMA_FAR 1e30

    // The altitude and the up at an absolute point, as LodVertical.Altitude gives them.
    float SonomaAltitudeUp(float3 p, out float3 up)
    {
        up = SonomaUp(p);
        return SonomaAltitude(p);
    }

    // ---- The shell (AtmosphereShell) -----------------------------------------------------------

    // The roots of a t^2 + 2 b t + c, given disc = b^2 - a c, ordered, by the form that keeps the
    // smaller one exact.
    void SonomaRoots(float b, float c, float a, float disc, out float t0, out float t1)
    {
        float q = -(b + (b >= 0.0 ? 1.0 : -1.0) * sqrt(disc));
        float x = q / a;
        float y = q != 0.0 ? c / q : 0.0;
        t0 = min(x, y);
        t1 = max(x, y);
    }

    // The ray's interval inside the ball of radius r about the origin, unbounded in t. Both the
    // discriminant and c are taken as differences of squares, (r - |h|)(r + |h|) at the closest
    // approach h and (|p| - r)(|p| + r), so neither loses a grazing ray at Earth radius in float.
    bool SonomaBall(float3 p, float3 d, float r, out float t0, out float t1)
    {
        float b    = dot(p, d);
        float hl   = length(p - b * d);
        float disc = (r - hl) * (r + hl);
        float len  = length(p);
        // One exit, the roots always computed, for SonomaDisc's reason.
        SonomaRoots(b, (len - r) * (len + r), 1.0, max(disc, 0.0), t0, t1);
        return disc >= 0.0;
    }

    // The 2D ray q + t e's interval inside the disc of radius r; e need not be a unit vector, and
    // when it vanishes the ray is inside for every t or none.
    bool SonomaDisc(float2 q, float2 e, float r, out float t0, out float t1)
    {
        float len = length(q);
        float c   = (len - r) * (len + r);
        float ee  = dot(e, e);
        // One exit, with both roots always computed: the compiler cannot follow an out parameter
        // through an early return, and warns at every caller.
        float eeSafe = max(ee, 1e-12);
        float b      = dot(q, e);
        float hl     = length(q - (b / eeSafe) * e);
        float disc   = eeSafe * (r - hl) * (r + hl);
        float x = 0.0, y = 0.0;
        SonomaRoots(b, c, eeSafe, max(disc, 0.0), x, y);
        bool parallel = ee < 1e-12;
        t0 = parallel ? -SONOMA_FAR : x;
        t1 = parallel ?  SONOMA_FAR : y;
        return parallel ? c <= 0.0 : disc >= 0.0;
    }

    // The interval of t for which z + t dz is in [z0, z1].
    bool SonomaSlab(float z, float dz, float z0, float z1, out float t0, out float t1)
    {
        t0 = -SONOMA_FAR;
        t1 =  SONOMA_FAR;
        if (abs(dz) < 1e-12) return z >= z0 && z <= z1;
        float a = (z0 - z) / dz, b = (z1 - z) / dz;
        t0 = min(a, b);
        t1 = max(a, b);
        return true;
    }

    // Up to two pieces of a ray in the air: t.xy the first, t.zw the second.
    struct SonomaSegments
    {
        int    count;
        float4 t;
    };

    void SonomaAddSegment(inout SonomaSegments s, float a, float b)
    {
        if (b > a)
        {
            if (s.count == 0) s.t.xy = float2(a, b);
            else              s.t.zw = float2(a, b);
            s.count++;
        }
    }

    // AtmosphereShell.Air: the parts of the unit ray p + t d, t in [0, tMax], inside the air.
    SonomaSegments SonomaAirSegments(float3 p, float3 d, float tMax)
    {
        SonomaSegments s;
        s.count = 0;
        s.t     = 0.0;
        float height = _SonomaAirShape.x, radius = _SonomaSurface.y;
        float lo = 0.0, hi = tMax;
        // Written with one exit and every intersection computed, as AtmosphereShell.Air's early
        // returns would read: the compiler cannot follow an out parameter through an early return,
        // and HLSL's && does not short-circuit anyway.
        if (_SonomaSurface.x > 1.5)
        {
            float a = 0.0, b = 0.0, za = 0.0, zb = 0.0, c = 0.0, e = 0.0;
            bool  wall = SonomaDisc(p.xy, d.xy, radius, a, b);
            bool  rims = SonomaSlab(p.z, d.z, 0.0, _SonomaSurface.w, za, zb);
            lo = max(lo, max(a, za));
            hi = min(hi, min(b, zb));
            // The vacuum about the axis, when the band does not reach it.
            float inner  = radius - height;
            bool  vacuum = SonomaDisc(p.xy, d.xy, max(inner, 0.0), c, e) && inner > 0.0 && e > lo && c < hi;
            if (wall && rims && hi > lo)
            {
                if (vacuum)
                {
                    SonomaAddSegment(s, lo, min(c, hi));
                    SonomaAddSegment(s, max(e, lo), hi);
                }
                else
                    SonomaAddSegment(s, lo, hi);
            }
        }
        else if (_SonomaSurface.x > 0.5)
        {
            float a = 0.0, b = 0.0;
            if (SonomaBall(p, d, radius + height, a, b))
                SonomaAddSegment(s, max(lo, a), min(hi, b));
        }
        else if (abs(d.y) < 1e-12)
        {
            if (p.y <= height) SonomaAddSegment(s, lo, hi);
        }
        else
        {
            float top = (height - p.y) / d.y;
            if (d.y > 0.0) hi = min(hi, top);
            else           lo = max(lo, top);
            SonomaAddSegment(s, lo, hi);
        }
        return s;
    }

    // AtmosphereShell.GroundDistance: the distance along a unit ray to the base surface, met from the
    // side the world is seen from, or SONOMA_FAR. One exit, for SonomaAirSegments' reason.
    float SonomaGroundDistance(float3 p, float3 d)
    {
        float radius = _SonomaSurface.y, a = 0.0, b = 0.0, t = SONOMA_FAR;
        if (_SonomaSurface.x > 1.5)
        {
            bool hit = SonomaDisc(p.xy, d.xy, radius, a, b) && dot(p.xy, p.xy) <= radius * radius && b >= 0.0;
            // Through a rim first, the ray is in space, not on the wall.
            float z = p.z + b * d.z;
            if (hit && z >= 0.0 && z <= _SonomaSurface.w) t = b;
        }
        else if (_SonomaSurface.x > 0.5)
        {
            bool hit = SonomaBall(p, d, radius, a, b) && dot(p, p) >= radius * radius && a >= 0.0;
            if (hit) t = a;
        }
        else if (d.y < -1e-12 && p.y >= 0.0)
            t = -p.y / d.y;
        return t;
    }

    // ---- Depths and the sun (AtmosphereModel) ----------------------------------------------------

    // The optical depth of one step from altitude a to altitude b, of length len, in one species of
    // inverse scale height invH: exact for an altitude linear along the step. The threshold is wider
    // than the C#'s 1e-4, because the difference of two exponentials loses its digits sooner in
    // float; the midpoint form is good to db^2 / 24 below it.
    float SonomaStepDepth(float a, float b, float len, float invH)
    {
        a = max(a, 0.0) * invH;
        b = max(b, 0.0) * invH;
        float db = b - a;
        return len * (abs(db) > 1e-3 ? (exp(-a) - exp(-b)) / db : exp(-0.5 * (a + b)));
    }

    // AtmosphereModel.OzoneColumn: the integral of the ozone layer's tent from below it up to h.
    float SonomaOzoneColumn(float h)
    {
        float halfWidth = _SonomaAirOzoneLayer.y;
        float x = h - (_SonomaAirOzoneLayer.x - halfWidth);
        float y = 2.0 * halfWidth - x;
        float column = x <= halfWidth ? x * x / (2.0 * halfWidth) : halfWidth - y * y / (2.0 * halfWidth);
        return x <= 0.0 ? 0.0 : (x >= 2.0 * halfWidth ? halfWidth : column);
    }

    // AtmosphereModel.OzoneStepDepth: exact for an altitude linear along the step. The threshold is
    // ten metres rather than the C#'s one, as the difference of two columns of kilometres loses its
    // digits sooner in float; below it the tent at the step's middle.
    float SonomaOzoneStepDepth(float a, float b, float len)
    {
        float db  = b - a;
        float mid = max(0.0, 1.0 - abs(0.5 * (a + b) - _SonomaAirOzoneLayer.x) / _SonomaAirOzoneLayer.y);
        return len * (abs(db) > 10.0 ? (SonomaOzoneColumn(b) - SonomaOzoneColumn(a)) / db : mid);
    }

    // The step's depths in Rayleigh, Mie and ozone.
    float3 SonomaStepDepths(float a, float b, float len)
    {
        return float3(SonomaStepDepth(a, b, len, _SonomaAirRayleigh.w), SonomaStepDepth(a, b, len, _SonomaAirMie.z),
                      SonomaOzoneStepDepth(a, b, len));
    }

    // 1 - exp(-x), channel by channel, without losing a thin step's light to float rounding.
    float3 SonomaOneMinusExp(float3 x)
    {
        return lerp(x - 0.5 * x * x, 1.0 - exp(-x), step(1e-3, x));
    }

    // A table's texel coordinates of (altitude, mu), as AtmosphereTables.Coordinates gives them, as
    // a uv read at the texels' centres: texel (x, y) holds the value at its own coordinates.
    float2 SonomaTableUv(float altitude, float mu, float2 size)
    {
        float u = saturate(mu * 0.5 + 0.5);
        float v = sqrt(saturate(altitude / max(_SonomaAirShape.x, 1e-6)));
        return (float2(u, v) * (size - 1.0) + 0.5) / size;
    }

    // The sun's light at an altitude, the sun at zenith cosine mu there: AtmosphereModel.SunLight,
    // per unit of the scene's light, from the table.
    float3 SonomaSunTable(float altitude, float mu)
    {
        return SAMPLE_TEXTURE2D_LOD(_SonomaTransmittanceLut, sampler_SonomaTransmittanceLut,
                                    SonomaTableUv(altitude, mu, SONOMA_TRANSMITTANCE_SIZE), 0).rgb;
    }

    // The sky's ambient at an altitude, the sun at zenith cosine mu: AtmosphereModel.SkyAmbient, the
    // night sky included, from the table.
    float3 SonomaAmbientTable(float altitude, float mu)
    {
        return SAMPLE_TEXTURE2D_LOD(_SonomaAmbientLut, sampler_SonomaAmbientLut,
                                    SonomaTableUv(altitude, mu, SONOMA_AMBIENT_SIZE), 0).rgb;
    }

    float SonomaRayleighPhase(float cosTheta)
    {
        return 3.0 / (16.0 * PI) * (1.0 + cosTheta * cosTheta);
    }

    float SonomaMiePhase(float cosTheta, float g)
    {
        float denom = 1.0 + g * g - 2.0 * g * cosTheta;
        return (1.0 - g * g) / (4.0 * PI * denom * sqrt(denom));
    }

    // AtmosphereShell.SunVisibility: the share of the sun the absolute point p sees past a cylinder's own
    // wall, 1 on a sphere or a plane. Lit if the sun's ray leaves through an open rim before meeting the
    // wall, by the angle it clears the rim's edge by, over the sun's disc for a penumbra. The disc's
    // angular radius is sqrt(2 (1 - cos r)), from _SonomaSunDisc.x, which keeps its digits.
    float SonomaSunVisibility(float3 p, float3 toSun)
    {
        float  r      = _SonomaSurface.y - 1.0;
        float2 q      = p.xy;
        float  rho    = length(q);
        q *= rho > r ? r / rho : 1.0;
        float  dz     = abs(toSun.z) < 1e-9 ? 1e-9 : toSun.z;
        float  tRim   = (toSun.z > 0.0 ? _SonomaSurface.w - p.z : -p.z) / dz;
        float  margin = (_SonomaSurface.y - length(q + toSun.xy * tRim)) / max(tRim, 1e-3);
        float  radius = sqrt(max(2.0 * (1.0 - _SonomaSunDisc.x), 1e-12));
        float  vis    = abs(toSun.z) < 1e-9 ? 0.0 : (tRim <= 0.0 ? 1.0 : smoothstep(-radius, radius, margin));
        return _SonomaSurface.x > 1.5 && _SonomaSunDisc.w <= 0.0 ? vis : 1.0;
    }

    // AtmosphereModel.Axial: a cylinder lit by a line along its axis, the sun tube, whose radius rides
    // in _SonomaSunDisc.w (0 without one). Nothing inside casts its shadow, so SonomaSunVisibility is 1.
    bool SonomaAxial()
    {
        return _SonomaSurface.x > 1.5 && _SonomaSunDisc.w > 0.0;
    }

    // AtmosphereModel.LightDirection: the direction from p to the light, the sun's, or under an axial
    // light p's own up, straight to the axis, so every point has the light overhead.
    float3 SonomaLightDirection(float3 p, float3 toSun)
    {
        return SonomaAxial() ? SonomaUp(p) : toSun;
    }

    // AtmosphereShell.AxialTubeDistance: the distance along a unit ray to the sun tube about a cylinder's
    // axis, within its length, or SONOMA_FAR; and how near the ray passes the axis, over the tube's
    // radius, for its soft edge. From inside the tube, SONOMA_FAR.
    float SonomaTubeDistance(float3 p, float3 d, out float nearness)
    {
        float radius = _SonomaSunDisc.w, t0 = 0.0, t1 = 0.0;
        bool  hit = SonomaDisc(p.xy, d.xy, radius, t0, t1);
        float ee  = max(dot(d.xy, d.xy), 1e-12);
        nearness  = length(p.xy - (dot(p.xy, d.xy) / ee) * d.xy) / radius;
        float z   = p.z + t0 * d.z;
        return hit && t0 > 0.0 && z >= 0.0 && z <= _SonomaSurface.w ? t0 : SONOMA_FAR;
    }

    // ---- The sky --------------------------------------------------------------------------------

    // AtmosphereModel.InScatter: what the air scatters towards p along the unit ray p + t d, t in
    // [0, tMax], from a sun in the unit direction toSun, and the transmittance of the whole stretch.
    // Steps are shared between the ray's pieces by length. Neither the night sky nor the ground.
    float3 SonomaInScatter(float3 p, float3 d, float3 toSun, float tMax, int steps, out float3 transmittance)
    {
        transmittance = 1.0;
        SonomaSegments seg = SonomaAirSegments(p, d, tMax);
        float total = (seg.count >= 1 ? seg.t.y - seg.t.x : 0.0) + (seg.count == 2 ? seg.t.w - seg.t.z : 0.0);
        if (seg.count == 0 || !(total > 0.0)) return 0.0;

        float3 betaR    = _SonomaAirRayleigh.rgb;
        float  betaM    = _SonomaAirMie.x;
        // The stand-in for multiple scattering: an isotropic phase, lit by the same sun.
        float  iso      = _SonomaAirShape.z / (4.0 * PI);

        float3 light = 0.0;
        for (int k = 0; k < seg.count; k++)
        {
            float ta  = k == 0 ? seg.t.x : seg.t.z;
            float tb  = k == 0 ? seg.t.y : seg.t.w;
            int   n   = seg.count == 1 ? steps : max(1, (int)round(steps * (tb - ta) / total));
            float len = (tb - ta) / n;
            float a   = SonomaAltitude(p + d * ta);
            for (int i = 0; i < n; i++)
            {
                float3 up;
                float  b     = SonomaAltitude(p + d * (ta + len * (i + 1)));
                float3 mid   = p + d * (ta + len * (i + 0.5));
                float  hm    = SonomaAltitudeUp(mid, up);
                float3 depth = SonomaStepDepths(a, b, len);

                // The light's direction at the step: the sun's, or under an axial light the step's
                // own up, so the phases are taken per step.
                float3 toLight  = SonomaLightDirection(mid, toSun);
                float  cosTheta = dot(d, toLight);
                float3 scatterR = betaR * (SonomaRayleighPhase(cosTheta) + iso);
                float  scatterM = betaM * (SonomaMiePhase(cosTheta, _SonomaAirMie.w) + iso);

                // The species weighted by their own depths across the step, not by their densities
                // at its midpoint: Mie's scale height is a fraction of a long step's. Ozone only
                // absorbs, so it is in the extinction and not the scattering.
                float3 sigmaT = betaR * depth.x + _SonomaAirMie.y * depth.y + _SonomaAirOzone.rgb * depth.z;
                float3 sigmaS = scatterR * depth.x + scatterM * depth.y;
                float3 sun    = SonomaSunTable(hm, dot(up, toLight)) * SonomaSunVisibility(mid, toLight);

                light += transmittance * sun * (sigmaS / max(sigmaT, 1e-30)) * SonomaOneMinusExp(sigmaT);
                transmittance *= exp(-sigmaT);
                a = b;
            }
        }

        float rim = 1.0;
        if (_SonomaAirShape.w > 0.0 && seg.t.x > 0.0)
            rim += _SonomaAirShape.w * pow(saturate(1.0 - abs(dot(d, SonomaUp(p + d * seg.t.x)))), 5.0);
        return light * (PI * _SonomaAirShape.y * rim);
    }

    // AtmosphereModel.ReflectedLight: the light the day side of a ring sheds on its night side, like a
    // moon's, where the local up is up: its colour, before the cosine, and the direction it comes from,
    // away from the sun across the axis. It fades out towards the horizon, so none comes up through the
    // floor by day. 0 wherever _SonomaAirReflected is, on every world but a ring.
    float3 SonomaReflectedLight(float3 up, float3 toSun, out float3 toGlow)
    {
        float across = length(toSun.xy);
        toGlow = float3(-toSun.xy / max(across, 1e-6), 0.0);
        return _SonomaAirReflected.rgb * (across * smoothstep(0.0, 0.2, dot(up, toGlow)));
    }

    // That light on a surface of normal n. n may be shorter than 1, as the far forest's is.
    float3 SonomaReflected(float3 n, float3 up, float3 toSun)
    {
        float3 toGlow;
        float3 glow = SonomaReflectedLight(up, toSun, toGlow);
        return glow * max(dot(n, toGlow), 0.0);
    }

    // AtmosphereModel.GroundColor: the fallback ground at a point on the base surface, its albedo lit
    // by the sun, where the world's own body leaves it lit, and the night ambient.
    float3 SonomaGroundColor(float3 p, float3 toSun)
    {
        float3 toLight = SonomaLightDirection(p, toSun);
        float3 up      = SonomaUp(p);
        float  mu      = dot(up, toLight);
        return _SonomaAirGround.rgb * (SonomaSunTable(0.0, mu) * max(mu, 0.0) * SonomaSunVisibility(p, toLight)
                                      + _SonomaAirNightAmbient.rgb + SonomaReflected(up, up, toSun));
    }

    // How much of the space glow a camera at the absolute point eye sees: 0 at the base surface,
    // where the Mie phase draws the sun's halo, rising as the Mie air thins above the camera, 1 in
    // space and outside a ring. 1 - the Mie density at the camera, which is the share of the
    // ground's Mie column below it.
    float SonomaSunGlowWeight(float3 eye)
    {
        float altitude = SonomaAltitude(eye);
        if (_SonomaSurface.x > 1.5 && altitude < 0.0) return 1.0;
        return 1.0 - exp(-max(altitude, 0.0) * _SonomaAirMie.z);
    }

    // The sun's disc and glow along the view ray (A5), for a ray that meets no ground, with the
    // ray's transmittance T: a limb-darkened HDR disc of _SonomaSunDisc.x's radius and .y's
    // intensity, and a glow of .z's strength falling to 1/e at six radii, both in the colour of the
    // sun above the air, dimmed and reddened by T. Bloom picks the disc up because it is over 1.
    float3 SonomaSunDisc(float3 eye, float3 dir, float3 toSun, float3 T)
    {
        float  oneMinusCosR = max(1.0 - _SonomaSunDisc.x, 1e-7);
        // The chord |dir - toSun| over the disc's: exact for small angles, and it keeps its digits
        // where 1 - cos does not.
        float  r      = length(dir - toSun) / sqrt(2.0 * oneMinusCosR);
        float  edge   = 1.0 - smoothstep(0.9, 1.0, r);
        float  limb   = 1.0 - 0.6 * (1.0 - sqrt(saturate(1.0 - r * r)));
        float  disc   = _SonomaSunDisc.y * limb * edge;
        float  cosA   = saturate(dot(dir, toSun));
        float  glow   = _SonomaSunDisc.z * SonomaSunGlowWeight(eye) * pow(cosA, 1.0 / (36.0 * oneMinusCosR));
        return _SonomaSunAbove.rgb * T * (disc + glow);
    }

    // What the skybox draws from the absolute point eye along the unit ray dir, per unit of the
    // scene's light (A5): the air's in-scatter out to the ground or into space, the night sky, and
    // either the fallback ground, where the ray meets the base surface, or the sun's disc. Under an
    // axial light the ray may end on the sun tube first, which glows at the disc's intensity in the
    // colour of the light at its source, with a soft edge; and there is no disc. Black with no air.
    // AtmosphereModel.Sky, with the disc and the tube added.
    float3 SonomaSkyView(float3 eye, float3 dir, float3 toSun)
    {
        if (_SonomaSunAbove.w < 0.5) return 0.0;
        float3 T;
        float  nearness = 1.0;
        float  ground = SonomaGroundDistance(eye, dir);
        float  tube   = SonomaAxial() ? SonomaTubeDistance(eye, dir, nearness) : SONOMA_FAR;
        float  end    = min(ground, tube);
        float3 sky    = SonomaInScatter(eye, dir, toSun, end, SONOMA_SKYBOX_STEPS, T) + _SonomaAirNight.rgb;
        if (tube < ground)
            sky += T * _SonomaSunAbove.rgb * _SonomaSunDisc.y * (1.0 - smoothstep(0.85, 1.0, nearness));
        else if (ground < SONOMA_FAR)
            sky += T * SonomaGroundColor(eye + dir * ground, toSun);
        else if (!SonomaAxial())
            sky += SonomaSunDisc(eye, dir, toSun, T);
        return sky;
    }

    // ---- The ground and the sea (A6) -------------------------------------------------------------
    //
    // What ForwardLit takes from the model, at a fragment of absolute position p whose local up is up.
    // Per unit of the scene's light, so each caller multiplies by the main light's colour.

    // The sun's light reaching p: AtmosphereModel.SunLight, from the table, times SonomaSunVisibility.
    // Reddened at sunset, and 0 where a sphere's ground hides the sun, on a plane or in a cylinder below
    // the horizon, and inside a cylinder where its own far wall does: so the terminator is soft and the
    // night side unlit. 1 with no air.
    float3 SonomaSunLight(float3 p, float3 up, float3 toSun)
    {
        float3 toLight = SonomaLightDirection(p, toSun);
        return _SonomaSunAbove.w < 0.5 ? 1.0
             : SonomaSunTable(SonomaAltitude(p), dot(up, toLight)) * SonomaSunVisibility(p, toLight);
    }

    // AtmosphereModel.Ambient: the sky's ambient from the table above, the ground's below, its albedo
    // lit by the sun and the sky, by the hemisphere a surface of normal n faces about the local up,
    // and the night ambient. 0 with no air, whose tables are black. The day part is scaled by the sun's
    // visibility at p: the table holds an unshadowed sky by altitude and angle alone, and inside a
    // cylinder's shadow the air above a point is mostly in shadow too, so a shadowed floor goes to the
    // night ambient rather than to a dim day. A ring's reflected light is here too, because everything
    // the scene draws takes its ambient from this function and the light casts no shadow.
    float3 SonomaAmbient(float3 n, float3 up, float3 p, float3 toSun)
    {
        float3 toLight = SonomaLightDirection(p, toSun);
        float  h       = SonomaAltitude(p);
        float  mu      = dot(up, toLight);
        float3 sky     = SonomaAmbientTable(h, mu);
        float3 ground  = _SonomaAirGround.rgb * (SonomaSunTable(h, mu) * max(mu, 0.0) + sky);
        float  skyView = 0.5 + 0.5 * dot(n, up);
        return lerp(ground, sky, skyView) * SonomaSunVisibility(p, toLight) + _SonomaAirNightAmbient.rgb
             + SonomaReflected(n, up, toSun);
    }

    // Aerial perspective (A6): a lit colour at positionWS, render space, seen from the camera
    // rendering this pass through the air between them, entering it at the shell when the camera is
    // outside: colour x T plus what the air scatters towards the camera, plus the night sky by the
    // share of the view the air hides, so fully hazed ground is the sky behind it, the colour the
    // skybox draws there. lightColor is the main light's. _WorldSpaceCameraPos is right here, where
    // it is wrong for the morph, because ForwardLit is a camera pass. The ray's direction and length
    // come from render space, where a short ray keeps its precision; only its start is absolute. With
    // no air the colour is unchanged.
    //
    // Under an axial light the sun tube can lie between the camera and the fragment, across the
    // drum from a far wall, and the skybox draws only where no terrain was. So here the fragment
    // draws the tube in front of it, as SonomaSkyView draws it, hazed up to the tube, and blended
    // over the hazed fragment by the tube's soft edge. Only pixels on the tube march twice.
    float3 SonomaAerialPerspectiveFrom(float3 color, float3 eye, float3 dir, float dist, float3 toSun, float3 lightColor)
    {
        float3 T;
        float3 light = SonomaInScatter(eye, dir, toSun, dist, SONOMA_FRAGMENT_STEPS, T);
        float3 hazed = color * T + (light + (1.0 - T) * _SonomaAirNight.rgb) * lightColor;
        float  nearness = 1.0;
        float  tube = SonomaAxial() ? SonomaTubeDistance(eye, dir, nearness) : SONOMA_FAR;
        if (tube < dist)
        {
            float3 tubeT;
            float3 tubeLight = SonomaInScatter(eye, dir, toSun, tube, SONOMA_FRAGMENT_STEPS, tubeT);
            float3 seen = (tubeLight + (1.0 - tubeT) * _SonomaAirNight.rgb
                         + tubeT * _SonomaSunAbove.rgb * _SonomaSunDisc.y) * lightColor;
            hazed = lerp(hazed, seen, 1.0 - smoothstep(0.85, 1.0, nearness));
        }
        return _SonomaSunAbove.w < 0.5 ? color : hazed;
    }

    float3 SonomaAerialPerspective(float3 color, float3 positionWS, float3 toSun, float3 lightColor)
    {
        float3 toFragment = positionWS - _WorldSpaceCameraPos;
        float  dist       = length(toFragment);
        return SonomaAerialPerspectiveFrom(color, _WorldSpaceCameraPos + _SonomaWorldOrigin,
                                           toFragment / max(dist, 1e-6), dist, toSun, lightColor);
    }

    // The sky the sea reflects at p along the reflected ray dir (A6): the air's in-scatter, the night
    // sky and the fallback ground, as the skybox draws them, in SONOMA_REFLECTION_STEPS, with no sun
    // disc, which the glint stands for. The ray starts a metre above the surface and is lifted to
    // the local horizon when it points below it, off a wave's back, so it never starts in the ground
    // a float position puts the sea's surface either side of. 0 with no air.
    float3 SonomaSkyLight(float3 p, float3 up, float3 dir, float3 toSun)
    {
        float  below  = min(dot(dir, up), 0.0);
        float3 ray    = normalize(dir - up * below + up * 1e-4);
        float3 start  = p + up;
        float3 T;
        float  ground = SonomaGroundDistance(start, ray);
        float3 sky    = SonomaInScatter(start, ray, toSun, ground, SONOMA_REFLECTION_STEPS, T) + _SonomaAirNight.rgb;
        sky += ground < SONOMA_FAR ? T * SonomaGroundColor(start + ray * ground, toSun) : 0.0;
        return _SonomaSunAbove.w < 0.5 ? 0.0 : sky;
    }
#endif

#endif // SONOMA_SKY_INCLUDED
