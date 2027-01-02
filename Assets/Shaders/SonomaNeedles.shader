// White pines' needles close up (Docs/M7_Content_Plan.md, M7g). TerrainNeedles draws them with one indirect call: a bunch
// of cards (ForestNeedles.Bunch) on each cushion of foliage near the camera, each with a picture of a spray of needles.
//
// One pass. It receives shadows and casts none: the trees' own third level does that. Like the grass it is drawn after the
// opaque things and the occlusion, which would draw every needle a black outline, and before the sea. Its edges are the
// multisampling's (alpha to coverage), so it is opaque, writes depth and needs no order.
Shader "Sonoma/Needles"
{
    Properties
    {
        [NoScaleOffset] _MainTex ("Sprays: colour times 0.5, and where there are needles", 2D) = "gray" {}
        _Color  ("Colour, times the cushions' own", Color) = (1, 1, 1, 1)
        _Root   ("How light a spray is at its root", Range(0, 1)) = 0.5
        _Tip    ("And at its tip", Range(0, 2)) = 1.15
        _Glow   ("How much light comes through from behind", Range(0, 1)) = 0.25
    }

    SubShader
    {
        Tags { "RenderType" = "TransparentCutout" "RenderPipeline" = "UniversalPipeline" "Queue" = "Transparent-410" "IgnoreProjector" = "True" }

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }
            Cull Off
            AlphaToMask On

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex   Vert
            #pragma fragment Frag

            // As the grass's: nothing in the Transparent queue takes screen-space shadows.
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH

            #define _SONOMA_SKY 1
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #define UNITY_INDIRECT_DRAW_ARGS IndirectDrawIndexedArgs
            #include "UnityIndirect.cginc"

            CBUFFER_START(UnityPerMaterial)
                float4 _Color;
                float  _Root, _Tip, _Glow;
            CBUFFER_END
            TEXTURE2D(_MainTex);
            SAMPLER(sampler_MainTex);

            #include "SonomaCommon.hlsl"
            #include "SonomaSky.hlsl"
            #define SONOMA_FOREST_TREES 1
            #include "SonomaForest.hlsl"
            #include "SonomaWind.hlsl"

            struct ForestTuft           // in C# too
            {
                float3 at;              // about its tree's base
                float  radius;
                uint   up, fore;
                uint   look;            // the square root of its colour, 8 bits each, and its tree
                uint   tall;            // how thick it is along its up, and how far up its tree, half floats
            };
            StructuredBuffer<ForestTuft> _ForestTufts;
            StructuredBuffer<uint>       _ForestNeedles;    // tile 16 bits, cushion 16

            #define SONOMA_NEEDLE_STEPS 16                  // ForestNeedles.WideSteps
            float _ForestNeedleWide[SONOMA_NEEDLE_STEPS];   // by how far off, how much wider the cards that are left are

            float3 Unpack(uint v) { return normalize(float3(v & 1023u, (v >> 10) & 1023u, (v >> 20) & 1023u) / 1023.0 * 2.0 - 1.0); }

            struct Attributes
            {
                float3 along    : POSITION;     // from its card's root, about a cushion of radius 1
                float3 normal   : NORMAL;
                float4 picture  : TEXCOORD0;    // where in the picture, how far along the card, how light the card is
                float3 root     : TEXCOORD1;
                float2 going    : TEXCOORD2;    // how far off its card is gone, and over how far before that, as shares of the reach
                uint   instance : SV_InstanceID;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                half3  sun        : TEXCOORD1;  // as SonomaForest.shader's
                half3  rest       : TEXCOORD2;
                half3  air        : TEXCOORD5;  // the haze's own light, which no needle darkens
                float4 shade      : TEXCOORD3;
                float2 uv         : TEXCOORD4;
            };

            Varyings Vert(Attributes i)
            {
                InitIndirectDrawArgs(0);
                uint       entry = _ForestNeedles[GetIndirectInstanceID_Base(i.instance)];
                ForestTuft f     = _ForestTufts[entry >> 16];
                SonomaTree t     = SonomaPlaceTree(0xFFFF0000u | (entry & 0xFFFFu), f.look >> 24, SONOMA_ANY_LEVEL);
                float3     foot  = t.at + (t.x * f.at.x + t.z * f.at.z + t.up * f.at.y) * t.size;
                float      there = SonomaNeedlesThere(foot), away = distance(foot, _SonomaForestEye.xyz) / max(_ForestNeedleFade.x, 1e-3);
                float      size  = saturate((i.going.x - away) / i.going.y) * there;

                Varyings o = (Varyings)0;
                if (!t.stands || size <= 0.0) { o.positionCS = float4(2, 2, 2, 1); return o; }
                float step = saturate(away) * (SONOMA_NEEDLE_STEPS - 1.0);
                uint  from = min((uint)step, SONOMA_NEEDLE_STEPS - 2u);
                size *= lerp(_ForestNeedleWide[from], _ForestNeedleWide[from + 1u], step - from);

                // About the tree's base, as the cushions' own corners are, so that the wind has both alike.
                float3 up = Unpack(f.up), fore = Unpack(f.fore), side = cross(fore, up);
                float3 card = i.root * float3(1.0, max(f16tof32(f.tall) / f.radius, 0.5), 1.0) + i.along * size;
                float3 p = f.at + (fore * card.x + up * card.y + side * card.z) * f.radius;
                float3 n = fore * i.normal.x + up * i.normal.y + side * i.normal.z;
                // A little as the crown faces there, which the cushions' normals have too.
                float2 off = f.at.xz;
                n += float3(off.x, 0.0, off.y) * (0.5 / max(length(off), 0.8)) + float3(0.0, 0.3, 0.0);
                float height = f16tof32(f.tall >> 16);
                o.positionWS = t.at + (t.x * p.x + t.z * p.z + t.up * p.y) * t.size;
                [branch] if (SonomaWindyTrees()) o.positionWS += SonomaTreeLean(t.at, t.up, t.own, t.away, height, p, t.size);
                o.positionCS = TransformWorldToHClip(o.positionWS);
                o.uv = i.picture.xy;

                float3 normalWS = normalize(t.x * n.x + t.z * n.z + t.up * n.y);
                Light  ml      = GetMainLight();
                float3 at      = o.positionWS + _SonomaWorldOrigin;
                float3 look    = float3(f.look & 255u, (f.look >> 8) & 255u, (f.look >> 16) & 255u) / 255.0;
                float3 albedo  = look * look * t.tint * _Color.rgb * (lerp(_Root, _Tip, i.picture.z) * i.picture.w);
                float3 ray     = o.positionWS - _WorldSpaceCameraPos;
                float  dist    = length(ray);
                float3 T;
                float3 air     = SonomaInScatter(_WorldSpaceCameraPos + _SonomaWorldOrigin, ray / max(dist, 1e-6), ml.direction, dist, 2, T);
                float3 toLight = SonomaLightDirection(at, ml.direction);
                float  facing  = dot(normalWS, toLight);
                facing = saturate(facing) + _Glow * saturate(dot(ray / max(dist, 1e-6), toLight)) * saturate(0.6 - facing);
                o.shade = float4(t.density, height, SonomaCanopySine(toLight, t.up, t.ground), SonomaForestShadeSeen(-ray / max(dist, 1e-6), toLight));
                o.sun   = albedo * ml.color * SonomaSunLight(at, t.up, ml.direction) * T * facing;
                o.rest  = albedo * ml.color * SonomaAmbient(normalWS, t.up, at, ml.direction) * T;
                o.air   = (air + (1.0 - T) * _SonomaAirNight.rgb) * ml.color;
                return o;
            }

            half4 Frag(Varyings i) : SV_Target
            {
                half4 spray = SAMPLE_TEXTURE2D(_MainTex, sampler_MainTex, i.uv);
                // Coverage that goes from none to all over one pixel; without multisampling, a plain cut.
                half  there = saturate((spray.a - 0.5) / max(fwidth(spray.a), 0.001) + 0.5);
                clip(there - (_AlphaToMaskAvailable != 0.0 ? 0.05 : 0.5));
                #if defined(MAIN_LIGHT_CALCULATE_SHADOWS)
                    float4 shadowCoord = TransformWorldToShadowCoord(i.positionWS);
                #else
                    float4 shadowCoord = float4(0, 0, 0, 0);
                #endif
                Light ml = GetMainLight(shadowCoord, i.positionWS, half4(1, 1, 1, 1));
                float sunlit = SonomaForestTreeSun(i.shade.x, i.shade.w, i.shade.y, i.shade.z);
                half3 light  = i.sun * SonomaForestSoften(SonomaForestShadow(ml.shadowAttenuation, i.positionWS, sunlit)) + i.rest;
                return half4(light * (2.0 * spray.rgb) + i.air, there);
            }
            ENDHLSL
        }
    }

    FallBack "Hidden/Universal Render Pipeline/FallbackError"
}
