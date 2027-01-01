#ifndef SONOMA_WIND_INCLUDED
#define SONOMA_WIND_INCLUDED

// One wind for the grass and the trees (Docs/M7_Content_Plan.md, M7g, H5). WindField is this in C#, and WindTests holds the
// two together. The globals come from TerrainWind.Push every frame; all 0, what unset ones read as, is still air, and
// then nothing here moves anything by a bit.
//
// A gust is read at the render-space position plus _SonomaTextureOrigin, the origin modulo 1,024 m, in which every gust
// fits a whole number of times. So nothing jumps at a rebase.

#if !defined(SONOMA_GROUND_INCLUDED) && !defined(SONOMA_FOREST_INCLUDED)
    float3 _SonomaTextureOrigin;        // as SonomaGround.hlsl has it
#endif
float4 _SonomaGusts[4];                 // (cycles a metre, amplitude)
float4 _SonomaGustPhase;
float4 _SonomaWind;                     // (the way it blows, the clock: 64 s as 0..1)
float4 _SonomaWindGrass;                // (radians the tips of grass and of undergrowth lean in the mean wind, how much of that
                                        //  a tuft shakes by, how much lighter it is in a gust)
float4 _SonomaWindTrees;                // (metres a tree's top leans, and its branches stir; where that starts to fade, 1 / over how far)

#define SONOMA_TREE_SWAY   0.6          // TerrainWind.Sway
#define SONOMA_TREE_ACROSS 0.25         // TerrainWind.Across
#define SONOMA_TAU         6.2831853
#define SONOMA_GRASS_TALL  0.44         // metres, of the tallest blade of a tuft of size 1, and of undergrowth's
#define SONOMA_UNDER_TALL  0.18

bool SonomaWindyGrass() { return _SonomaWindGrass.x + _SonomaWindGrass.y + _SonomaWindGrass.w > 0.0; }
bool SonomaWindyTrees() { return _SonomaWindTrees.x + _SonomaWindTrees.y > 0.0; }

// How much harder it blows here than on average: -1 to 1 at most, 0 in the mean.
float SonomaGust(float3 positionWS)
{
    float3 p = positionWS + _SonomaTextureOrigin;
    float4 phase = float4(dot(_SonomaGusts[0].xyz, p), dot(_SonomaGusts[1].xyz, p), dot(_SonomaGusts[2].xyz, p), dot(_SonomaGusts[3].xyz, p)) + _SonomaGustPhase;
    return dot(float4(_SonomaGusts[0].w, _SonomaGusts[1].w, _SonomaGusts[2].w, _SonomaGusts[3].w), sin(SONOMA_TAU * frac(phase)));
}

// The way it blows over ground with this up, not of unit length: WindField.Along.
float3 SonomaWindAlong(float3 up) { return _SonomaWind.xyz - up * dot(_SonomaWind.xyz, up); }

// A swing of something's own: `times` whole swings in 64 seconds, so that it goes on through the clock's wrap.
float SonomaSwing(float times, float own) { return SONOMA_TAU * frac(_SonomaWind.w * times + own); }

// The lean of a tuft's tallest tip, radians, along the ground. `own` is the tuft's alone, 0..1.
float3 SonomaGrassLean(float gust, float3 up, float own, bool under)
{
    float3 along = SonomaWindAlong(up);
    float  swing = SonomaSwing(70.0 + floor(own * 61.0), own * 7.0), shake = _SonomaWindGrass.z;
    return (along * (1.0 + shake * sin(swing)) + cross(up, along) * (0.5 * shake * cos(swing))) * ((under ? _SonomaWindGrass.y : _SonomaWindGrass.x) * (1.0 + gust));
}

// Bends a point about a tuft's foot, and the way it faces, over an arc: `lean` is the way along the ground, in radians a
// metre of height. A blade that stood straight keeps its length, and the foot stays. None ends up in the ground.
void SonomaBend(float3 lean, float3 up, inout float3 v, inout float3 n)
{
    float k = length(lean), h = dot(v, up);
    if (k <= 0.0 || h <= 0.0) return;
    float3 dir = lean / k;
    float  a = dot(v, dir), angle = max(k * h, 1e-3), s, c;
    sincos(angle, s, c);
    float  rise = max(h * (s / angle) - a * s, 0.3 * h);
    v += dir * (a * (c - 1.0) + h * ((1.0 - c) / angle)) + up * (rise - h);
    float  na = dot(n, dir), nu = dot(n, up);
    n += dir * (na * (c - 1.0) + nu * s) + up * (nu * (c - 1.0) - na * s);
}

// How far a point of a tree is moved. `foot` is the tree's in render space, `own` its alone, `away` the camera's distance
// from it, `height` how far up it the point is, 0..1, and `at` the point about the tree's foot before it is turned. The
// foot does not move, so a tree never leaves its collider.
float3 SonomaTreeLean(float3 foot, float3 up, float own, float away, float height, float3 at, float size)
{
    float still = 1.0 - saturate((away - _SonomaWindTrees.z) * _SonomaWindTrees.w);
    float3 moved = 0.0;
    [branch] if (still > 0.0)
    {
        float3 along = SonomaWindAlong(up), across = cross(up, along);
        float  hard  = 1.0 + SonomaGust(foot), swing = SonomaSwing(14.0 + floor(own * 13.0), own * 5.0), h = saturate(height);
        moved = (along * (1.0 + SONOMA_TREE_SWAY * sin(swing)) + across * (SONOMA_TREE_ACROSS * cos(swing))) * (_SonomaWindTrees.x * h * h);
        // The branches' ends, each in its own time by where it is, so that corners at one place stay together.
        float stir = _SonomaWindTrees.y * (1.0 - smoothstep(30.0, 60.0, away)) * saturate(length(at.xz) * 0.5) * saturate(4.0 * h);
        float beat = SonomaSwing(50.0 + floor(own * 31.0), dot(at, float3(0.31, 0.23, 0.37)));
        moved = (moved + (up * sin(beat) + along * (0.5 * cos(beat))) * stir) * (hard * size * still);
    }
    return moved;
}

#endif // SONOMA_WIND_INCLUDED
