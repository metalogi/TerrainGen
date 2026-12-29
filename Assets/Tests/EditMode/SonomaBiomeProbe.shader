// BiomeShaderTests' probe. Pass 0 draws SonomaBiomes.hlsl one pixel a case: the vertex's four climate
// bytes in, the biome weights or the blended colour out. Passes 1 and 2 time it over a whole target
// (TheClassifierIsCheap): 1 classifies per fragment as the terrain does, 2 blends eight weights it
// is given, the vertex layout C1 decided against. Test-only: nothing in the game references it.
Shader "Hidden/Sonoma/Biome Probe"
{
    HLSLINCLUDE
    #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
    #include "Assets/Shaders/SonomaBiomes.hlsl"

    #define SONOMA_PROBES 256
    float4 _ProbeBytes[SONOMA_PROBES];   // COLOR as the vertex fetch hands it over, 0..1

    struct Varyings
    {
        float4 positionCS : SV_POSITION;
        float2 climate    : TEXCOORD0;
        float4 low        : TEXCOORD1;
        float4 high       : TEXCOORD2;
    };

    // The whole climate plane across the target, and weights that vary across it.
    Varyings Vert(uint id : SV_VertexID)
    {
        Varyings o;
        o.positionCS = GetFullScreenTriangleVertexPosition(id);
        float2 uv    = GetFullScreenTriangleTexCoord(id);
        o.climate    = float2(lerp(-30.0, 35.0, uv.x), uv.y);
        o.low        = float4(uv.x, uv.y, 1.0 - uv.x, 0.3);
        o.high       = float4(1.0 - uv.y, 0.1, uv.x * 0.5, uv.y * 0.2);
        return o;
    }
    ENDHLSL

    SubShader
    {
        ZTest Always
        ZWrite Off
        Cull Off

        // 0: a case's four outputs side by side in one row, so nothing flips them: the weights of
        // slots 0..3 and 4..7, the colour, and the unpacked climate.
        Pass
        {
            HLSLPROGRAM
            #pragma vertex   Vert
            #pragma fragment Frag
            float4 Frag(Varyings i) : SV_Target
            {
                int    x = (int)i.positionCS.x, output = x & 3;
                float2 climate = SonomaUnpackClimate(_ProbeBytes[min(x >> 2, SONOMA_PROBES - 1)]);
                float4 low, high;
                SonomaBiomeWeights(climate, low, high);
                return output == 0 ? low : output == 1 ? high
                     : output == 2 ? float4(SonomaBiomeColor(climate), 1.0) : float4(climate, 0.0, 1.0);
            }
            ENDHLSL
        }

        Pass // 1
        {
            Blend One One
            HLSLPROGRAM
            #pragma vertex   Vert
            #pragma fragment Frag
            float4 Frag(Varyings i) : SV_Target { return float4(SonomaBiomeColor(i.climate) * 0.001, 1.0); }
            ENDHLSL
        }

        Pass // 2
        {
            Blend One One
            HLSLPROGRAM
            #pragma vertex   Vert
            #pragma fragment Frag
            float4 Frag(Varyings i) : SV_Target
            {
                float  sum = dot(i.low, 1.0) + dot(i.high, 1.0);
                float3 c = i.low.x  * _SonomaBiomeColors[0].rgb + i.low.y  * _SonomaBiomeColors[1].rgb
                         + i.low.z  * _SonomaBiomeColors[2].rgb + i.low.w  * _SonomaBiomeColors[3].rgb
                         + i.high.x * _SonomaBiomeColors[4].rgb + i.high.y * _SonomaBiomeColors[5].rgb
                         + i.high.z * _SonomaBiomeColors[6].rgb + i.high.w * _SonomaBiomeColors[7].rgb;
                return float4(c / sum * 0.001, 1.0);
            }
            ENDHLSL
        }
    }
    Fallback Off
}
