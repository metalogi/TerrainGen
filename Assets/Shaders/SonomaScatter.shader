// What lies on the terrain: rocks (Docs/M7_Content_Plan.md, M7d). TerrainScatter draws every layer,
// variant and level of detail with one indirect call for those that cast shadows and one for the rest.
//
// Every pass stands each rock on the ground its chunk draws: the chunk's own surface and its parent's
// under it, blended by the chunk's own morph factor there (SonomaMorphFactorAt), so it neither floats
// nor sinks as the ground morphs. It is turned by a proper rotation, never mirrored, whichever way
// (u, v) runs on the topology.
//
// The rock is the ground's own: its texture is the ground textures' rock, sampled in the rock's own
// metres, so it needs no world origin, and its colour the cliffs', dusted from above with the colour of
// the ground it lies on, which is snow where that is white.
//
// Further off a rock settles into the ground: its colour, the way it faces and its own shade all go over
// to the ground's under it as it nears the distance at which it is not drawn. Only its unlit side can be
// seen when it is a few pixels across, a near-black dot that stood out from any ground and was seen to
// vanish. All of that is ForwardLit's; the shape does not change.
//
// In a forest it takes the shade the ground there has, and past the last trees their colour, as the ground
// does (SonomaForest.hlsl).
Shader "Sonoma/Scatter"
{
    Properties
    {
        _RockColor  ("Rock Colour, the terrain's cliff colour", Color) = (0.40, 0.35, 0.30, 1)
        _SlopeThreshold ("Slope Threshold, the terrain's", Range(0, 1))   = 0.55
        _SlopeBlend     ("Slope Blend Width, the terrain's", Range(0, 0.5)) = 0.15
        _Vary       ("Brightness Varies By", Range(0, 0.5)) = 0.18
        _Blend      ("Colour Taken From The Ground", Range(0, 1)) = 0.4
        _Dust       ("And More On Top", Range(0, 1)) = 0.5
        _SettleStart ("Settles Into The Ground From, a share of its draw distance", Range(0, 1)) = 0.1
        _SettleEnd   ("And Is The Ground's Colour At", Range(0, 1)) = 1
    }

    SubShader
    {
        Tags { "RenderType" = "Opaque" "RenderPipeline" = "UniversalPipeline" "Queue" = "Geometry" "IgnoreProjector" = "True" }

        HLSLINCLUDE
        #pragma target 4.5
        // Lit by the atmosphere always: every scene with rocks has biomes, and so the sky.
        #define _SONOMA_SKY 1
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
        #define UNITY_INDIRECT_DRAW_ARGS IndirectDrawIndexedArgs
        #include "UnityIndirect.cginc"

        CBUFFER_START(UnityPerMaterial)
            float4 _RockColor;
            float  _SlopeThreshold;
            float  _SlopeBlend;
            float  _Vary;
            float  _Blend;
            float  _Dust;
            float  _SettleStart;
            float  _SettleEnd;
        CBUFFER_END

        #include "SonomaCommon.hlsl"
        #include "SonomaSky.hlsl"

        // ScatterInstance, field for field.
        struct ScatterInstance
        {
            float3 fine;            // chunk-local
            float  elevation;
            float3 coarse;
            float  size;
            uint   fineNormal, coarseNormal;
            uint   climate;
            uint   bits;            // chunk slot 14, layer 3, turn 8, the forest's density 7
        };

        StructuredBuffer<ScatterInstance> _ScatterInstances;
        StructuredBuffer<uint>            _ScatterVisible;  // instance index 20 bits, shrink 12
        StructuredBuffer<float4>          _ScatterChunks;   // the chunk in render space, and its depth
        float4 _ScatterLayers[8];                           // (align, sink, 1 / metres of distance drawn to a metre of size)

        struct Attributes
        {
            float3 positionOS : POSITION;
            float3 normalOS   : NORMAL;
            float4 color      : COLOR;          // r: occlusion
            uint   instance   : SV_InstanceID;
        };

        struct Stood
        {
            float3 positionWS, normalWS;
            float3 local;               // metres, in the rock's own frame
            float3 x, y;                // that frame's axes; z is their cross
            float3 up;
            float3 ground;              // the way the ground under it faces
            float  elevation;
            float  reach;               // its distance from the eye, 1 where it is no longer drawn
            float  cliff;               // how much of the ground here is drawn as cliff
            float  own;                 // 0..1, this rock's alone, and its for good
            float  forest;              // the forest's density here
            uint   climate;
        };

        float3 ScatterNormal(uint packed)
        {
            return normalize(float3(packed & 1023u, (packed >> 10) & 1023u, (packed >> 20) & 1023u) / 1023.0 * 2.0 - 1.0);
        }

        // Moves a mesh's vertex to where it lies on the drawn ground.
        Stood Stand(Attributes i)
        {
            InitIndirectDrawArgs(0);
            uint   entry = _ScatterVisible[GetIndirectInstanceID_Base(i.instance)];
            float  size  = (entry >> 20) / 4095.0;
            ScatterInstance s = _ScatterInstances[entry & 0xFFFFFu];
            float4 chunk = _ScatterChunks[s.bits & 0x3FFFu];
            float4 layer = _ScatterLayers[(s.bits >> 14) & 7u];
            uint   turned = (s.bits >> 17) & 255u;
            float  turn  = turned * (6.2831853 / 256.0);
            size *= s.size;

            Stood o;
            // Of its turn, which its cell gave it. Its place in the buffer changes with every LOD swap.
            o.own     = frac(turned * 0.61803399);
            o.forest  = (s.bits >> 25) / 127.0;
            o.climate = s.climate;
            float3 fine = chunk.xyz + s.fine;
            o.up = SonomaUp(fine + _SonomaWorldOrigin);
            float  k      = SonomaMorphFactorAt(fine, o.up, s.elevation, chunk.w);
            float3 at     = chunk.xyz + lerp(s.fine, s.coarse, k);
            float3 ground = normalize(lerp(ScatterNormal(s.fineNormal), ScatterNormal(s.coarseNormal), k));

            o.ground    = ground;
            o.elevation = s.elevation;
            o.reach     = length(at - _WorldSpaceCameraPos) * layer.z / max(s.size, 1e-3);

            o.y = normalize(lerp(o.up, ground, layer.x));
            float3 east = normalize(cross(abs(o.y.y) < 0.9 ? float3(0, 1, 0) : float3(1, 0, 0), o.y));
            float3 other = cross(east, o.y);
            o.x = east * cos(turn) + other * sin(turn);
            float3 z = cross(o.x, o.y);

            o.cliff = smoothstep(_SlopeThreshold, _SlopeThreshold + _SlopeBlend, saturate(1.0 - dot(ground, o.up)));

            // Into the ground, and further where the ground falls away under its downhill side.
            float lean = sqrt(saturate(1.0 - dot(o.y, ground) * dot(o.y, ground)));
            at -= ground * (size * (layer.y + 0.4 * lean));

            o.local      = i.positionOS * size;
            o.positionWS = at + o.x * o.local.x + o.y * o.local.y + z * o.local.z;
            o.normalWS   = normalize(o.x * i.normalOS.x + o.y * i.normalOS.y + z * i.normalOS.z);
            return o;
        }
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

            #include "SonomaBiomes.hlsl"
            #include "SonomaGround.hlsl"
            #include "SonomaForest.hlsl"
            #include "SonomaGrass.hlsl"

            // The haze marches six steps and the sun and ambient read tables, all of which are as good
            // as constant over a rock, so they are taken at the vertices.
            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float3 normalWS   : TEXCOORD1;
                float4 local      : TEXCOORD2;                  // and the occlusion
                nointerpolation float3 x : TEXCOORD3;
                nointerpolation float3 y : TEXCOORD4;
                half3  sun        : TEXCOORD5;                  // the light that reaches the eye from a white surface
                half3  ambient    : TEXCOORD6;
                half3  air        : TEXCOORD7;                  // the haze's own
                nointerpolation half3 toLight : TEXCOORD8;
                nointerpolation half4 tint    : TEXCOORD9;      // the ground's colour here, and this rock's brightness
                half   top        : TEXCOORD10;
                nointerpolation half2 settled : TEXCOORD11;     // how far it has settled, and the ground's light under it
                half4  canopy     : TEXCOORD12;                 // the forest past its trees, and how much of the rock it takes
                half   sunlit     : TEXCOORD13;                 // the forest floor's own shade
            };

            Varyings Vert(Attributes i)
            {
                Varyings o;
                Stood s = Stand(i);
                o.positionCS = TransformWorldToHClip(s.positionWS);
                o.positionWS = s.positionWS;
                o.normalWS   = s.normalWS;
                o.local      = float4(s.local, i.color.r);
                o.x          = s.x;
                o.y          = s.y;
                o.top        = dot(s.normalWS, s.up);

                uint4  c       = uint4(s.climate, s.climate >> 8, s.climate >> 16, s.climate >> 24) & 255u;
                float2 climate = SonomaUnpackClimate(c / 255.0);
                float3 ground  = SonomaHasBiomes() ? SonomaBiomeColor(climate) : _RockColor.rgb;
                if (SonomaHasGround()) ground = lerp(ground, _SonomaGroundBeach.rgb, SonomaBeach(s.elevation, climate.x));
                ground = lerp(ground, _RockColor.rgb, s.cliff);
                // Of the grass and the soil together, or a far rock would settle into bare soil. How wet it is here a rock does not know.
                float bare;
                if (SonomaHasGrass())
                    ground = SonomaMeadowGround(SonomaMeadowAt(climate, s.forest, 0.0, s.elevation, dot(s.ground, s.up)), ground, true, s.positionWS, s.up, s.ground, bare);
                o.tint.rgb = ground;
                o.tint.a   = 1.0 + _Vary * (2.0 * s.own - 1.0);

                Light  ml  = GetMainLight();
                float3 at  = s.positionWS + _SonomaWorldOrigin;
                float3 ray = s.positionWS - _WorldSpaceCameraPos;
                float  dist = length(ray);
                float3 T;
                float3 air = SonomaInScatter(_WorldSpaceCameraPos + _SonomaWorldOrigin, ray / max(dist, 1e-6), ml.direction,
                                             dist, SONOMA_FRAGMENT_STEPS, T);
                o.toLight = SonomaLightDirection(at, ml.direction);
                float3 sun = ml.color * SonomaSunLight(at, s.up, ml.direction);
                o.sun     = sun * T;
                o.canopy  = 0.0;
                o.sunlit  = 1.0;
                if (SonomaHasForest() && s.forest > 0.0)
                {
                    SonomaWood wood = SonomaWoodAt(s.forest, climate);
                    o.sunlit = SonomaForestSun(wood.density * SonomaForestShadeSeen(-ray / max(dist, 1e-6), o.toLight), 0.0, SonomaCanopySine(o.toLight, s.up, s.ground));
                    float band = SonomaForestBand(s.positionWS);
                    if (band > 0.0) o.canopy = SonomaForestFar(wood, band, false, s.positionWS, s.up, s.ground, ml.direction, sun, ml.color) * float4(T, 1.0);
                }
                o.settled = half2(smoothstep(_SettleStart, _SettleEnd, s.reach), saturate(dot(s.ground, o.toLight)));
                o.ambient = ml.color * SonomaAmbient(normalize(lerp(s.normalWS, s.ground, o.settled.x)), s.up, at, ml.direction) * T;
                o.air     = (air + (1.0 - T) * _SonomaAirNight.rgb) * ml.color;
                return o;
            }

            half4 Frag(Varyings i) : SV_Target
            {
                float3 N      = normalize(i.normalWS);
                float3 z      = cross(i.x, i.y);
                float3 dx     = ddx(i.local.xyz), dy = ddy(i.local.xyz);
                float  distance = length(i.positionWS - _WorldSpaceCameraPos);
                float  occlusion = i.local.w;
                float3 stone  = _RockColor.rgb * i.tint.a;

                [branch] if (SonomaHasGround() && distance < _SonomaGroundFade.y)
                {
                    SonomaPoint at;
                    at.p    = i.local.xyz + i.tint.a * 37.0;    // no two alike
                    at.dx   = dx;
                    at.dy   = dy;
                    at.near = 1.0 - smoothstep(_SonomaGroundFade.x, _SonomaGroundFade.y, distance);
                    at.wide = 0.0;
                    float3 n = float3(dot(N, i.x), dot(N, i.y), dot(N, z));
                    SonomaProjection(n, at.first, at.second, at.weights);
                    SonomaSurfel rock = SonomaSampleSlice(at, (int)_SonomaGroundParams.y);
                    stone     *= rock.variation;
                    occlusion *= rock.occlusion;
                    float3 g   = i.x * rock.gradient.x + i.y * rock.gradient.y + z * rock.gradient.z;
                    N = normalize(N + g - N * dot(N, g));
                }
                half3 albedo = lerp(stone, i.tint.rgb, saturate(_Blend + _Dust * smoothstep(0.55, 0.95, i.top)));
                albedo       = lerp(albedo, i.tint.rgb, i.settled.x);
                occlusion    = lerp(occlusion, 1.0, i.settled.x);
                half facing  = lerp(saturate(dot(N, i.toLight)), i.settled.y, i.settled.x);

                #if defined(MAIN_LIGHT_CALCULATE_SHADOWS)
                    float4 shadowCoord = TransformWorldToShadowCoord(i.positionWS);
                #else
                    float4 shadowCoord = float4(0, 0, 0, 0);
                #endif
                Light ml = GetMainLight(shadowCoord, i.positionWS, half4(1, 1, 1, 1));
                half3 light = i.sun * (SonomaForestShadow(ml.shadowAttenuation, i.positionWS, i.sunlit) * facing) + i.ambient * occlusion;
                return half4(lerp(albedo * light, i.canopy.rgb, i.canopy.a) + i.air, 1);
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
                Stood s = Stand(i);
                #if _CASTING_PUNCTUAL_LIGHT_SHADOW
                    float3 lightDir = normalize(_LightPosition - s.positionWS);
                #else
                    float3 lightDir = _LightDirection;
                #endif
                float4 cs = TransformWorldToHClip(ApplyShadowBias(s.positionWS, s.normalWS, lightDir));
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
            float4 DepthVert(Attributes i) : SV_POSITION { return TransformWorldToHClip(Stand(i).positionWS); }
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
                o.positionCS = TransformWorldToHClip(s.positionWS);
                o.normalWS   = s.normalWS;
                return o;
            }
            half4 DNFrag(DNVar i) : SV_Target { return half4(normalize(i.normalWS) * 0.5 + 0.5, 1); }
            ENDHLSL
        }
    }

    FallBack "Hidden/Universal Render Pipeline/FallbackError"
}
