// The atmosphere skybox (Docs/Atmosphere_Plan.md, A5): every scene's sky, drawn from the scattering
// model the terrain and sea will be lit and hazed by, set as each scene's RenderSettings skybox
// (AtmosphereSkybox.mat). It has no properties of its own; everything comes from TerrainRoot's and
// AtmosphereLuts' pushes, so one material serves every world.
//
// Each pixel is SonomaSkyView (SonomaSky.hlsl) from the camera along the view ray: the air's
// in-scatter along the part of the ray inside the air, from inside it or from space, the night sky,
// and the sun's disc and glow, or, where the ray meets the base surface, the fallback ground. That
// happens only where no terrain was drawn: past the far plane, or before chunks arrive. Above the air
// nothing scatters, so space is black and the air is a lit limb about the world. The colour is per
// unit of the main light's, so the light's colour and intensity stay the scene's tuning.
//
// The camera is taken absolute, _WorldSpaceCameraPos + _SonomaWorldOrigin, so the sky holds through a
// rebase: WorldOriginSystem.ShiftOrigin re-pushes the origin in the frame it moves the camera. Per
// camera, so the Scene view's sky follows the Scene view's camera. TerrainRoot pushes the globals
// every frame and from its OnValidate in edit mode, so the Scene view has a sky before play.
//
// No lens flare and no stars.
Shader "Sonoma/Atmosphere Skybox"
{
    Properties { }

    SubShader
    {
        Tags { "Queue" = "Background" "RenderType" = "Background" "PreviewType" = "Skybox"
               "RenderPipeline" = "UniversalPipeline" }
        Cull Off
        ZWrite Off

        Pass
        {
            Name "Skybox"

            HLSLPROGRAM
            #pragma vertex   Vert
            #pragma fragment Frag

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #include "SonomaCommon.hlsl"
            // Always on here: the skybox is the sky path's.
            #define _SONOMA_SKY
            #include "SonomaSky.hlsl"

            struct Attributes
            {
                float4 positionOS : POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 dirWS      : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            // The skybox mesh is centred on the camera, so its object-space vertex is the view
            // direction, turned into world space.
            Varyings Vert(Attributes input)
            {
                Varyings output;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
                output.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                // At the far plane exactly, whatever the planes are. The mesh's own depth is off by a rounding,
                // which at a far plane 1e6 times the near one covers the last third of the land in range.
                output.positionCS.z = UNITY_RAW_FAR_CLIP_VALUE * output.positionCS.w;
                output.dirWS      = mul((float3x3)UNITY_MATRIX_M, input.positionOS.xyz);
                return output;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                float3 dir = normalize(input.dirWS);
                float3 eye = _WorldSpaceCameraPos + _SonomaWorldOrigin;
                Light  ml  = GetMainLight();
                float3 sky = SonomaSkyView(eye, dir, ml.direction) * ml.color;
                return half4(sky, 1.0);
            }
            ENDHLSL
        }
    }
    Fallback Off
}
