#ifndef SONOMA_FOREST_INCLUDED
#define SONOMA_FOREST_INCLUDED

// The forests (Docs/M7_Content_Plan.md, M7e): how light falls in them, what they look like past their last
// trees, and where each tree stands. Everything that is lit in a forest takes its light from here, so that
// trees, ground and rocks agree. A shader that draws trees defines SONOMA_FOREST_TREES first.
//
// One table says all of it (ForestCanopy): the share of its ground that a forest hides, by its density and
// the elevation of the view, and the mean height up the trees of what is seen. A sunbeam meets a crown just
// where a viewer in the sun would see one. So of the ground the share the sun can see is lit, and of what
// is at height h of a tree the share that shows past the crowns still above it, (1 - h)^2 of them.
//
// Needs SonomaCommon.hlsl; its light needs SonomaSky.hlsl, and the ground's part SonomaBiomes.hlsl, before
// it. The globals come from TerrainForest.Push every frame. No trees to a cell, what an unset global reads
// as, is no forest.

#define SONOMA_CANOPY_SIZE   float2(16.0, 12.0)     // ForestCanopy.Densities, Elevations
#define SONOMA_CANOPY_MOST   2.0                    // ForestCanopy.MostDensity
#define SONOMA_CANOPY_LOW    0.08715574             // ForestCanopy.LowestSine
#define SONOMA_CROWN_STEPS   8                      // TerrainForest.CrownSteps
#define SONOMA_CROWN_PERIOD  (1024.0 / 12.0)        // metres to the crowns' texture: a whole part of a third of _SonomaTextureOrigin's
#define SONOMA_CROWN_HEIGHT  12.0                   // metres, of the crowns in it
#define SONOMA_FOREST_SHRINK 0.35                   // the share of the far band that one tree takes to go
#define SONOMA_FOREST_SWAP   0.2                    // ForestParams.SwapBand

TEXTURE2D(_SonomaForestCanopy);                     // r the share hidden, g the mean height of what is seen, b the share in shade
SAMPLER(sampler_SonomaForestCanopy);
TEXTURE3D(_SonomaForestCrowns);                     // how high the forest stands, ranked 0..1 (ForestCrownJob)
#ifndef SONOMA_GROUND_INCLUDED
    float3 _SonomaTextureOrigin;                    // as SonomaGround.hlsl has it
#endif
float4 _SonomaForestParams;                         // (the table's density of a full forest, where the far band starts,
                                                    //  1 / its width, how far up the crowns' sides face)
float4 _SonomaForestEye;                            // the camera the trees are culled for, render space
float4 _SonomaForestShade;                          // (the share of a tree's sunlight that its own branches take,
                                                    //  the last share of the shadow distance that its shadows blend out over,
                                                    //  how much of the shadow on a tree is left out, and how much of every
                                                    //  shadow the sun's own shadow strength leaves out)
float4 _SonomaForestCrown[SONOMA_CROWN_STEPS];      // the crowns' colour, foot to top, linear
float4 _SonomaForestBiomes[8];                      // by biome slot, the trees' tint and size

bool SonomaHasForest() { return _SonomaForestParams.x > 0.0; }

// ForestCanopy.Look. Density is the table's (ForestParams.CanopyDensity).
float3 SonomaCanopyLook(float density, float sine)
{
    float2 at = float2(sqrt(saturate(density / SONOMA_CANOPY_MOST)), saturate((sine - SONOMA_CANOPY_LOW) / (1.0 - SONOMA_CANOPY_LOW)));
    return SAMPLE_TEXTURE2D_LOD(_SonomaForestCanopy, sampler_SonomaForestCanopy, (at * (SONOMA_CANOPY_SIZE - 1.0) + 0.5) / SONOMA_CANOPY_SIZE, 0).rgb;
}

// The elevation to read the table at, as a sine, for a unit direction over ground that slopes: trees stand
// upright, so it is as if the ground were level and the direction's own rise less the ground's under it.
// `ground` is the ground's normal, of any length.
float SonomaCanopySine(float3 dir, float3 up, float3 ground)
{
    float u = dot(dir, up), rise = max(dot(ground, dir) / max(dot(ground, up), 1e-3), 0.0);
    return rise / sqrt(max(rise * rise + 1.0 - u * u, 1e-6));
}

// The share of what is at this height of a tree, 0 for the ground, that a beam of the sun reaches.
float SonomaForestReached(float density, float height, float sine)
{
    return 1.0 - SonomaCanopyLook(density * (1.0 - height) * (1.0 - height), sine).z;
}

// A light's shadow strength lets a share of it through every shadow, and URP has put it in the shadow map's
// already. So the rule takes it too, or the shade changes where the map ends.
float SonomaForestThrough(float reached) { return lerp(reached, 1.0, _SonomaForestShade.w); }

// The share of the sunlight there is at this height. By the sine above.
float SonomaForestSun(float density, float height, float sine)
{
    return SonomaForestThrough(SonomaForestReached(density, height, sine));
}

// The same for a tree, which does not stand in its own shade: the way its sides face says that already. The
// 0.65 of the density it takes is a compromise and not a fit. Against the shadow map's own pictures less is
// better (0.5 leaves the forest 2.5% too dark, 0.65 3.7%, 1.15 7.2%), where a ray trace of the tile asks for
// about 1.15. Why the two differ is not known (Docs/M7_Content_Plan.md, M7e, amendment 13).
//
// A tree of stacked plates does stand in its own shade, whatever stands round it, and _SonomaForestShade.x is
// the share of its sunlight that takes (ForestSettings.OwnShade). `seen` is SonomaForestShadeSeen's, which goes for
// that shade too, and which the density here is not yet times.
float SonomaForestTreeSun(float density, float seen, float height, float sine)
{
    return SonomaForestThrough(SonomaForestReached(density * seen * 0.65, height, sine) * (1.0 - _SonomaForestShade.x * seen));
}

// What is left of the shade for an eye that looks along the sunbeams, times the density: whatever hides the
// sun there hides the shade it casts as well. Both unit, towards the eye and the sun. Fitted to a ray trace of
// the tile's floor, in which 5 degrees apart leaves about a fifth, 20 a half, and over 50 nearly all.
float SonomaForestShadeSeen(float3 toEye, float3 toLight)
{
    return 1.0 - exp(-2.6 * distance(toEye, toLight));
}

// The shadow on a tree as it is drawn, from the shadow map or the rule above alike, so that near and far stay
// one tone (ForestSettings.ShadowStrength). Not for the ground under it.
float SonomaForestSoften(float shadow) { return lerp(shadow, 1.0, _SonomaForestShade.z); }

// How far through the far band a point is, 0..1, from the eye the trees are culled for: not the camera of
// the pass, which a shadow pass may not have, and which in the Scene view is another. And what is left there
// of one tree and of all of them, as an area. `own` is the tree's alone, 0..1.
float SonomaForestBand(float3 positionWS)
{
    return saturate((distance(positionWS, _SonomaForestEye.xyz) - _SonomaForestParams.y) * _SonomaForestParams.z);
}

float SonomaForestStanding(float own, float band)
{
    return saturate(((1.0 - SONOMA_FOREST_SHRINK) * own + SONOMA_FOREST_SHRINK - band) / SONOMA_FOREST_SHRINK);
}

// The mean of that squared over the trees.
float SonomaForestLeft(float band)
{
    const float w = SONOMA_FOREST_SHRINK;
    float2 x = max(float2(1.0, w) - band, 0.0), in1 = min(x, w);
    float2 area = in1 * in1 * in1 / (3.0 * w * w) + x - in1;
    return (area.x - area.y) / (1.0 - w);
}

// -- Light -------------------------------------------------------------------------------------

#if defined(_SONOMA_SKY) && defined(SONOMA_SKY_INCLUDED)
    // The main light's shadow in a forest: the shadow map's, and as URP fades that out the forest's own,
    // which is its mean. `shadow` is GetMainLight's, already 1 where it has faded. URP's fade is a few metres
    // wide, over which a forest's hard shadows go flat in a line, so it can start earlier here
    // (ForestSettings.ShadowBlend), as far as there is shade to go over to: open ground keeps URP's.
    float SonomaForestShadow(float shadow, float3 positionWS, float sunlit)
    {
        #if defined(MAIN_LIGHT_CALCULATE_SHADOWS)
            float fade = GetMainLightShadowFade(positionWS), lit = max(shadow - fade * (1.0 - sunlit), 0.0);
            [branch] if (_SonomaForestShade.y > 0.0)
            {
                // How far through the shadow distance: the fade is d^2 z + w, and 1 at its end.
                float3 away  = positionWS - _WorldSpaceCameraPos;
                float  share = sqrt(dot(away, away) * _MainLightShadowParams.z / max(1.0 - _MainLightShadowParams.w, 1e-6));
                float  early = smoothstep(1.0 - _SonomaForestShade.y, 1.0, share) * saturate(4.0 * (1.0 - sunlit));
                float  map   = saturate((shadow - fade) / max(1.0 - fade, 1e-3));
                lit = lerp(map, sunlit, max(early, fade));
            }
            return lit;
        #else
            return shadow * sunlit;
        #endif
    }
#endif

#if defined(_SONOMA_SKY) && defined(SONOMA_SKY_INCLUDED) && defined(SONOMA_BIOMES_INCLUDED)
    struct SonomaWood
    {
        float  density;             // the table's
        float3 tint;                // of its trees
    };

    // The forest on ground of this cover and climate.
    SonomaWood SonomaWoodAt(float cover, float2 climate)
    {
        float4 low, high;
        SonomaBiomeWeights(climate, low, high);
        float4 look = low.x  * _SonomaForestBiomes[0] + low.y  * _SonomaForestBiomes[1] + low.z  * _SonomaForestBiomes[2] + low.w  * _SonomaForestBiomes[3]
                    + high.x * _SonomaForestBiomes[4] + high.y * _SonomaForestBiomes[5] + high.z * _SonomaForestBiomes[6] + high.w * _SonomaForestBiomes[7];
        SonomaWood w;
        w.density = cover * _SonomaForestParams.x * look.w * look.w;
        w.tint    = look.rgb;
        return w;
    }

    // The crowns' texture is turned as GroundBumpJob turns its noise, so that no ground lies along it.
    float3 SonomaCrownSpace(float3 v)
    {
        return float3(v.x + 2.0 * (v.y + v.z), v.y + 2.0 * (v.x - v.z), v.z + 2.0 * (v.x - v.y)) / (3.0 * SONOMA_CROWN_PERIOD);
    }

    // How high the forest stands, as the share of all ground where it is lower. Between texels that is a mean
    // of several, which crowd round a half, so it is spread out again by as much as they were measured to
    // have closed up. Without this the forest thins out with distance.
    float SonomaCrownRank(float3 q, float level)
    {
        float rank = SAMPLE_TEXTURE3D_LOD(_SonomaForestCrowns, sampler_TrilinearRepeat, q, level).r;
        return 0.5 + (rank - 0.5) * min(1.21 + 0.36 * level, 1.95);
    }

    // The far forest's crowns one by one, so that the grain of the trees does not stop where they do: times
    // their sunlight, times their colour and times the share hidden, each less 1 and 0 in the mean. The eye's
    // ray is followed down through crowns that are not there, which is what makes them stand up. They fade
    // out where they are too small to see. `all` is the canopy's look along the view, `pixel` metres.
    float3 SonomaForestCrowns(float density, float2 all, float pixel, float3 positionWS, float3 up, float3 ground, float3 toEye, float3 toLight)
    {
        // One way out, because the compiler cannot follow a return from inside the branch.
        float3 o     = 0.0;
        float  shown = 1.0 - smoothstep(1.5, 5.0, pixel);
        [branch] if (shown > 0.0)
        {
            float  covered = max(SonomaCanopyLook(density, 1.0).x, 0.02);
            float  rise    = max(dot(ground, toEye) / max(dot(ground, up), 1e-3), 0.08);
            float  level   = max(log2(pixel * (64.0 / SONOMA_CROWN_PERIOD)), 0.0);
            float3 foot    = SonomaCrownSpace(positionWS + _SonomaTextureOrigin), along = SonomaCrownSpace((toEye / rise - up) * SONOMA_CROWN_HEIGHT);
            float  steps   = clamp(ceil(2.5 / rise), 3.0, 10.0), hit = 0.0, rank = 0.0;
            float3 at      = foot;
            [loop] for (float y = 1.0 - 0.5 / steps; y > 0.0; y -= 1.0 / steps)
            {
                at   = foot + along * y;
                rank = SonomaCrownRank(at, level);
                if (rank > 1.0 - covered + covered * y) { hit = y; break; }
            }

            // The share of such rays that meet a crown, fitted by how far they lean and how thick the forest is.
            // Where the table has more hidden, a ray that met none sees the rest of it, low down between the
            // trees; where it has less, the crowns are thinner.
            float lean  = min(length(toEye / rise - up), 4.0), hidden = max(all.x, 0.02);
            float met   = 1.0 - pow(saturate(1.0 - covered), (1.0 + 0.95 * max(lean - 0.3, 0.0)) * min(1.0 + 0.0026 / (covered * covered), 3.9));
            float crown = min(hidden / met, 1.0), between = saturate((hidden - met) / max(1.0 - met, 0.02));
            o = float3(0.0, 0.8 * (hit - 0.44 * met * crown / hidden), (hit > 0.0 ? crown : between) / hidden - 1.0);
            [branch] if (hit > 0.0)
            {
                // A side is lit where the crown falls away towards the sun, which it does by 0.185 in the mean.
                float3 side = toLight - up * dot(toLight, up);
                o.x = 2.4 * (rank - SonomaCrownRank(at + SonomaCrownSpace(side * (1.6 / max(length(side), 0.05))), level) - 0.185);
            }
        }
        return o * shown;
    }

    // The forest as it looks from past its trees: its crowns' colour, lit, and how much of what is seen it
    // takes. That is what the trees gone from here would hide of what those left do not, so trees and ground
    // together keep one mean through the far band. Without haze; `ground` is the drawn ground's normal, and
    // `sun` and `light` the sun's light there and the main light's colour. `crowns` for one crown from the next
    // (SonomaForestCrowns), which only a pixel can show.
    float4 SonomaForestFar(SonomaWood wood, float band, bool crowns, float3 positionWS, float3 up, float3 ground, float3 toSun, float3 sun, float3 light)
    {
        float3 toEye = normalize(_WorldSpaceCameraPos - positionWS), at = positionWS + _SonomaWorldOrigin;
        float3 toLight = SonomaLightDirection(at, toSun);
        float  view  = SonomaCanopySine(toEye, up, ground);
        float2 all   = SonomaCanopyLook(wood.density, view).xy;
        float  left  = SonomaCanopyLook(wood.density * SonomaForestLeft(band), view).x;

        // The sides of the crowns that face the eye, eight ways round, each by how much of it is seen.
        float  sides = sqrt(saturate(1.0 - _SonomaForestParams.w * _SonomaForestParams.w));
        float3 east  = normalize(cross(abs(up.y) < 0.9 ? float3(0, 1, 0) : float3(1, 0, 0), up)), north = cross(up, east);
        const float4 c = float4(0.923880, 0.382683, -0.382683, -0.923880), s = float4(0.382683, 0.923880, 0.923880, 0.382683);
        float2 e = float2(dot(toEye, east), dot(toEye, north)) * sides, l = float2(dot(toLight, east), dot(toLight, north)) * sides;
        float2 rise = float2(dot(toEye, up), dot(toLight, up)) * _SonomaForestParams.w;
        float4 seen0 = saturate(rise.x + e.x * c + e.y * s), seen1 = saturate(rise.x + e.x * c - e.y * s);
        float4 lit0  = saturate(rise.y + l.x * c + l.y * s), lit1  = saturate(rise.y + l.x * c - l.y * s);
        float  facing = (dot(seen0, lit0) + dot(seen1, lit1)) / max(dot(seen0, 1.0) + dot(seen1, 1.0), 1e-4);

        float  step  = saturate(all.y) * (SONOMA_CROWN_STEPS - 1.0);
        uint   from  = min((uint)step, SONOMA_CROWN_STEPS - 2u);
        float3 crown = lerp(_SonomaForestCrown[from].rgb, _SonomaForestCrown[from + 1u].rgb, step - from) * wood.tint;
        // By a 1080p picture's pixel at the finest: a finer one would pay for a longer reach.
        float  pixel = distance(positionWS, _WorldSpaceCameraPos) * max(2.0 / (abs(UNITY_MATRIX_P._m11) * _ScreenParams.y), 0.0009);
        float3 grain = crowns ? SonomaForestCrowns(wood.density, all, pixel, positionWS, up, ground, toEye, toLight) : (float3)0.0;
        crown *= max(1.0 + grain.y, 0.0);
        float  sunlit = SonomaForestSoften(SonomaForestTreeSun(wood.density, SonomaForestShadeSeen(toEye, toLight), all.y, SonomaCanopySine(toLight, up, ground)));
        return float4(crown * (sun * (facing * sunlit * max(1.0 + grain.x, 0.0)) + light * SonomaAmbient(up * _SonomaForestParams.w, up, at, toSun)),
                      saturate((all.x - left) / max(1.0 - left, 1e-3) * (1.0 + grain.z)));
    }
#endif

// -- The trees ---------------------------------------------------------------------------------

#if defined(SONOMA_FOREST_TREES)

// As TerrainForest keeps them. A tile is 64 trees of the mesh, and nothing in the mesh says where they are:
// each is put on its own cell's place, turned and sized by itself. ForestPlacement.cs has the packing, so
// change the two together; ForestJobTests holds them to each other.

struct ForestTree               // ForestTree in C#
{
    uint place;                 // along east, then north, 16 bits each
    uint height;                // along up, then the rise to the parent's ground
    uint look;                  // turn 8, size 8 (0 for no tree), density 8 (the table's), region 4
    uint ground;                // tint 7, 7 and 6, then the slope along east and north, 6 each
};

struct ForestTile               // ForestTile in C#
{
    float3 origin;              // chunk-local
    float  elevation;
    float3 up;
    uint   slot;
    float3 east;
    float  spare;
};

StructuredBuffer<ForestTree> _ForestTrees;      // 64 to a tile, by the mesh's own number
StructuredBuffer<ForestTile> _ForestTiles;
StructuredBuffer<uint>       _ForestVisible;    // tile 16 bits, the chunk's sixteenths to draw 16
StructuredBuffer<float4>     _ForestChunks;     // the chunk in render space, and its depth
float4 _ForestLods;                             // where each level ends, metres
float  _ForestCastFrom;                         // the finest level that casts shadows (ForestSettings.ShadowLevel)
float4 _ForestWiden;                            // how much wider levels 1 to 4 are, seen from overhead
float4 _ForestNeedleFade;                       // (how far off needles are drawn, 1 / over how far before that they come); 0 for none

float4 _ForestBarkFade;                         // (how far off bark is drawn, 1 / over how far before that it fades, how deep it is); 0 for none
TEXTURE2D(_ForestBark); SAMPLER(sampler_ForestBark);

#define SONOMA_BARK_STEEPEST 2.0                // ForestBark.Steepest

// ForestBark.UnpackAxis.
float3 SonomaBarkAxis(float packed)
{
    float2 o = float2(fmod(packed, 4096.0), floor(packed / 4096.0)) / 4095.0 * 2.0 - 1.0;
    float3 d = float3(o.x, 1.0 - abs(o.x) - abs(o.y), o.y);
    if (d.y < 0.0) d.xz = (1.0 - abs(d.zx)) * (d.xz >= 0.0 ? 1.0 : -1.0);
    return normalize(d);
}

#define SONOMA_ANY_LEVEL 255u                   // for SonomaPlaceTree: a tree wherever it stands, by its true width

// How much of its needles a cushion has, 0 to 1, by where its middle is (ForestNeedles). The cushions' shader and the
// needles' both ask, so that the one shrinks as the other grows.
float SonomaNeedlesThere(float3 positionWS)
{
    return smoothstep(0.0, 1.0, (_ForestNeedleFade.x - distance(positionWS, _SonomaForestEye.xyz)) * _ForestNeedleFade.y);
}

float SonomaForestMetres(uint packed) { return ((int)(packed & 0xFFFFu) - 32768) * 0.002; }

struct SonomaTree
{
    bool   stands;
    float3 at;                  // its base on the drawn ground, render space
    float3 up;
    float3 x, z;                // its own axes over the ground
    float  size;
    float  wide;                // times its own width over the ground
    float3 tint;                // times the mesh's own colours
    float  density;             // of the forest round it, the table's
    float3 ground;              // the normal of the ground under it, not of unit length
    float  away, own;           // from the eye, and a number of its own, 0..1: the wind's
};

// The level a tree is drawn at. Each changes at its own distance, so that a forest never does so in a line.
uint SonomaTreeLevel(float away, float own)
{
    return (uint)(dot(step(_ForestLods * (1.0 - SONOMA_FOREST_SWAP * own), away), 1.0) + 0.5);
}

// The one place that says where a tree is. Its ground morphs, from its chunk's own surface to the
// chunk's parent's, by the chunk's own factor there. In the far band it shrinks away. A tile is drawn at
// every level that one of its trees is at (ForestCullJob), and a tree stands in only the one that is its own.
// `finest` is for the shadow map, where a tree of a finer level stands as that one.
SonomaTree SonomaPlaceTree(uint entry, uint tree, uint level, uint finest = 0u)
{
    uint       index  = entry & 0xFFFFu;
    ForestTile t      = _ForestTiles[index];
    ForestTree r      = _ForestTrees[index * 64u + tree];
    float4     chunk  = _ForestChunks[t.slot];
    uint       region = (r.look >> 24) & 15u;

    SonomaTree o;
    o.stands = (r.look & 0xFF00u) != 0u && ((entry >> (16u + region)) & 1u) != 0u;
    o.up     = t.up;
    float3 north  = cross(t.east, t.up);
    float  height = SonomaForestMetres(r.height);
    float3 fine   = chunk.xyz + t.origin + t.east * SonomaForestMetres(r.place) + north * SonomaForestMetres(r.place >> 16) + t.up * height;
    float  k      = SonomaMorphFactorAt(fine, t.up, t.elevation + height, chunk.w);
    o.at          = fine + t.up * (k * SonomaForestMetres(r.height >> 16));

    float s, c;
    sincos((r.look & 255u) * (6.2831853 / 256.0), s, c);
    o.x    = t.east * c + north * s;
    o.z    = north * c - t.east * s;
    // Its own for good, of the turn its cell gave it.
    float own = frac((r.look & 255u) * 0.61803399), other = frac((r.look & 255u) * 0.75487767);
    float standing = SonomaForestStanding(own, SonomaForestBand(o.at));
    float3 toEye  = _SonomaForestEye.xyz - o.at;
    float  away   = length(toEye), sine = dot(toEye, t.up) / max(away, 1e-3);
    o.stands = o.stands && standing > 0.0 && (level == SONOMA_ANY_LEVEL || max(SonomaTreeLevel(away, other), finest) == level);
    o.wide   = 1.0 + (level > 0u && level != SONOMA_ANY_LEVEL ? _ForestWiden[(level - 1u) & 3u] : 0.0) * sine * sine;
    o.size = ((r.look >> 8) & 255u) / 100.0 * standing;
    o.tint = float3(r.ground & 127u, (r.ground >> 7) & 127u, (r.ground >> 14) & 63u) * (2.0 / float3(127.0, 127.0, 63.0));
    o.density = ((r.look >> 16) & 255u) * (SONOMA_CANOPY_MOST / 255.0);
    float2 slope = (float2((r.ground >> 20) & 63u, r.ground >> 26) / 62.0 - 0.5) * 3.0;     // ForestTree.MostSlope either way
    o.ground = t.up - t.east * slope.x - north * slope.y;
    o.away   = away;
    o.own    = own;
    return o;
}

#endif // SONOMA_FOREST_TREES

#endif
