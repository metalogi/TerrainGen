#ifndef SONOMA_GRASS_INCLUDED
#define SONOMA_GRASS_INCLUDED

// Grass and what grows with it (Docs/M7_Content_Plan.md, M7g, H1 and H4): how thick it is, what colour, and what
// is left for the soil between it. SonomaGrassPlace.compute stands the tufts by this and the ground is coloured by
// it, so the two agree.
//
// A biome's colour is what its ground looks like from further off, plants and soil together. Where tufts are drawn
// the ground under them is the soil that gives that colour back, seen from overhead, once the plants are over it.
// Past the last tuft it is drawn as the two together, for the angle it is seen at: more plants the lower the eye.
// By the ground textures' own end (SonomaGround.hlsl) it is the plain biome colour again, to the bit.
//
// GrassPlacement and GrassCover repeat this in C#, and GrassTests holds them together. Needs SonomaBiomes.hlsl,
// SonomaGround.hlsl and SonomaForest.hlsl before it. The globals come from TerrainGrass.Push every frame; 0 in
// _SonomaGrassParams.x, what an unset global reads as, is no grass.

#define SONOMA_GRASS_COVER  float2(16.0, 16.0)      // GrassCover.Densities, Elevations
#define SONOMA_GRASS_MOST   2.0                     // GrassCover.MostDensity
#define SONOMA_GRASS_LOW    0.0261769               // GrassCover.LowestSine
#define SONOMA_GRASS_LEAST  0.01                    // GrassParams.Least
#define SONOMA_GRASS_FADE   0.35                    // GrassPlacement.FadeBand
#define SONOMA_GRASS_THIN   0.25                    // GrassPlacement.ThinBand
#define SONOMA_GRASS_BLADES 16.0                    // GrassPlacement.Blades

TEXTURE2D(_SonomaGrassCover);       // r the share hidden by grass and g how far up its blades, b and a the undergrowth's
SAMPLER(sampler_SonomaGrassCover);
float4 _SonomaGrassParams;          // (1 with grass, where the fade starts, 1 / its length, forest shade)
float4 _SonomaGrassSlope;           // (the cover's rock slope, start and end, the cliffs' in 1 - cosine, start and 1 / width)
float4 _SonomaGrassShore;           // (none below, all above, metres; the undergrowth's share in the open, and what wet adds)
float4 _SonomaGrassTone;            // (how light a blade is at its foot, grass and undergrowth; 1 / the mean of what is seen of each from overhead)
float4 _SonomaGrassEye;             // the camera the tufts are placed for, render space
float4 _SonomaGrassPlants[8];       // by biome slot, the grass's colour, linear, and its density
float4 _SonomaGrassLeaves[8];       // the undergrowth's
float4 _SonomaGrassSizes[8];        // the size of each, squared

bool SonomaHasGrass() { return _SonomaGrassParams.x > 0.5; }

// GrassCover.Look: (share hidden, how far up what is seen) of grass by density.x and of undergrowth by density.y.
float4 SonomaGrassLook(float2 density, float sine)
{
    float2 x = sqrt(saturate(density / SONOMA_GRASS_MOST));
    float  y = sqrt(saturate((sine - SONOMA_GRASS_LOW) / (1.0 - SONOMA_GRASS_LOW)));
    float2 g = (float2(x.x, y) * (SONOMA_GRASS_COVER - 1.0) + 0.5) / SONOMA_GRASS_COVER;
    float2 u = (float2(x.y, y) * (SONOMA_GRASS_COVER - 1.0) + 0.5) / SONOMA_GRASS_COVER;
    return float4(SAMPLE_TEXTURE2D_LOD(_SonomaGrassCover, sampler_SonomaGrassCover, g, 0).rg,
                  SAMPLE_TEXTURE2D_LOD(_SonomaGrassCover, sampler_SonomaGrassCover, u, 0).ba);
}

struct SonomaMeadow
{
    float2 tufts;               // GrassPlacement.Density: grass, undergrowth
    float2 density;             // the table's: the same by the square of their size
    float2 size;
    float3 grass, under;        // linear
};

float SonomaGrassSome(float density) { return saturate((density - SONOMA_GRASS_LEAST) / (1.0 - SONOMA_GRASS_LEAST)); }

// What grows on ground of this climate, cover and height, whose normal has this cosine with the up.
SonomaMeadow SonomaMeadowAt(float2 climate, float forest, float wetness, float elevation, float cosine)
{
    float4 low, high;
    SonomaBiomeWeights(climate, low, high);
    // Colour and size by how much of each biome's plants there are: a bare biome's do not show.
    float2 much = 0.0, area = 0.0;
    float3 grass = 0.0, under = 0.0;
    float  w[8] = { low.x, low.y, low.z, low.w, high.x, high.y, high.z, high.w };
    [unroll] for (int b = 0; b < 8; b++)
    {
        float2 d = w[b] * float2(_SonomaGrassPlants[b].a, _SonomaGrassLeaves[b].a), a = d * _SonomaGrassSizes[b].xy;
        much  += d;
        area  += a;
        grass += a.x * _SonomaGrassPlants[b].rgb;
        under += a.y * _SonomaGrassLeaves[b].rgb;
    }
    float c      = clamp(cosine, 1e-3, 1.0), slope = sqrt(1.0 - c * c) / c;
    float cliff  = saturate((1.0 - c - _SonomaGrassSlope.z) * _SonomaGrassSlope.w);
    float ground = smoothstep(_SonomaGrassShore.x, _SonomaGrassShore.y, elevation) * (1.0 - smoothstep(_SonomaGrassSlope.x, _SonomaGrassSlope.y, slope))
                 * (1.0 - cliff * cliff * (3.0 - 2.0 * cliff));

    SonomaMeadow m;
    m.tufts.x = SonomaGrassSome(much.x * ground * (1.0 - _SonomaGrassParams.w * forest));
    m.tufts.y = min(SonomaGrassSome(much.y * ground * saturate(_SonomaGrassShore.z + forest + _SonomaGrassShore.w * wetness)), 1.0 - m.tufts.x);
    float2 size2 = area / max(much, 1e-6);
    m.size    = sqrt(size2);
    m.density = m.tufts * size2;
    m.grass   = grass / max(area.x, 1e-6);
    m.under   = under / max(area.y, 1e-6);
    return m;
}

// GrassCover.Seen: the plants' colour as it is seen, and the share of the ground they hide.
float4 SonomaMeadowSeen(SonomaMeadow m, float sine, float standing)
{
    float4 look = SonomaGrassLook(m.density * standing, sine);
    float2 tone = lerp(_SonomaGrassTone.xy, 1.0, look.yw) * _SonomaGrassTone.zw;
    float  both = max(look.x + look.z, 1e-6);
    return float4((m.grass * (look.x * tone.x) + m.under * (look.z * tone.y)) / both, 1.0 - (1.0 - look.x) * (1.0 - look.z));
}

// GrassCover.Soil.
float3 SonomaMeadowSoil(SonomaMeadow m, float3 ground)
{
    float4 plants = SonomaMeadowSeen(m, 1.0, 1.0);
    return max(ground - plants.a * plants.rgb, 0.0) / (1.0 - plants.a);
}

// How far through the fade at the end of the reach, 0..1, from the eye the tufts are placed for.
float SonomaGrassBand(float3 positionWS)
{
    return saturate((distance(positionWS, _SonomaGrassEye.xyz) - _SonomaGrassParams.y) * _SonomaGrassParams.z);
}

// GrassPlacement.Standing and Left: what is left of a tuft there, and of all of them.
float SonomaGrassStanding(float own, float band) { return saturate(((1.0 - SONOMA_GRASS_FADE) * own + SONOMA_GRASS_FADE - band) / SONOMA_GRASS_FADE); }
float SonomaGrassLeft(float band)
{
    float2 x = max(float2(band, band - (1.0 - SONOMA_GRASS_FADE)), 0.0), most = min(x, SONOMA_GRASS_FADE), gone = most * most / (2.0 * SONOMA_GRASS_FADE) + x - most;
    return saturate(1.0 - (gone.x - gone.y) / (1.0 - SONOMA_GRASS_FADE));
}

// GrassPlacement.Keep and Kept: what is left of a blade's width when this share of them is to stay, and the mean of it.
float SonomaGrassKeep(float share, float own) { return saturate((share * (1.0 + SONOMA_GRASS_THIN) - own) / (share * SONOMA_GRASS_THIN)); }
float SonomaGrassKept(float share)
{
    float over = max(share * (1.0 + SONOMA_GRASS_THIN) - 1.0, 0.0);
    return share + 0.5 * (share * SONOMA_GRASS_THIN - over * over / (share * SONOMA_GRASS_THIN));
}

// The ground's flat colour where this grows, for what is drawn there: the soil between the tufts, and over the share
// that those gone with distance no longer hide, the plants'. `whole` for something that no tuft stands over, a far rock
// say: the two together, wherever it is. `bare` is the share of it that is soil, which alone has the soil's shine.
float3 SonomaMeadowGround(SonomaMeadow m, float3 flatColor, bool whole, float3 positionWS, float3 up, float3 ground, out float bare)
{
    float3 o = flatColor;
    bare = 1.0;
    float3 toEye = _WorldSpaceCameraPos - positionWS;
    float  away  = length(toEye), end = SonomaHasGround() ? smoothstep(_SonomaGroundFade.z, _SonomaGroundFade.w, away) : smoothstep(1000.0, 5000.0, away);
    [branch] if (SonomaHasGrass() && m.density.x + m.density.y > 0.0 && end < 1.0)
    {
        float3 soil = SonomaMeadowSoil(m, flatColor);
        float  band = whole ? 1.0 : SonomaGrassBand(positionWS);
        o = soil;
        [branch] if (band > 0.0)
        {
            float  sine = SonomaCanopySine(toEye / max(away, 1e-6), up, ground);
            float4 all  = SonomaMeadowSeen(m, sine, 1.0);
            float  left = band < 1.0 ? SonomaMeadowSeen(m, sine, SonomaGrassLeft(band)).a : 0.0;
            bare = 1.0 - saturate((all.a - left) / max(1.0 - left, 1e-3));
            o    = lerp(all.rgb, soil, bare);
        }
        o    = lerp(o, flatColor, end);
        bare = lerp(bare, 1.0, end);
    }
    return o;
}

#endif // SONOMA_GRASS_INCLUDED
