// SonomaGrass.hlsl's own answers, for GrassShaderTests: pixel (6 k + o) is probe k's tufts and table densities, its
// grass and undergrowth and their sizes, what is seen of them and the soil. The probes' climate, cover and slope are
// _ProbeA (temperature, moisture, forest, wetness) and _ProbeB (elevation, cosine, sine, a distance's band and own).
Shader "Hidden/Sonoma/GrassProbe"
{
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }
        Pass
        {
            ZTest Always ZWrite Off Cull Off
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #define _SONOMA_SKY
            #include "Assets/Shaders/SonomaCommon.hlsl"
            #include "Assets/Shaders/SonomaSky.hlsl"
            #include "Assets/Shaders/SonomaBiomes.hlsl"
            #include "Assets/Shaders/SonomaGround.hlsl"
            #include "Assets/Shaders/SonomaForest.hlsl"
            #include "Assets/Shaders/SonomaGrass.hlsl"

            float4 _ProbeA[128], _ProbeB[128], _ProbeC[128];     // C: the ground's colour, and a share of blades

            float4 Vert(uint id : SV_VertexID) : SV_POSITION { return float4(id == 1 ? 3 : -1, id == 2 ? 3 : -1, 0.5, 1); }

            float4 Frag(float4 at : SV_POSITION) : SV_Target
            {
                uint x = (uint)at.x, k = x / 6u, o = x % 6u;
                float4 a = _ProbeA[k], b = _ProbeB[k], c = _ProbeC[k];
                SonomaMeadow m = SonomaMeadowAt(a.xy, a.z, a.w, b.x, b.y);
                if (o == 0u) return float4(m.tufts, m.density);
                if (o == 1u) return float4(m.grass, m.size.x);
                if (o == 2u) return float4(m.under, m.size.y);
                if (o == 3u) return SonomaMeadowSeen(m, b.z, 1.0);
                if (o == 4u) return float4(SonomaMeadowSoil(m, c.rgb), 0);
                return float4(SonomaGrassStanding(a.w, b.w), SonomaGrassLeft(b.w), SonomaGrassKeep(c.a, a.w), SonomaGrassKept(c.a));
            }
            ENDHLSL
        }
    }
}
