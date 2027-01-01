// SonomaWind.hlsl's own answers, for WindTests: pixel (5 k + o) is probe k's gust with the way it blows there, the lean of a
// tuft's tip, a blade's point and its facing once bent, and how far a tree is moved.
Shader "Hidden/Sonoma/WindProbe"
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
            #include "Assets/Shaders/SonomaWind.hlsl"

            float4 _ProbeP[256];        // a foot in render space, and a number of its own
            float4 _ProbeU[256];        // the up there, and a size
            float4 _ProbeV[256];        // a point about the foot, and its height up a tree
            float4 _ProbeN[256];        // the way a blade faces, and the camera's distance

            float4 Vert(uint id : SV_VertexID) : SV_POSITION { return float4(id == 1 ? 3 : -1, id == 2 ? 3 : -1, 0.5, 1); }

            float4 Frag(float4 at : SV_POSITION) : SV_Target
            {
                uint x = (uint)at.x, k = x / 5u, o = x % 5u;
                float4 p = _ProbeP[k], u = _ProbeU[k], v = _ProbeV[k], n = _ProbeN[k];
                float  gust = SonomaGust(p.xyz);
                if (o == 0u) return float4(gust, SonomaWindAlong(u.xyz));
                float3 lean = SonomaGrassLean(gust, u.xyz, p.w, false);
                if (o == 1u) return float4(lean, SonomaWindyGrass() ? 1 : 0);
                if (o == 4u) return float4(SonomaTreeLean(p.xyz, u.xyz, p.w, n.w, v.w, v.xyz, u.w), SonomaWindyTrees() ? 1 : 0);
                float3 bentAt = v.xyz, bentTo = n.xyz;
                SonomaBend(lean / (u.w * SONOMA_GRASS_TALL), u.xyz, bentAt, bentTo);
                return o == 2u ? float4(bentAt, SONOMA_GRASS_TALL) : float4(bentTo, SONOMA_UNDER_TALL);
            }
            ENDHLSL
        }
    }
}
