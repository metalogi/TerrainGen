// Draws where SonomaPlaceTree puts trees, for ForestJobTests: pixel (4 k + o) of a row is tree k's place and
// whether it stands at level _ProbeLevel, its first axis with its size, its other with its width, and its tint. Pass 1 draws the forest's
// light, for ForestLightTests: pixel (4 k + o) is probe k's table and sunlit share, its sine and its share of
// the far band, its forest by cover and climate, and nothing. Pass 2 draws the far ground's crowns: a row is
// one forest seen at one angle, a pixel one place in it.
Shader "Hidden/Sonoma/ForestProbe"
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
            #include "Assets/Shaders/SonomaCommon.hlsl"
            #define SONOMA_FOREST_TREES 1
            #include "Assets/Shaders/SonomaForest.hlsl"

            float _ProbeLevel;

            float4 Vert(uint id : SV_VertexID) : SV_POSITION { return float4(id == 1 ? 3 : -1, id == 2 ? 3 : -1, 0.5, 1); }

            float4 Frag(float4 at : SV_POSITION) : SV_Target
            {
                uint x = (uint)at.x, k = x / 4u, o = x % 4u;
                SonomaTree t = SonomaPlaceTree(_ForestVisible[k / 64u], k % 64u, (uint)(_ProbeLevel + 0.5));
                if (o == 0u) return float4(t.at, t.stands ? 1 : 0);
                if (o == 1u) return float4(t.x, t.size);
                if (o == 2u) return float4(t.z, t.wide);
                return float4(t.tint, 0);
            }
            ENDHLSL
        }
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
            #include "Assets/Shaders/SonomaForest.hlsl"

            float4 _ProbeA[128];        // density, sine, height, band
            float4 _ProbeB[128];        // cover, temperature, moisture, own
            float4 _ProbeDir[128], _ProbeUp[128], _ProbeGround[128];

            float4 Vert(uint id : SV_VertexID) : SV_POSITION { return float4(id == 1 ? 3 : -1, id == 2 ? 3 : -1, 0.5, 1); }

            float4 Frag(float4 at : SV_POSITION) : SV_Target
            {
                uint x = (uint)at.x, k = x / 4u, o = x % 4u;
                float4 a = _ProbeA[k], b = _ProbeB[k];
                if (o == 0u) return float4(SonomaCanopyLook(a.x, a.y).xy, SonomaForestSun(a.x, a.z, a.y), 0);
                if (o == 1u) return float4(SonomaCanopySine(_ProbeDir[k].xyz, _ProbeUp[k].xyz, _ProbeGround[k].xyz), SonomaForestLeft(a.w), SonomaForestStanding(b.w, a.w), 0);
                SonomaWood w = SonomaWoodAt(b.x, b.yz);
                return o == 2u ? float4(w.tint, w.density) : 0;
            }
            ENDHLSL
        }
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
            #include "Assets/Shaders/SonomaForest.hlsl"

            float4 _ProbeA[128];        // density, sine, a pixel's metres, 1 for the texture itself

            float4 Vert(uint id : SV_VertexID) : SV_POSITION { return float4(id == 1 ? 3 : -1, id == 2 ? 3 : -1, 0.5, 1); }

            float3 Hash(uint3 v)        // pcg3d
            {
                v = v * 1664525u + 1013904223u;
                v.x += v.y * v.z; v.y += v.z * v.x; v.z += v.x * v.y;
                v ^= v >> 16u;
                v.x += v.y * v.z; v.y += v.z * v.x; v.z += v.x * v.y;
                return float3(v >> 8u) / 16777216.0;
            }

            float4 Frag(float4 at : SV_POSITION) : SV_Target
            {
                uint3  i = uint3(at.x, at.y, 0u);
                float4 a = _ProbeA[i.y];
                float3 place = Hash(i) * 1024.0, turn = Hash(i + uint3(0u, 0u, 1u)) * 6.2831853;
                float3 up = normalize(Hash(i + uint3(0u, 0u, 2u)) - 0.5);
                float3 east = normalize(cross(abs(up.y) < 0.9 ? float3(0, 1, 0) : float3(1, 0, 0), up)), north = cross(up, east);
                if (a.w > 0.0)
                {
                    float level = max(log2(a.z * (64.0 / SONOMA_CROWN_PERIOD)), 0.0);
                    return float4(SonomaCrownRank(SonomaCrownSpace(place), level), SonomaCrownRank(SonomaCrownSpace(place + float3(1024.0, -1024.0, 2048.0)), level),
                                  SonomaCrownRank(SonomaCrownSpace(place + float3(20.0, 0.0, 0.0)), level), i.y);
                }
                float3 toEye   = up * a.y + (east * cos(turn.x) + north * sin(turn.x)) * sqrt(1.0 - a.y * a.y);
                float3 toLight = up * 0.6 + (east * cos(turn.y) + north * sin(turn.y)) * 0.8;
                return float4(SonomaForestCrowns(a.x, SonomaCanopyLook(a.x, a.y).xy, a.z, place, up, up, toEye, toLight), i.y);
            }
            ENDHLSL
        }
    }
}
