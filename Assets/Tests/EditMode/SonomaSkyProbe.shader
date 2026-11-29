// The render checks' probe (AtmosphereSkyTests.TheSkyboxDrawsTheModel and
// TheGroundAndSeaFollowTheModel): one pixel per case, each one of SonomaSky.hlsl's functions at the
// point, ray and sun given for that pixel. Drawn as one full-screen triangle into a one-row float target, so a pixel's index is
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
            float4 _ProbeEye[SONOMA_PROBES]; // xyz: the eye or the point, absolute; w: the function
            float4 _ProbeDir[SONOMA_PROBES]; // xyz: the unit ray, or the normal; w: the distance to the fragment
            float4 _ProbeSun[SONOMA_PROBES]; // xyz: the unit direction to the sun

            // The colour the aerial perspective's probes haze, AtmosphereSkyTests.HazedColour.
            #define SONOMA_PROBE_COLOUR float3(0.3, 0.2, 0.1)

            float4 Vert(uint id : SV_VertexID) : SV_POSITION
            {
                return GetFullScreenTriangleVertexPosition(id);
            }

            // w selects: 0 the skybox's SonomaSkyView, 1 SonomaAerialPerspectiveFrom, 2 SonomaSunLight,
            // 3 SonomaAmbient, 4 the sea's SonomaSkyLight. The up is the point's own.
            float4 Frag(float4 positionCS : SV_POSITION) : SV_Target
            {
                int    k   = min((int)positionCS.x, SONOMA_PROBES - 1);
                float3 p   = _ProbeEye[k].xyz, d = _ProbeDir[k].xyz, L = _ProbeSun[k].xyz;
                float  fn  = _ProbeEye[k].w;
                float3 up  = SonomaUp(p);
                float3 c;
                if      (fn < 0.5) c = SonomaSkyView(p, d, L);
                else if (fn < 1.5) c = SonomaAerialPerspectiveFrom(SONOMA_PROBE_COLOUR, p, d, _ProbeDir[k].w, L, 1.0);
                else if (fn < 2.5) c = SonomaSunLight(p, up, L);
                else if (fn < 3.5) c = SonomaAmbient(d, up, p, L);
                else               c = SonomaSkyLight(p, up, d, L);
                return float4(c, 1.0);
            }
            ENDHLSL
        }
    }
    Fallback Off
}
