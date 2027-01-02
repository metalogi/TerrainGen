// The picture as an eye sees it in the dark (NightVisionFeature): what is too dim for the cones is seen by
// the rods alone, which have no colour, hardly see red, and see blue-green best (the Purkinje shift).
Shader "Hidden/Sonoma/NightVision"
{
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }
        ZTest Always ZWrite Off Cull Off Blend Off

        Pass
        {
            Name "NightVision"

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.core/Runtime/Utilities/Blit.hlsl"

            float4 _NightVision;      // (the effect's share; log2 of the dark end; 1 / the range in stops)
            float4 _NightVisionTint;  // luminance 1

            // What the rods make of linear sRGB, scaled so that grey keeps its brightness: Larson's fit,
            // Y (1.33 (1 + (Y + Z) / X) - 1.68), of each primary.
            static const float3 Rods = float3(0.033, 0.765, 0.202);

            float4 Frag(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                float4 c = SAMPLE_TEXTURE2D_X_LOD(_BlitTexture, sampler_PointClamp, input.texcoord, 0);
                float3 rgb    = max(c.rgb, 0.0);
                float  bright = dot(rgb, float3(0.2126, 0.7152, 0.0722));
                float  cones  = smoothstep(0.0, 1.0, (log2(max(bright, 1e-6)) - _NightVision.y) * _NightVision.z);
                float3 rods   = dot(rgb, Rods) * _NightVisionTint.rgb;
                return float4(lerp(rgb, rods, _NightVision.x * (1.0 - cones)), c.a);
            }
            ENDHLSL
        }
    }
}
