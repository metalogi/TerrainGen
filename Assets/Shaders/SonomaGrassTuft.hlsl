#ifndef SONOMA_GRASS_TUFT_INCLUDED
#define SONOMA_GRASS_TUFT_INCLUDED

// A tuft as SonomaGrassPlace.compute hands it to SonomaGrass.shader: 52 bytes (TerrainGrass.TuftStride).
struct GrassTuft
{
    float3 at;                      // its foot on the drawn ground, render space
    uint   turnOwn;                 // its turn and its own number, 16 bits each
    uint   up;                      // ten bits a component
    uint   ground;                  // the way it is lit
    uint   size;                    // two halves: its size, and what is left of it in the fade
    uint   share;                   // the share of its blades to draw, and how much of the sun a forest leaves it
    // Of a white light, at its foot, its own colour in them: the sun's, the ambient, and the haze's with whether
    // it is undergrowth.
    uint   light0, light1, light2, light3, light4;
};

uint   PackTwo(float a, float b) { return f32tof16(a) | (f32tof16(b) << 16); }
float2 UnpackTwo(uint v)         { return float2(f16tof32(v & 0xFFFFu), f16tof32(v >> 16)); }

// ScatterPlacement.PackNormal.
uint   GrassPackNormal(float3 n) { uint3 q = (uint3)round(saturate(n * 0.5 + 0.5) * 1023.0); return q.x | (q.y << 10) | (q.z << 20); }
float3 GrassUnpackNormal(uint v) { return normalize(float3(v & 1023u, (v >> 10) & 1023u, (v >> 20) & 1023u) / 1023.0 * 2.0 - 1.0); }

#endif // SONOMA_GRASS_TUFT_INCLUDED
