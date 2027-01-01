// Grass and undergrowth (Docs/M7_Content_Plan.md, M7g). TerrainGrass draws every level of both with one indirect call,
// from what SonomaGrassPlace.compute stood this frame.
//
// One pass. It receives shadows and casts none. It is opaque and writes depth, but is drawn after the opaque things and
// the occlusion, and before the sea: the occlusion drew every blade a black outline and took near half the light of
// the near grass, and blades have their own darkness towards the root.
//
// A tuft's blades are lit as the ground under them, turned a little by each blade's own side, and get darker to the
// root. Past where a blade would be thinner than a pixel and a half they grow wider and fewer (SonomaGrassKeep), and at the
// end of the reach each tuft shrinks to nothing at its own distance.
Shader "Sonoma/Grass"
{
    Properties
    {
        _Bend ("How far the light turns with a blade's side", Range(0, 1)) = 0.35
    }

    SubShader
    {
        Tags { "RenderType" = "Opaque" "RenderPipeline" = "UniversalPipeline" "Queue" = "Transparent-400" "IgnoreProjector" = "True" }

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }
            Cull Off

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex   Vert
            #pragma fragment Frag

            // The pipeline's two; nothing in the Transparent queue takes screen-space ones.
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH

            #define _SONOMA_SKY 1
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #define UNITY_INDIRECT_DRAW_ARGS IndirectDrawIndexedArgs
            #include "UnityIndirect.cginc"

            CBUFFER_START(UnityPerMaterial)
                float _Bend;
            CBUFFER_END

            #include "SonomaCommon.hlsl"
            #include "SonomaSky.hlsl"
            #include "SonomaBiomes.hlsl"
            #include "SonomaGround.hlsl"
            #include "SonomaForest.hlsl"
            #include "SonomaGrass.hlsl"
            #include "SonomaGrassTuft.hlsl"
            #include "SonomaWind.hlsl"

            StructuredBuffer<GrassTuft> _GrassTufts;

            struct Attributes
            {
                float3 spine    : POSITION;     // the middle of its blade there, metres about the tuft's foot
                float3 side     : NORMAL;       // the way the blade faces
                float2 blade    : TEXCOORD0;    // how far up it, and which
                float3 edge     : TEXCOORD1;    // from the middle to here
                uint   instance : SV_InstanceID;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                half4  sun        : TEXCOORD1;  // what the shadow map may take away, and the forest's own shade
                half3  rest       : TEXCOORD2;  // the ambient, and the haze's own light
            };

            Varyings Vert(Attributes i)
            {
                InitIndirectDrawArgs(0);
                GrassTuft t = _GrassTufts[GetIndirectInstanceID_Base(i.instance)];
                float2 size = UnpackTwo(t.size), share = UnpackTwo(t.share);
                float  turn = (t.turnOwn & 0xFFFFu) * (6.2831853 / 65536.0), own = (t.turnOwn >> 16) / 65535.0;
                float  wide = SonomaGrassKeep(share.x, (i.blade.y + own) / SONOMA_GRASS_BLADES) / SonomaGrassKept(share.x);

                Varyings o = (Varyings)0;
                if (wide <= 0.0) { o.positionCS = float4(2, 2, 2, 1); return o; }

                float3 up = GrassUnpackNormal(t.up);
                float3 east = normalize(cross(abs(up.y) < 0.9 ? float3(0, 1, 0) : float3(1, 0, 0), up)), other = cross(east, up);
                float3 x = east * cos(turn) + other * sin(turn), z = cross(x, up);
                float3 p = size.x * (i.spine * size.y + i.edge * wide);
                float3 n = x * i.side.x + up * i.side.y + z * i.side.z;
                o.positionWS = t.at + x * p.x + up * p.y + z * p.z;
                bool  under = UnpackTwo(t.light4).y > 0.5;
                float light = 1.0;
                [branch] if (SonomaWindyGrass())
                {
                    float  gust = SonomaGust(t.at);
                    float3 v = x * p.x + up * p.y + z * p.z;
                    SonomaBend(SonomaGrassLean(gust, up, own, under) / (size.x * size.y * (under ? SONOMA_UNDER_TALL : SONOMA_GRASS_TALL)), up, v, n);
                    o.positionWS = t.at + v;
                    // Not at the root, which is in the others' shade, and less as the tuft goes at the end of the reach.
                    light = 1.0 + _SonomaWindGrass.w * gust * i.blade.x * size.y;
                }
                o.positionCS = TransformWorldToHClip(o.positionWS);

                float2 l0 = UnpackTwo(t.light0), l1 = UnpackTwo(t.light1), l2 = UnpackTwo(t.light2), l3 = UnpackTwo(t.light3), l4 = UnpackTwo(t.light4);
                Light  ml      = GetMainLight();
                float3 toLight = SonomaLightDirection(t.at + _SonomaWorldOrigin, ml.direction);
                float  tone    = lerp(under ? _SonomaGrassTone.y : _SonomaGrassTone.x, 1.0, i.blade.x) * light;
                float  facing  = max(saturate(dot(GrassUnpackNormal(t.ground), toLight)) + _Bend * dot(n, toLight) * 0.5, 0.0);
                o.sun  = half4(ml.color * float3(l0, l1.x) * (tone * facing), share.y);
                o.rest = ml.color * (float3(l1.y, l2) * tone + float3(l3, l4.x));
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
                return half4(i.sun.rgb * SonomaForestShadow(ml.shadowAttenuation, i.positionWS, i.sun.a) + i.rest, 1);
            }
            ENDHLSL
        }
    }

    FallBack "Hidden/Universal Render Pipeline/FallbackError"
}
