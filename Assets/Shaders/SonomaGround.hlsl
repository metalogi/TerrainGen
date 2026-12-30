// The ground's textures, close up (Docs/M7_Content_Plan.md, M7c). SonomaTerrainTriplanar's ForwardLit
// alone includes it, after SonomaCommon.hlsl and SonomaBiomes.hlsl.
//
// The rule it keeps: a texture varies the ground and never colours it. Each packed albedo is the
// texture over its own mean (GroundMaterial), so what is drawn close up averages to the flat colour
// the ground has from orbit, and past the fade it is that colour exactly. Two things are let off, both
// gone with distance: wet ground is darker, and smooth or wet ground glints towards the light.
//
// Which textures: every ground material is a slice of two arrays. A fragment weighs the slices by its
// biomes, its beach and its cliff, and samples the two heaviest, less the third's weight, so nothing
// jumps where the order changes. Each is projected along the two world axes the surface faces most.
//
// The globals come from GroundTextures.Push every frame; a slice count of 0, what an unset global reads
// as, is no textures.
#ifndef SONOMA_GROUND_INCLUDED
#define SONOMA_GROUND_INCLUDED

#define SONOMA_MAX_GROUND  8        // GroundTextures.MaxSlices
#define SONOMA_GROUND_WIDE 16.0     // GroundTextures.WideScale
#define SONOMA_GROUND_MEAN 0.25     // GroundMaterial.PackedMean
#define SONOMA_BUMP_TEXELS 64.0     // GroundBumpJob.Size
#define SONOMA_BUMP_RANGE  4.0      // GroundBumpJob.Range

TEXTURE2D_ARRAY(_SonomaGroundAlbedo);   // rgb the albedo over its mean x 0.25, a the height
TEXTURE2D_ARRAY(_SonomaGroundDetail);   // rg the normal's x and y, b the roughness, a the occlusion x 0.5
SAMPLER(sampler_SonomaGroundAlbedo);
TEXTURE3D(_SonomaGroundBumps);          // the bumps' slope over their range, 128 of 255 for none
SAMPLER(sampler_SonomaGroundBumps);

float4 _SonomaGroundParams;                     // (slices, the rock's, the beach's, a bit for each that breaks its tiling)
float4 _SonomaGroundSlice[SONOMA_MAX_GROUND];   // (1 / period, albedo, normal and roughness strengths)
float4 _SonomaGroundLow[SONOMA_MAX_GROUND];     // 1 at each of biomes 0..3 that draws the slice
float4 _SonomaGroundHigh[SONOMA_MAX_GROUND];    // and of biomes 4..7
float4 _SonomaGroundFade;                       // near start and end, wide start and end, metres
float4 _SonomaGroundShore;                      // all sand below x, none above y; none colder than z; w a sea
float4 _SonomaGroundBeach;                      // the beach's colour, linear
float4 _SonomaGroundMix;                        // height blend, wide strength, wet darkening, wet gloss
float4 _SonomaGroundBump;                       // 1 / the metres the smallest bumps repeat in, their slope

// The world's origin reduced modulo 1,024 m, in double, before it was a float
// (WorldOriginSystem.TextureOrigin). Adding _SonomaWorldOrigin instead would quantise the coordinate to
// half a metre at Earth's radius. Every period divides the modulus, so the pattern stays where it is
// when the origin moves.
float3 _SonomaTextureOrigin;

bool SonomaHasGround() { return _SonomaGroundParams.x > 0.5; }

// How much of the ground is beach at this elevation and temperature.
float SonomaBeach(float elevation, float temperature)
{
    return _SonomaGroundShore.w * smoothstep(_SonomaGroundShore.y, _SonomaGroundShore.x, elevation)
         * saturate((temperature - _SonomaGroundShore.z) / 6.0);
}

struct SonomaGround
{
    float3 albedo;
    float3 normal;
    float  roughness;
    float  occlusion;   // about 1
    float  near;        // 1 close up, 0 where the textures have faded
};

// The two axes n faces most, their weights summing to one, continuous as n turns: the second's weight
// is 0 where it changes places with the third.
void SonomaProjection(float3 n, out int first, out int second, out float2 weights)
{
    float3 a = abs(n);
    first       = a.x > a.y ? (a.x > a.z ? 0 : 2) : (a.y > a.z ? 1 : 2);
    int least   = a.x < a.y ? (a.x < a.z ? 0 : 2) : (a.y < a.z ? 1 : 2);
    if (least == first) least = first == 2 ? 1 : 2;     // all three equal
    second  = 3 - first - least;
    weights = saturate((float2(a[first], a[second]) - 0.5773) / (1.0 - 0.5773));
    weights = weights * weights * weights + float2(1e-6, 0.0);
    weights /= weights.x + weights.y;
}

// A point's texture coordinate seen along an axis, and a gradient in that plane back in the world. A
// slope is the same vector from either side of the plane, so no axis's sign matters, and neither does
// the topology's handedness.
float2 SonomaPlane(float3 p, int axis)   { return axis == 0 ? p.zy : axis == 1 ? p.xz : p.xy; }
float3 SonomaUnplane(float2 g, int axis) { return axis == 0 ? float3(0, g.y, g.x) : axis == 1 ? float3(g.x, 0, g.y) : float3(g, 0); }

struct SonomaSurfel
{
    float3 variation;   // times the flat colour; averages 1
    float  height;      // averages 0
    float3 gradient;    // what the normal gains, in the world
    float  roughness;
    float  occlusion;
};

struct SonomaPoint
{
    float3 p, dx, dy;       // reduced world position and its screen derivatives
    int    first, second;
    float2 weights;
    float  near, wide;
};

// The albedo sixteen times as large, turned and shifted so that the two never line up. Its footprint is
// at least a 64th of the texture, so it draws patches of light and dark and never a leaf two metres long.
float4 SonomaSampleWide(SonomaPoint at, int axis, float slice, float frequency)
{
    frequency /= SONOMA_GROUND_WIDE;
    float2 uv = SonomaPlane(at.p, axis).yx * frequency + float2(0.37, 0.61);
    float2 dx = SonomaPlane(at.dx, axis).yx * frequency, dy = SonomaPlane(at.dy, axis).yx * frequency;
    float  lx = max(length(dx), 1e-8), ly = max(length(dy), 1e-8);
    dx = (dx + float2(1e-8, 0.0)) * max(1.0, 0.015625 / lx);
    dy = (dy + float2(0.0, 1e-8)) * max(1.0, 0.015625 / ly);
    return SAMPLE_TEXTURE2D_ARRAY_GRAD(_SonomaGroundAlbedo, sampler_SonomaGroundAlbedo, uv, slice, dx, dy);
}

SonomaSurfel SonomaSampleSlice(SonomaPoint at, int slice)
{
    float4 shape = _SonomaGroundSlice[slice];
    float  total = at.weights.x + (at.weights.y > 0.003 ? at.weights.y : 0.0);
    SonomaSurfel s;
    s.variation = 1.0;
    s.height    = 0.0;
    s.gradient  = 0.0;
    s.roughness = 1.0;
    s.occlusion = 1.0;

    // The wide sample breaks up the near one's tiling, and carries on when it has gone.
    float4 broad = 0.0;
    [branch] if (at.wide > 0.0)
    {
        [loop] for (int k = 0; k < 2; k++)
        {
            int   axis = k == 0 ? at.first : at.second;
            float w    = at.weights[k];
            [branch] if (w > 0.003) broad += w * SonomaSampleWide(at, axis, slice, shape.x);
        }
        broad /= total;
        s.variation = lerp(1.0, broad.rgb / SONOMA_GROUND_MEAN, at.wide * _SonomaGroundMix.y * min(shape.y, 1.0));
    }

    [branch] if (at.near > 0.0)
    {
        // A texture that breaks its tiling is drawn from two of many offsets, handed over as the wide
        // sample's height rises and falls. The offsets belong to whole steps of it, so nothing jumps.
        bool   broken = ((uint)(_SonomaGroundParams.w + 0.5) >> (uint)slice) & 1u;
        float  walk   = broken ? broad.a * 12.0 : 0.0, stepAt = floor(walk);
        float  over   = broken ? smoothstep(0.25, 0.75, walk - stepAt) : 0.0;
        float2 one    = broken ? frac(sin(stepAt * float2(12.99, 78.23)) * 43.76) : 0.0;
        float2 other  = frac(sin((stepAt + 1.0) * float2(12.99, 78.23)) * 43.76);

        float4 albedo = 0.0, detail = 0.0;
        [loop] for (int n = 0; n < 4; n++)
        {
            int   axis = n < 2 ? at.first : at.second;
            float side = n < 2 ? at.weights.x : at.weights.y;
            float w    = side * ((n & 1) ? over : 1.0 - over);
            [branch] if (side > 0.003 && w > 0.0)
            {
                float2 uv = SonomaPlane(at.p, axis) * shape.x + ((n & 1) ? other : one);
                float2 dx = SonomaPlane(at.dx, axis) * shape.x, dy = SonomaPlane(at.dy, axis) * shape.x;
                albedo += w * SAMPLE_TEXTURE2D_ARRAY_GRAD(_SonomaGroundAlbedo, sampler_SonomaGroundAlbedo, uv, slice, dx, dy);
                float4 d = SAMPLE_TEXTURE2D_ARRAY_GRAD(_SonomaGroundDetail, sampler_SonomaGroundAlbedo, uv, slice, dx, dy);
                detail += w * d;
                float2 t = d.xy * 2.0 - 1.0;
                s.gradient += w * SonomaUnplane(t / sqrt(max(1.0 - dot(t, t), 0.04)), axis);
            }
        }
        s.variation *= lerp(1.0, albedo.rgb / (SONOMA_GROUND_MEAN * total), at.near * shape.y);
        s.height    = (albedo.a / total - 0.5) * at.near;
        s.gradient *= at.near * shape.z / total;
        s.roughness = lerp(1.0, saturate(detail.b / total * shape.w), at.near);
        s.occlusion = lerp(1.0, detail.a * 2.0 / total, at.near);
    }
    s.variation = max(s.variation, 0.0);
    return s;
}

// Large soft bumps, for the light alone, where the textures' own have gone and the mesh is too coarse to
// have any: three sizes, each twice the last and as steep, from the baked cube (GroundBumpJob). `footprint`
// is the longer side of the pixel on the ground, and the mips flatten a size that is too small for it.
// What the normal gains, in the world.
float3 SonomaBumps(float3 p, float footprint)
{
    float3 slope     = 0.0;
    float  frequency = _SonomaGroundBump.x;
    float  level     = log2(max(footprint * frequency * SONOMA_BUMP_TEXELS, 1e-6));
    [unroll] for (int k = 0; k < 3; k++, frequency *= 0.5, level -= 1.0)
        slope += SAMPLE_TEXTURE3D_LOD(_SonomaGroundBumps, sampler_SonomaGroundBumps, p * frequency + 0.31 * k, max(level, 0.0)).xyz;
    slope = (slope * 255.0 - 3.0 * 128.0) / 127.0;      // three texels' worth of none
    return slope * -(SONOMA_BUMP_RANGE * _SonomaGroundBump.y);
}

// The flat colour of a slice here times its weight: its biomes', and the beach's or the cliff's where
// they draw it.
float3 SonomaSliceColor(int slice, float4 low, float4 high, float beach, float cliff, float3 cliffColor)
{
    float3 c = 0.0;
    float4 l = low * _SonomaGroundLow[slice], h = high * _SonomaGroundHigh[slice];
    [unroll] for (int b = 0; b < 4; b++)
        c += l[b] * _SonomaBiomeColors[b].rgb + h[b] * _SonomaBiomeColors[b + 4].rgb;
    c *= (1.0 - beach) * (1.0 - cliff);
    if (slice == (int)_SonomaGroundParams.z) c += _SonomaGroundBeach.rgb * (beach * (1.0 - cliff));
    if (slice == (int)_SonomaGroundParams.y) c += cliffColor * cliff;
    return c;
}

// The ground at a fragment: `flatColor` is the colour it has from orbit, the biomes' with the beach and
// the cliff over them, and is what comes back wherever the textures have faded.
SonomaGround SonomaGroundAt(float3 flatColor, float3 cliffColor, float cliff, float beach, float2 climate, float wetness,
                            float3 positionWS, float3 normalWS)
{
    SonomaGround g;
    g.albedo    = flatColor;
    g.normal    = normalWS;
    g.roughness = 1.0;
    g.occlusion = 1.0;
    g.near      = 0.0;

    // Taken outside the branch: a derivative inside one is undefined. Of the render-space position,
    // which is smooth; so is its sum with the origin, one constant for the frame.
    float3 dx = ddx(positionWS), dy = ddy(positionWS);
    float  distance = length(positionWS - _WorldSpaceCameraPos);
    [branch] if (SonomaHasGround() && distance < _SonomaGroundFade.w)
    {
        SonomaPoint at;
        at.p    = positionWS + _SonomaTextureOrigin;
        at.dx   = dx;
        at.dy   = dy;
        at.near = 1.0 - smoothstep(_SonomaGroundFade.x, _SonomaGroundFade.y, distance);
        at.wide = 1.0 - smoothstep(_SonomaGroundFade.z, _SonomaGroundFade.w, distance);
        SonomaProjection(normalWS, at.first, at.second, at.weights);

        float4 low, high;
        SonomaBiomeWeights(climate, low, high);
        int   one = 0, two = 0;
        float w1 = -1.0, w2 = -1.0, w3 = 0.0;
        [loop] for (int s = 0; s < (int)_SonomaGroundParams.x; s++)
        {
            float w = (dot(low, _SonomaGroundLow[s]) + dot(high, _SonomaGroundHigh[s])) * (1.0 - beach) * (1.0 - cliff);
            if (s == (int)_SonomaGroundParams.z) w += beach * (1.0 - cliff);
            if (s == (int)_SonomaGroundParams.y) w += cliff;
            if (w > w1)      { w3 = max(w2, 0.0); w2 = w1; two = one; w1 = w; one = s; }
            else if (w > w2) { w3 = max(w2, 0.0); w2 = w; two = s; }
            else             { w3 = max(w3, w); }
        }
        w2 = max(w2, 0.0);
        // The heavier's share of the two, each less the third's, stretched so that a trace of a second
        // ground costs no samples.
        float share = (w1 - w3 + 1e-5) / max(w1 + w2 - 2.0 * w3 + 1e-5, 1e-5);
        share = saturate(share * 1.06 - 0.03);

        SonomaSurfel a = SonomaSampleSlice(at, one);
        float3 c1 = SonomaSliceColor(one, low, high, beach, cliff, cliffColor) / max(w1, 1e-4);
        float3 drawn = c1 * a.variation, mean = c1;
        [branch] if (share < 1.0)
        {
            SonomaSurfel b = SonomaSampleSlice(at, two);
            float3 c2 = SonomaSliceColor(two, low, high, beach, cliff, cliffColor) / max(w2, 1e-4);
            // The higher of the two shows through where they meet, evenly enough about the share that
            // the ground's mean colour stays put.
            float x = saturate(share + _SonomaGroundMix.x * 4.0 * share * (1.0 - share) * (a.height - b.height));
            drawn       = lerp(c2 * b.variation, drawn, x);
            mean        = lerp(c2, c1, share);
            a.gradient  = lerp(b.gradient,  a.gradient,  x);
            a.roughness = lerp(b.roughness, a.roughness, x);
            a.occlusion = lerp(b.occlusion, a.occlusion, x);
        }

        // The difference the textures make, added to the flat colour, so a third ground's colour is kept
        // and nothing is left of the textures where they have faded.
        float wet   = wetness * at.wide;
        g.albedo    = max(flatColor + drawn - mean, 0.0) * (1.0 - _SonomaGroundMix.z * wet);
        float3 lean = a.gradient;
        [branch] if (_SonomaGroundBump.y > 0.0)
            lean += SonomaBumps(at.p, sqrt(max(dot(dx, dx), dot(dy, dy)))) * (at.wide * (1.0 - beach));
        g.normal    = normalize(normalWS + lean - normalWS * dot(normalWS, lean));
        g.roughness = a.roughness * (1.0 - _SonomaGroundMix.w * wet);
        g.occlusion = a.occlusion;
        g.near      = at.near;
    }
    return g;
}

// The ground's shine under the main light, per unit of its light on the surface: URP's direct specular
// for a surface that is no metal, less what a fully rough one has. That part is an even veil over
// everything, and past the fade nothing has it; left in, it made a dark forest's ground paler close up
// than further off. What remains is the glint of smooth or wet ground.
float SonomaGroundShine(float3 n, float3 toLight, float3 toEye, float roughness)
{
    float3 h   = SafeNormalize(toLight + toEye);
    float  nh  = saturate(dot(n, h)), lh = saturate(dot(toLight, h));
    float  r   = max(roughness * roughness, 0.05), r2 = r * r;
    float  d   = nh * nh * (r2 - 1.0) + 1.00001;
    float  shine = r2 / (d * d * (r * 4.0 + 2.0)) - 1.0 / 6.0;     // the first term is 1/6 at roughness 1
    return 0.04 * max(shine, 0.0) / max(0.1, lh * lh);
}

#endif // SONOMA_GROUND_INCLUDED
