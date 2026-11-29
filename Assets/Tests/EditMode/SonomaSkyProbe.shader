// The render check's probe (AtmosphereSkyTests.TheSkyboxDrawsTheModel): one pixel per ray, each
// SonomaSkyView, the function the skybox draws, from the eye along the direction with the sun given
// for that pixel. Drawn as one full-screen triangle into a one-row float target, so a pixel's index is
// its x and nothing flips it. Test-only: nothing in the game references it.
Shader "Hidden/Sonoma/Sky Probe"
{
    SubShader
    {
        Pass
        {
            ZTest Always
            ZWrite Off
            Cull Off

            HLSLPROGRAM
            #pragma vertex   Vert
            #pragma fragment Frag

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #include "Assets/Shaders/SonomaCommon.hlsl"
            #define _SONOMA_SKY
            #include "Assets/Shaders/SonomaSky.hlsl"

            #define SONOMA_PROBES 64
            float4 _ProbeEye[SONOMA_PROBES]; // xyz: the eye, absolute
            float4 _ProbeDir[SONOMA_PROBES]; // xyz: the unit view ray
            float4 _ProbeSun[SONOMA_PROBES]; // xyz: the unit direction to the sun

            float4 Vert(uint id : SV_VertexID) : SV_POSITION
            {
                return GetFullScreenTriangleVertexPosition(id);
            }

            float4 Frag(float4 positionCS : SV_POSITION) : SV_Target
            {
                int k = min((int)positionCS.x, SONOMA_PROBES - 1);
                return float4(SonomaSkyView(_ProbeEye[k].xyz, _ProbeDir[k].xyz, _ProbeSun[k].xyz), 1.0);
            }
            ENDHLSL
        }
    }
    Fallback Off
}
