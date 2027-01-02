// The forests' trees (Docs/M7_Content_Plan.md, M7e). TerrainForest draws every level of detail with one
// indirect call for the shadow map and one for the picture.
//
// Every pass places each tree through SonomaPlaceTree, on the ground its chunk draws, morphing with it. A
// tree that does not stand, or stands in a part of the chunk that something else draws, is put outside the
// view whole.
Shader "Sonoma/Forest"
{
    Properties
    {
        _Color ("Colour, times the tile's own and each biome's", Color) = (1, 1, 1, 1)
    }

    SubShader
    {
        Tags { "RenderType" = "Opaque" "RenderPipeline" = "UniversalPipeline" "Queue" = "Geometry" "IgnoreProjector" = "True" }

        HLSLINCLUDE
        #pragma target 4.5
        // Lit by the atmosphere always: every scene with forests has biomes, and so the sky.
        #define _SONOMA_SKY 1
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
        #define UNITY_INDIRECT_DRAW_ARGS IndirectDrawIndexedArgs
        #include "UnityIndirect.cginc"

        CBUFFER_START(UnityPerMaterial)
            float4 _Color;
        CBUFFER_END

        #include "SonomaCommon.hlsl"
        #include "SonomaSky.hlsl"
        #define SONOMA_FOREST_TREES 1
        #include "SonomaForest.hlsl"
        #include "SonomaWind.hlsl"

        struct Attributes
        {
            float3 positionOS : POSITION;       // about its tree's base
            float3 normalOS   : NORMAL;
            float4 color      : COLOR;
            float2 tree       : TEXCOORD0;      // its tree's number + 64 x its level, and its height up the tree
            // Foliage: the middle of its cushion about its tree's base, and 1. Bark: where it is in the picture, which way is up
            // it, packed, and minus how deep it is (ForestBark). 0 for neither.
            float4 cushion    : TEXCOORD1;
            uint   instance   : SV_InstanceID;
        };

        struct Stood
        {
            bool   stands;
            float3 positionWS, normalWS, up, tint, ground;
            float3 along;                       // which way is up the bark's picture
            float  density;
        };

        Stood Stand(Attributes i, uint finest = 0u)
        {
            InitIndirectDrawArgs(0);
            uint id = (uint)(i.tree.x + 0.5);
            SonomaTree t = SonomaPlaceTree(_ForestVisible[GetIndirectInstanceID_Base(i.instance)], id & 63u, id >> 6, finest);
            Stood o;
            o.stands     = t.stands;
            o.up         = t.up;
            o.tint       = t.tint;
            o.ground     = t.ground;
            o.density    = t.density;
            // Close up a cushion draws in to nothing as its needles grow (SonomaNeedles.shader).
            [branch] if (t.stands && i.cushion.w > 0.0 && _ForestNeedleFade.y > 0.0)
                i.positionOS = lerp(i.positionOS, i.cushion.xyz, SonomaNeedlesThere(t.at + (t.x * i.cushion.x + t.z * i.cushion.z + t.up * i.cushion.y) * t.size));
            o.positionWS = t.at + ((t.x * i.positionOS.x + t.z * i.positionOS.z) * t.wide + t.up * i.positionOS.y) * t.size;
            // Here, so that every pass leans a tree alike and its shadow goes with it.
            [branch] if (t.stands && SonomaWindyTrees())
                o.positionWS += SonomaTreeLean(t.at, t.up, t.own, t.away, i.tree.y, i.positionOS, t.size);
            o.along      = 0.0;
            [branch] if (i.cushion.w < 0.0)
            {
                float3 a = SonomaBarkAxis(i.cushion.z);
                o.along  = t.x * a.x + t.z * a.z + t.up * a.y;
            }
            o.normalWS   = normalize(t.x * i.normalOS.x + t.z * i.normalOS.z + t.up * (i.normalOS.y * t.wide));
            return o;
        }

        float4 Clip(Stood s, float3 at) { return s.stands ? TransformWorldToHClip(at) : float4(2, 2, 2, 1); }
        ENDHLSL

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }

            HLSLPROGRAM
            #pragma vertex   Vert
            #pragma fragment Frag

            // As the terrain's; see SonomaTerrainTriplanar.
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH

            // Lit at the vertices, haze included: the tile is flat shaded, so a face's share a normal, and
            // the haze marches six steps, too dear for a forest's overdraw.
            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                half3  sun        : TEXCOORD1;      // what the shadow map may take away
                half3  rest       : TEXCOORD2;      // the ambient, and the haze's own light
                // For the forest's own shade, where there is no shadow map: the density, the height up the tree, the
                // sun's sine and how much of the shade is seen. The one part taken at the fragment: a crown has a vertex at its foot and one at
                // its top, and the shade is no straight line between them.
                float4 shade      : TEXCOORD3;
                // Bark alone: where it is in its picture and how much of it shows, 0 for foliage, and the sun as the bark's
                // surface has it. Its sun above is then as if it faced it squarely.
                float3 bark       : TEXCOORD4;
                half3  barkSun    : TEXCOORD5;
            };

            Varyings Vert(Attributes i)
            {
                Varyings o = (Varyings)0;
                Stood s = Stand(i);
                o.positionCS = Clip(s, s.positionWS);
                if (!s.stands) return o;
                o.positionWS = s.positionWS;

                Light  ml     = GetMainLight();
                float3 at     = s.positionWS + _SonomaWorldOrigin;
                float3 albedo = i.color.rgb * s.tint * _Color.rgb;
                float3 ray    = s.positionWS - _WorldSpaceCameraPos;
                float  dist   = length(ray);
                float3 T;
                float3 air = SonomaInScatter(_WorldSpaceCameraPos + _SonomaWorldOrigin, ray / max(dist, 1e-6), ml.direction,
                                             dist, SONOMA_FRAGMENT_STEPS, T);
                float3 toLight = SonomaLightDirection(at, ml.direction);
                float  facing  = saturate(dot(s.normalWS, toLight));
                float  barked  = -i.cushion.w * saturate((_ForestBarkFade.x - dist) * _ForestBarkFade.y);
                [branch] if (barked > 0.0)
                {
                    o.bark    = float3(i.cushion.xy, barked);
                    o.barkSun = half3(dot(cross(s.normalWS, s.along), toLight), dot(s.along, toLight), dot(s.normalWS, toLight));
                    facing    = 1.0;
                }
                o.shade = float4(s.density, i.tree.y, SonomaCanopySine(toLight, s.up, s.ground), SonomaForestShadeSeen(-ray / max(dist, 1e-6), toLight));
                o.sun  = albedo * ml.color * SonomaSunLight(at, s.up, ml.direction) * T * facing;
                o.rest = albedo * ml.color * SonomaAmbient(s.normalWS, s.up, at, ml.direction) * T
                       + (air + (1.0 - T) * _SonomaAirNight.rgb) * ml.color;
                return o;
            }

            half4 Frag(Varyings i) : SV_Target
            {
                #if defined(MAIN_LIGHT_CALCULATE_SHADOWS)
                    float4 shadowCoord = TransformWorldToShadowCoord(i.positionWS);
                #else
                    float4 shadowCoord = float4(0, 0, 0, 0);
                #endif
                Light ml = GetMainLight(shadowCoord, i.positionWS, half4(1, 1, 1, 1));
                float sunlit = SonomaHasForest() ? SonomaForestTreeSun(i.shade.x, i.shade.w, saturate(i.shade.y), i.shade.z) : 1.0;
                float2 across = ddx(i.bark.xy), upward = ddy(i.bark.xy);
                [branch] if (i.bark.z > 0.0)
                {
                    half3 b = SAMPLE_TEXTURE2D_GRAD(_ForestBark, sampler_ForestBark, i.bark.xy, across, upward).rgb;
                    half2 slope = (b.rg * 2.0 - 1.0) * (SONOMA_BARK_STEEPEST * _ForestBarkFade.z * i.bark.z);
                    half  light = 2.0 * b.b;
                    half3 n     = normalize(half3(-slope, 1.0));
                    // Down in the furrows it is redder, and its plates are weathered grey.
                    half3 share = lerp(1.0, light * lerp(half3(1.25, 0.95, 0.75), half3(0.96, 1.0, 1.05), saturate(light)), i.bark.z);
                    i.sun  *= share * saturate(dot(n, i.barkSun));
                    i.rest *= share * (1.0 + 0.5 * n.y);          // the sky is mostly up the stem
                }
                return half4(i.sun * SonomaForestSoften(SonomaForestShadow(ml.shadowAttenuation, i.positionWS, sunlit)) + i.rest, 1);
            }
            ENDHLSL
        }

        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }
            ColorMask 0
            ZWrite On
            ZTest LEqual

            HLSLPROGRAM
            #pragma vertex   ShadowVert
            #pragma fragment ShadowFrag
            #pragma multi_compile_vertex _ _CASTING_PUNCTUAL_LIGHT_SHADOW

            float3 _LightDirection;
            float3 _LightPosition;

            float4 ShadowVert(Attributes i) : SV_POSITION
            {
                Stood s = Stand(i, (uint)(_ForestCastFrom + 0.5));
                #if _CASTING_PUNCTUAL_LIGHT_SHADOW
                    float3 lightDir = normalize(_LightPosition - s.positionWS);
                #else
                    float3 lightDir = _LightDirection;
                #endif
                float4 cs = Clip(s, ApplyShadowBias(s.positionWS, s.normalWS, lightDir));
                if (!s.stands) return cs;
                #if UNITY_REVERSED_Z
                    cs.z = min(cs.z, UNITY_NEAR_CLIP_VALUE);
                #else
                    cs.z = max(cs.z, UNITY_NEAR_CLIP_VALUE);
                #endif
                return cs;
            }
            half4 ShadowFrag() : SV_Target { return 0; }
            ENDHLSL
        }

        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode" = "DepthOnly" }
            ColorMask 0
            ZWrite On
            ZTest LEqual

            HLSLPROGRAM
            #pragma vertex   DepthVert
            #pragma fragment DepthFrag
            float4 DepthVert(Attributes i) : SV_POSITION { Stood s = Stand(i); return Clip(s, s.positionWS); }
            half4 DepthFrag() : SV_Target { return 0; }
            ENDHLSL
        }

        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode" = "DepthNormals" }
            ZWrite On
            ZTest LEqual

            HLSLPROGRAM
            #pragma vertex   DNVert
            #pragma fragment DNFrag
            struct DNVar { float4 positionCS : SV_POSITION; float3 normalWS : TEXCOORD0; };
            DNVar DNVert(Attributes i)
            {
                DNVar o;
                Stood s = Stand(i);
                o.positionCS = Clip(s, s.positionWS);
                o.normalWS   = s.normalWS;
                return o;
            }
            half4 DNFrag(DNVar i) : SV_Target { return half4(normalize(i.normalWS) * 0.5 + 0.5, 1); }
            ENDHLSL
        }
    }

    FallBack "Hidden/Universal Render Pipeline/FallbackError"
}
