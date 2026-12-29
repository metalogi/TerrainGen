// GroundTextureTests' probe: SonomaGround.hlsl over a flat patch of ground, one output a pass. The patch
// is _ProbeAt + uv.x _ProbeAcross + uv.y _ProbeUp in render space, seen from _WorldSpaceCameraPos, which
// the test sets. Test-only: nothing in the game references it.
Shader "Hidden/Sonoma/Ground Probe"
{
    HLSLINCLUDE
    #pragma target 3.5
    #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
    #include "Assets/Shaders/SonomaCommon.hlsl"
    #include "Assets/Shaders/SonomaBiomes.hlsl"
    #include "Assets/Shaders/SonomaGround.hlsl"

    float4 _ProbeAt, _ProbeAcross, _ProbeUp;
    float4 _ProbeNormal;
    float4 _ProbeClimate;     // (temperature, moisture, beach, cliff)
    float4 _ProbeCliffColor;
    float4 _ProbeWet;         // (wetness, 0, 0, 0)
    float4 _ProbeLight, _ProbeEye;   // directions from the ground, for the shine

    struct Varyings
    {
        float4 positionCS : SV_POSITION;
        float3 positionWS : TEXCOORD0;
    };

    Varyings Vert(uint id : SV_VertexID)
    {
        Varyings o;
        o.positionCS = GetFullScreenTriangleVertexPosition(id);
        float2 uv    = GetFullScreenTriangleTexCoord(id);
        o.positionWS = _ProbeAt.xyz + uv.x * _ProbeAcross.xyz + uv.y * _ProbeUp.xyz;
        return o;
    }

    float3 Flat()
    {
        float3 c = lerp(SonomaBiomeColor(_ProbeClimate.xy), _SonomaGroundBeach.rgb, _ProbeClimate.z);
        return lerp(c, _ProbeCliffColor.rgb, _ProbeClimate.w);
    }

    SonomaGround At(Varyings i)
    {
        return SonomaGroundAt(Flat(), _ProbeCliffColor.rgb, _ProbeClimate.w, _ProbeClimate.z, _ProbeClimate.xy, _ProbeWet.x,
                              i.positionWS, normalize(_ProbeNormal.xyz));
    }
    ENDHLSL

    SubShader
    {
        ZTest Always
        ZWrite Off
        Cull Off

        Pass // 0: the albedo
        {
            HLSLPROGRAM
            #pragma vertex   Vert
            #pragma fragment Frag
            float4 Frag(Varyings i) : SV_Target { return float4(At(i).albedo, 1.0); }
            ENDHLSL
        }

        Pass // 1: the flat colour it varies
        {
            HLSLPROGRAM
            #pragma vertex   Vert
            #pragma fragment Frag
            float4 Frag(Varyings i) : SV_Target { return float4(Flat(), 1.0); }
            ENDHLSL
        }

        Pass // 2: the normal, and the occlusion
        {
            HLSLPROGRAM
            #pragma vertex   Vert
            #pragma fragment Frag
            float4 Frag(Varyings i) : SV_Target { SonomaGround g = At(i); return float4(g.normal, g.occlusion); }
            ENDHLSL
        }

        Pass // 3: the axes a normal is projected along; the patch's position is the normal
        {
            HLSLPROGRAM
            #pragma vertex   Vert
            #pragma fragment Frag
            float4 Frag(Varyings i) : SV_Target
            {
                int first, second;
                float2 w;
                SonomaProjection(normalize(i.positionWS), first, second, w);
                float3 axis = float3(0, 1, 2);
                return float4(w.x * (axis == first) + w.y * (axis == second), 1.0);
            }
            ENDHLSL
        }

        Pass // 4: what the shine adds under _ProbeLight, the light on the ground, and a fully rough one's shine
        {
            HLSLPROGRAM
            #pragma vertex   Vert
            #pragma fragment Frag
            float4 Frag(Varyings i) : SV_Target
            {
                SonomaGround g = At(i);
                float light = saturate(dot(g.normal, _ProbeLight.xyz));
                return float4(light * SonomaGroundShine(g.normal, _ProbeLight.xyz, _ProbeEye.xyz, g.roughness), light,
                              SonomaGroundShine(g.normal, _ProbeLight.xyz, _ProbeEye.xyz, 1.0), 1.0);
            }
            ENDHLSL
        }
    }
    Fallback Off
}
