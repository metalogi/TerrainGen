// Biomes from climate, per fragment: the shader's half of Biomes.Classify (Docs/M7_Content_Plan.md,
// C1). The vertex carries the temperature and moisture at the ground, and this turns them into the
// biomes' weights, so how many biomes there are touches no vertex.
//
// Shared by everything shaded by climate. A copy would drift, and a tree tinted by other weights
// than the ground under it shows. BiomeShaderTests draws these functions and holds them to the C#.
//
// Include it after Core.hlsl. It reads only the globals below, which TerrainRoot pushes every frame;
// globals for the reason _SonomaMorphRanges is, and because the material is shared by scenes with
// different tables.
#ifndef SONOMA_BIOMES_INCLUDED
#define SONOMA_BIOMES_INCLUDED

#define SONOMA_MAX_BIOMES 8                 // Biomes.MaxBiomes
#define SONOMA_CLIMATE_MIN  (-96.0)         // Biomes.TemperatureMin
#define SONOMA_CLIMATE_SPAN 160.0           // Biomes.TemperatureSpan
#define SONOMA_BIOME_FLOOR  1e-4            // Biomes.DistanceFloor

// One linear colour per biome slot.
float4 _SonomaBiomeColors[SONOMA_MAX_BIOMES];
// The biomes' climate centres, four slots to an element. An unused slot is a million degrees away,
// so its weight is nothing and no slot has to be tested.
float4 _SonomaBiomeTemperature[SONOMA_MAX_BIOMES / 4];
float4 _SonomaBiomeMoisture[SONOMA_MAX_BIOMES / 4];
// (biome count, sharpness, 1 / TemperatureScale, 1 / MoistureScale). A count of 0, what an unset
// global reads as, is no biomes.
float4 _SonomaBiomeParams;

bool SonomaHasBiomes() { return _SonomaBiomeParams.x > 0.5; }

// (temperature in degrees C, moisture) from the vertex's four UNorm8 bytes, each value's high byte
// first (Biomes.PackClimate). In the vertex shader, before anything interpolates: a high and a low
// byte do not interpolate apart.
float2 SonomaUnpackClimate(float4 bytes)
{
    float2 v = (bytes.xz * 256.0 + bytes.yw) * (255.0 / 65535.0);
    return float2(SONOMA_CLIMATE_MIN + SONOMA_CLIMATE_SPAN * v.x, v.y);
}

// Weights of slots 0..3 and 4..7, summing to one.
void SonomaBiomeWeights(float2 climate, out float4 low, out float4 high)
{
    float4 dt0 = (climate.x - _SonomaBiomeTemperature[0]) * _SonomaBiomeParams.z;
    float4 dt1 = (climate.x - _SonomaBiomeTemperature[1]) * _SonomaBiomeParams.z;
    float4 dm0 = (climate.y - _SonomaBiomeMoisture[0])    * _SonomaBiomeParams.w;
    float4 dm1 = (climate.y - _SonomaBiomeMoisture[1])    * _SonomaBiomeParams.w;
    float4 d0  = dt0 * dt0 + dm0 * dm0 + SONOMA_BIOME_FLOOR;
    float4 d1  = dt1 * dt1 + dm1 * dm1 + SONOMA_BIOME_FLOOR;

    float4 near4   = min(d0, d1);
    float2 near2   = min(near4.xy, near4.zw);
    float  nearest = min(near2.x, near2.y);

    low  = pow(nearest / d0, _SonomaBiomeParams.y);
    high = pow(nearest / d1, _SonomaBiomeParams.y);
    float sum = dot(low, 1.0) + dot(high, 1.0);
    low  /= sum;
    high /= sum;
}

// The biomes' colours blended by their weights at this climate.
float3 SonomaBiomeColor(float2 climate)
{
    float4 low, high;
    SonomaBiomeWeights(climate, low, high);
    return low.x  * _SonomaBiomeColors[0].rgb + low.y  * _SonomaBiomeColors[1].rgb
         + low.z  * _SonomaBiomeColors[2].rgb + low.w  * _SonomaBiomeColors[3].rgb
         + high.x * _SonomaBiomeColors[4].rgb + high.y * _SonomaBiomeColors[5].rgb
         + high.z * _SonomaBiomeColors[6].rgb + high.w * _SonomaBiomeColors[7].rgb;
}

#endif // SONOMA_BIOMES_INCLUDED
