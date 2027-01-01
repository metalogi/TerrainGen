// Triplanar terrain shader with topology-aware elevation/slope blending, and the LOD
// geomorph.
//
// Per-vertex inputs from ChunkMeshJob:
//   TEXCOORD1.xyz = topology-up unit vector (the surface normal at h=0, in world space)
//   TEXCOORD1.w   = elevation scalar (height value × HeightScale, in world units)
//   TEXCOORD2.xyz = geomorph target position, chunk-local like POSITION
//   TEXCOORD2.w   = the chunk quadtree depth, which indexes the morph range array
//   TEXCOORD3.xyz = geomorph target normal
//   TEXCOORD3.w   = geomorph target elevation, blended against TEXCOORD1.w
//   COLOR         = the climate at the ground, UNorm8 x 4: temperature then moisture, 16 bits
//                   each (Biomes.PackClimate). ForwardLit classifies the biomes from it per
//                   fragment, in SonomaBiomes.hlsl (Docs/M7_Content_Plan.md, C1)
//   TEXCOORD0     = the geomorph target's climate, blended against COLOR's on the morph's k for
//                   the reason the elevation is: without it the colour pops at the swap where the
//                   geometry does not
//   TEXCOORD4     = forest density and wetness, then the geomorph target's, UNorm8 x 4 (C3)
//
// Biome colours are a feature keyword, _SONOMA_BIOMES, local and shader_feature: a material
// that enables it is what keeps the variant in a build, and a global keyword would leak
// between scenes in the Editor. TerrainBiomes.mat enables it for the stress scenes;
// TerrainTriplaner.mat, SampleScene's, does not, so SampleScene never compiles the path.
// Under it the ground colour is SonomaBiomeColor's blend of _SonomaBiomeColors, with a beach above the
// sea's edge, and the elevation bands and this material's textures are unused; the cliff overlay
// stays. Only ForwardLit reads colour, so only it changes.
//
// The same path textures the ground close up (M7c, SonomaGround.hlsl): each biome's, the rock's and the
// beach's albedo, normal, roughness and occlusion, from texture arrays GroundTextures pushes. They
// vary the flat colour above and average to it, and are gone a few kilometres off, so the view from
// orbit does not change. A scene with no GroundSettings draws the flat colours.
//
// Under both keywords the ground also takes the forest on it (M7e, SonomaForest.hlsl): the trees' shade on
// its floor past the shadow map, and past the last trees their mean colour. A scene with no forest draws
// what it did, to the bit.
//
// The sky is a second feature keyword of the same kind, _SONOMA_SKY, on in TerrainBiomes.mat
// and off in SampleScene's material (M5b). Under it ForwardLit is lit by the atmosphere's
// scattering model (Docs/Atmosphere_Plan.md, A6; SonomaSky.hlsl), the one the skybox draws: the
// sun through the air above the fragment, reddened at sunset and gone at night; an ambient from
// the local up -- the sky's from above, the ground's from below, by the hemisphere a tilted
// surface faces -- rather than from world-space SH, whose up is world Y and so is the local up
// only at a planet's north pole; and aerial perspective, the air between the camera and the
// fragment fading it to the sky behind it. That is the cue that separates one ridge from the
// ridge behind it, which a directional light alone shows only near the terminator.
//
// Per-frame globals, declared in five includes so that other shaders can share them: the morph's
// in SonomaCommon.hlsl, the sky's in SonomaSky.hlsl, the biomes' in SonomaBiomes.hlsl, the ground
// textures' in SonomaGround.hlsl, the forest's in SonomaForest.hlsl.
//   _SonomaWorldOrigin (float3), from WorldOriginSystem.PushOriginToShader — added to
//   positionWS for the point's absolute position, which the sky and the plain path's triplanar use.
//
//   PRECISION LIMIT, for the plain path's four textures only. The sum is a float the size of the
//   world, so at Earth radius it is quantised to 0.5 m and a texture sampled by it would jump at a
//   rebase. SampleScene, the one scene that draws the plain path, is 300 m in radius and has no
//   textures. The ground textures add _SonomaTextureOrigin instead, the origin reduced modulo 1,024 m
//   in double, whose every period divides it (M4's C4, fixed in M7c).
//
//   _SonomaMorphRanges (float4[32]), from TerrainRoot.PushShaderGlobals — (start, end) per
//   depth. A global array rather than a per-chunk MaterialPropertyBlock, because a
//   property block breaks SRP batching; that is the whole reason depth travels in a
//   vertex attribute instead of a material property.
//
//   _SonomaBiomeColors (float4[8]) and the classifier's table, from TerrainRoot.PushShaderGlobals
//   — one linear colour per biome slot, from the BiomeDefinition assets, and their climate
//   centres. Globals for the reason the morph ranges are; written into a material instead they
//   would, in the Editor, permanently edit the .mat asset from play mode.
//
//   _SonomaSurface (float4), from TerrainRoot.PushShaderGlobals: the surface's type, radius and,
//   for a cylinder, length. The atmosphere's tables and coefficients, from AtmosphereLuts, every
//   frame; SonomaSky.hlsl lists them. Read only under _SONOMA_SKY. Globals because they are per
//   scene and the material is shared by four.
//
//   _SonomaViewPosition (float3), from TerrainRoot.PushShaderGlobals — the position the
//   morph measures distance from, in render space, and the same one LodSelector selected
//   with this frame; WorldOriginSystem.ShiftOrigin moves it with the world when a rebase
//   lands after the push. NOT _WorldSpaceCameraPos: URP restores that for the main-light
//   shadow pass but not for the additional-lights one, so a scene with a shadow-casting
//   point or spot light and no shadowed directional light renders the terrain's shadow
//   caster against a stale camera and morphs it by a different k than ForwardLit used.
//   It is the camera as the LOD sees it, flattened by LodVertical.
//
//   _SonomaLodVertical (float4), from TerrainRoot.PushShaderGlobals — (Flatten, Anchor, 0, 0),
//   the map the morph flattens each vertex by before measuring its distance: positionWS minus
//   Flatten x (elevation - Anchor) x topoUp, the vertex as LodVertical.MapPoint moves it, so the
//   shader measures in the flattened world the selector selected in. (0, 0), what an unset global
//   reads as, is the identity. This is why every pass reads TEXCOORD1.
//
// The morph runs in ALL FOUR passes. Morphing only ForwardLit leaves shadows and the
// depth prepass on unmorphed geometry, which presents as shadow acne and depth-test
// dropouts — symptoms that look nothing like the cause.
//
// Layer model: 3 elevation bands (Low/Mid/High) blended by elevation thresholds, plus a
// Cliff overlay driven by slope = 1 − dot(worldNormal, topologyUp). Each layer is
// (color × triplanar texture sample), so default white textures + tinted color = solid color.
Shader "Sonoma/TerrainTriplanar"
{
    Properties
    {
        [Header(Low Band)]
        _LowColor  ("Low Color",   Color) = (0.30, 0.45, 0.20, 1)
        _LowTex    ("Low Texture", 2D)    = "white" {}
        _LowScale  ("Low Triplanar Scale", Float) = 0.05

        [Header(Mid Band)]
        _MidColor  ("Mid Color",   Color) = (0.55, 0.45, 0.30, 1)
        _MidTex    ("Mid Texture", 2D)    = "white" {}
        _MidScale  ("Mid Triplanar Scale", Float) = 0.05

        [Header(High Band)]
        _HighColor ("High Color",   Color) = (0.95, 0.95, 0.95, 1)
        _HighTex   ("High Texture", 2D)    = "white" {}
        _HighScale ("High Triplanar Scale", Float) = 0.05

        [Header(Cliff)]
        _CliffColor ("Cliff Color",   Color) = (0.40, 0.35, 0.30, 1)
        _CliffTex   ("Cliff Texture", 2D)    = "white" {}
        _CliffScale ("Cliff Triplanar Scale", Float) = 0.05

        [Header(Elevation Bands)]
        _LowToMid  ("Low to Mid Elevation",  Float) = 10.0
        _MidToHigh ("Mid to High Elevation", Float) = 30.0
        _BandBlend ("Band Blend Width",      Float) = 4.0

        [Header(Slope)]
        _SlopeThreshold ("Slope Threshold", Range(0, 1))   = 0.55
        _SlopeBlend     ("Slope Blend Width", Range(0, 0.5)) = 0.15

        [Header(Triplanar)]
        _TriplanarSharpness ("Triplanar Sharpness", Range(1, 16)) = 4

        [Header(Biomes)]
        [Toggle(_SONOMA_BIOMES)] _SonomaBiomes ("Biome Colours", Float) = 0

        [Header(Sky)]
        [Toggle(_SONOMA_SKY)] _SonomaSky ("Sky Light and Haze", Float) = 0
    }

    SubShader
    {
        Tags
        {
            "RenderType"      = "Opaque"
            "RenderPipeline"  = "UniversalPipeline"
            "Queue"           = "Geometry"
            "IgnoreProjector" = "True"
        }

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

        TEXTURE2D(_LowTex);   SAMPLER(sampler_LowTex);
        TEXTURE2D(_MidTex);   SAMPLER(sampler_MidTex);
        TEXTURE2D(_HighTex);  SAMPLER(sampler_HighTex);
        TEXTURE2D(_CliffTex); SAMPLER(sampler_CliffTex);

        // SRP Batcher: every pass must share this exact layout.
        CBUFFER_START(UnityPerMaterial)
            float4 _LowTex_ST;
            float4 _MidTex_ST;
            float4 _HighTex_ST;
            float4 _CliffTex_ST;
            float4 _LowColor;
            float4 _MidColor;
            float4 _HighColor;
            float4 _CliffColor;
            float  _LowScale;
            float  _MidScale;
            float  _HighScale;
            float  _CliffScale;
            float  _LowToMid;
            float  _MidToHigh;
            float  _BandBlend;
            float  _SlopeThreshold;
            float  _SlopeBlend;
            float  _TriplanarSharpness;
        CBUFFER_END

        // The morph globals and functions, shared with every shader drawn on the terrain's nodes.
        #include "SonomaCommon.hlsl"
        ENDHLSL

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }

            HLSLPROGRAM
            #pragma vertex   Vert
            #pragma fragment Frag

            // These must match URP's own Lit.shader for the installed URP version. A
            // keyword the pipeline enables but the shader does not declare does not warn --
            // the shader simply gets the variant with that keyword OFF. Missing
            // _SHADOWS_SOFT_LOW/MEDIUM/HIGH (Unity 6 replaced the single _SHADOWS_SOFT with
            // a quality tier) is why this shader rendered single-tap hard shadows no matter
            // what Soft Shadows quality the URP asset asked for.
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH

            // Biome colours. Local and shader_feature on purpose; see the header.
            #pragma shader_feature_local _SONOMA_BIOMES
            // Sky light and haze, likewise.
            #pragma shader_feature_local _SONOMA_SKY

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            #include "SonomaSky.hlsl"
            #include "SonomaBiomes.hlsl"
            #include "SonomaGround.hlsl"
            #include "SonomaForest.hlsl"
            #include "SonomaGrass.hlsl"

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                #if defined(_SONOMA_BIOMES)
                    float4 climate      : COLOR;     // temperature and moisture, two bytes each
                    float4 morphClimate : TEXCOORD0; // the geomorph target's
                    float4 cover        : TEXCOORD4; // (forest, wetness), then the target's
                #endif
                float4 uv2        : TEXCOORD1; // (topoUp.xyz, elevation)
                float4 morphPos   : TEXCOORD2; // (geomorph target position.xyz, node depth)
                float4 morphNrm   : TEXCOORD3; // (geomorph target normal.xyz, target elevation)
            };

            struct Varyings
            {
                float4 positionCS  : SV_POSITION;
                float3 positionWS  : TEXCOORD0;
                float3 normalWS    : TEXCOORD1;
                float3 topoUp      : TEXCOORD2;
                float  elevation   : TEXCOORD3;
                // ONLY interpolated when URP says it is safe to. Under
                // _MAIN_LIGHT_SHADOWS_CASCADE the shadow coord is not an interpolatable
                // quantity: TransformWorldToShadowCoord picks a cascade with
                // ComputeCascadeIndex, a hard step across the four camera-centred split
                // spheres, and each cascade has its own matrix into its own quadrant of the
                // shadow atlas. Interpolating across a triangle whose vertices fall in
                // different cascades samples a point between two unrelated atlas tiles.
                // See the note above Frag.
                #if defined(REQUIRES_VERTEX_SHADOW_COORD_INTERPOLATOR)
                    float4 shadowCoord : TEXCOORD4;
                #endif
                #if defined(_SONOMA_BIOMES)
                    float2 climate     : TEXCOORD5; // (temperature, moisture)
                    float2 cover       : TEXCOORD6; // (forest, wetness)
                #endif
            };

            half3 SampleTriplanar(TEXTURE2D_PARAM(tex, smp), float3 wp, float3 absN, float scale)
            {
                half3 cx = SAMPLE_TEXTURE2D(tex, smp, wp.yz * scale).rgb;
                half3 cy = SAMPLE_TEXTURE2D(tex, smp, wp.xz * scale).rgb;
                half3 cz = SAMPLE_TEXTURE2D(tex, smp, wp.xy * scale).rgb;
                float3 w = pow(absN, _TriplanarSharpness);
                w /= max(w.x + w.y + w.z, 1e-5);
                return cx * w.x + cy * w.y + cz * w.z;
            }

            Varyings Vert(Attributes input)
            {
                Varyings o;

                float3 positionOS = input.positionOS.xyz;
                float3 normalOS   = input.normalOS;
                float  k = SonomaMorph(positionOS, normalOS, input.uv2, input.morphPos, input.morphNrm.xyz);

                VertexPositionInputs vpi = GetVertexPositionInputs(positionOS);
                VertexNormalInputs   vni = GetVertexNormalInputs(normalOS);
                o.positionCS  = vpi.positionCS;
                o.positionWS  = vpi.positionWS;
                o.normalWS    = vni.normalWS;
                // Chunk transforms are unrotated in this project, but TransformObjectToWorldDir
                // is the safe form if a parent ever introduces rotation.
                o.topoUp      = TransformObjectToWorldDir(input.uv2.xyz);
                // Elevation morphs with everything else, on the same k. The bands are
                // driven by this value, so leaving it on the fine elevation while the
                // geometry moves to the coarse one shifts the band blend at exactly the
                // moment the parent takes over -- a colour seam where there is no
                // geometric one.
                o.elevation   = lerp(input.uv2.w, input.morphNrm.w, k);
                #if defined(_SONOMA_BIOMES)
                    // The climate morphs on the same k, towards the parent's at the even vertex, for
                    // the elevation's reason. Unpacked first: its bytes do not blend.
                    o.climate = lerp(SonomaUnpackClimate(input.climate), SonomaUnpackClimate(input.morphClimate), k);
                    o.cover   = lerp(input.cover.xy, input.cover.zw, k);
                #endif
                #if defined(REQUIRES_VERTEX_SHADOW_COORD_INTERPOLATOR)
                    o.shadowCoord = GetShadowCoord(vpi);
                #endif
                return o;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                float3 N     = normalize(input.normalWS);

                #if defined(_SONOMA_BIOMES)
                    // The biome colours blended by the weights this climate has. A terrain with
                    // this material and no biomes falls back to the low band's colour rather than
                    // black.
                    half3 clf  = _CliffColor.rgb;
                    half3 band = SonomaHasBiomes() ? (half3)SonomaBiomeColor(input.climate) : _LowColor.rgb;
                    float beach = SonomaHasGround() ? SonomaBeach(input.elevation, input.climate.x) : 0.0;
                    band = lerp(band, (half3)_SonomaGroundBeach.rgb, beach);
                #else
                float3 absN  = abs(N);
                // Quantised to 0.5 m at Earth radius; see PRECISION LIMIT in the header.
                float3 wpTri = input.positionWS + _SonomaWorldOrigin;

                half3 lo  = _LowColor.rgb   * SampleTriplanar(_LowTex,   sampler_LowTex,   wpTri, absN, _LowScale);
                half3 mid = _MidColor.rgb   * SampleTriplanar(_MidTex,   sampler_MidTex,   wpTri, absN, _MidScale);
                half3 hi  = _HighColor.rgb  * SampleTriplanar(_HighTex,  sampler_HighTex,  wpTri, absN, _HighScale);
                half3 clf = _CliffColor.rgb * SampleTriplanar(_CliffTex, sampler_CliffTex, wpTri, absN, _CliffScale);

                float halfBlend = _BandBlend * 0.5;
                float t1 = smoothstep(_LowToMid  - halfBlend, _LowToMid  + halfBlend, input.elevation);
                float t2 = smoothstep(_MidToHigh - halfBlend, _MidToHigh + halfBlend, input.elevation);
                half3 band = lerp(lerp(lo, mid, t1), hi, t2);
                #endif

                float3 topoUp = normalize(input.topoUp);
                float  slope  = saturate(1.0 - dot(N, topoUp));
                float  cliffB = smoothstep(_SlopeThreshold, _SlopeThreshold + _SlopeBlend, slope);
                half3  albedo = lerp(band, clf, cliffB);

                float3 meshN = N;
                #if defined(_SONOMA_BIOMES)
                    // Where grass is drawn, the soil between it; past its last tuft, the two together.
                    float bare = 1.0;
                    [branch] if (SonomaHasGrass())
                        albedo = SonomaMeadowGround(SonomaMeadowAt(input.climate, input.cover.x, input.cover.y, input.elevation, dot(N, topoUp)),
                                                    albedo, false, input.positionWS, topoUp, meshN, bare);
                    // The slope that makes a cliff is the mesh's, above; the textures' normals only
                    // light it.
                    SonomaGround ground = SonomaGroundAt(albedo, clf, cliffB, beach, input.climate, input.cover.y,
                                                         input.positionWS, N);
                    albedo = ground.albedo;
                    N      = ground.normal;
                #endif

                // Shadow coordinate, resolved exactly the way URP's own InitializeInputData
                // does. The cheap per-vertex path is valid only for a single non-cascaded
                // shadow map (and for screen-space shadows, which are already in NDC);
                // REQUIRES_VERTEX_SHADOW_COORD_INTERPOLATOR is URP's name for that
                // condition, and it is deliberately NOT defined for
                // _MAIN_LIGHT_SHADOWS_CASCADE. Computing it per vertex regardless -- which
                // is what this shader did -- puts a ring of triangles at every cascade split
                // sphere whose interpolated coord lands in the wrong atlas tile, so the
                // depth compare fails and the ring reads as a thin black line. Concentric,
                // and it follows the camera, because the split spheres do.
                #if defined(REQUIRES_VERTEX_SHADOW_COORD_INTERPOLATOR)
                    float4 shadowCoord = input.shadowCoord;
                #elif defined(MAIN_LIGHT_CALCULATE_SHADOWS)
                    float4 shadowCoord = TransformWorldToShadowCoord(input.positionWS);
                #else
                    float4 shadowCoord = float4(0, 0, 0, 0);
                #endif

                // The three-argument overload, not GetMainLight(shadowCoord): only this one
                // applies GetMainLightShadowFade(positionWS), which fades the shadow out
                // over the cascade border and to nothing at the shadow distance. Without it
                // shadows terminate at a hard circle at _ShadowDistance -- another
                // camera-following ring, on top of the cascade ones. shadowMask is 1: this
                // project bakes nothing, and CALCULATE_BAKED_SHADOWS is not defined here.
                Light  ml      = GetMainLight(shadowCoord, input.positionWS, half4(1, 1, 1, 1));
                half   NdotL   = saturate(dot(N, ml.direction));

                #if defined(_SONOMA_SKY)
                    // The model's light (Docs/Atmosphere_Plan.md, A6; SonomaSky.hlsl): the sun
                    // through the air above the fragment, reddened at sunset and gone at night; the
                    // ambient of the sky above and the ground below, by the hemisphere a surface
                    // tilted from the local up faces; and the air between the camera and the
                    // fragment, which fades it to the sky behind it.
                    // The light's direction is the model's: the sun's, or under an axial light the
                    // local up, straight to the axis.
                    float3 positionAbs = input.positionWS + _SonomaWorldOrigin;
                    float3 toLight = SonomaLightDirection(positionAbs, ml.direction);
                    half   NdotLight = saturate(dot(N, toLight));
                    half   shadow  = ml.shadowAttenuation;
                    #if defined(_SONOMA_BIOMES)
                        bool wooded = SonomaHasForest() && input.cover.x > 0.0;
                        SonomaWood wood = (SonomaWood)0;
                        [branch] if (wooded)
                        {
                            wood   = SonomaWoodAt(input.cover.x, input.climate);
                            float shade = wood.density * SonomaForestShadeSeen(normalize(_WorldSpaceCameraPos - input.positionWS), toLight);
                            shadow = SonomaForestShadow(shadow, input.positionWS, SonomaForestSun(shade, 0.0, SonomaCanopySine(toLight, topoUp, meshN)));
                        }
                    #endif
                    half3  sun     = ml.color * (ml.distanceAttenuation * shadow);
                    half3  lit     = albedo;
                    #if defined(_SONOMA_BIOMES)
                        [branch] if (ground.near > 0.0)
                            lit += ground.near * bare * SonomaGroundShine(N, toLight, normalize(_WorldSpaceCameraPos - input.positionWS), ground.roughness);
                    #endif
                    half3  direct  = lit * sun * SonomaSunLight(positionAbs, topoUp, ml.direction) * NdotLight;
                    half3  ambient = albedo * ml.color * SonomaAmbient(N, topoUp, positionAbs, ml.direction);
                    #if defined(_SONOMA_BIOMES)
                        ambient *= lerp(1.0, ground.occlusion, bare);
                    #endif
                    half3  lands   = direct + ambient;
                    #if defined(_SONOMA_BIOMES)
                        float gone = SonomaForestBand(input.positionWS);
                        [branch] if (wooded && gone > 0.0)
                        {
                            float4 far = SonomaForestFar(wood, gone, true, input.positionWS, topoUp, meshN, ml.direction,
                                                         ml.color * SonomaSunLight(positionAbs, topoUp, ml.direction), ml.color);
                            lands = lerp(lands, far.rgb, far.a);
                        }
                    #endif
                    half3  color   = SonomaAerialPerspective(lands, input.positionWS, ml.direction, ml.color);
                #else
                    // As it always was, operation for operation, so SampleScene keeps its bits.
                    half3 direct  = albedo * ml.color * (ml.distanceAttenuation * ml.shadowAttenuation) * NdotL;
                    half3 ambient = albedo * SampleSH(N) * 0.5;
                    half3 color   = direct + ambient;
                #endif

                return half4(color, 1);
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

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"

            float3 _LightDirection;
            float3 _LightPosition;

            struct ShadowAttr
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float4 topoElev   : TEXCOORD1;   // the morph flattens by it; see SonomaMorphFactor
                float4 morphPos   : TEXCOORD2;
                float4 morphNrm   : TEXCOORD3;   // .w unused here; the layout is shared
            };
            struct ShadowVar  { float4 positionCS : SV_POSITION; };

            ShadowVar ShadowVert(ShadowAttr input)
            {
                float3 positionOS = input.positionOS.xyz;
                float3 normalOS   = input.normalOS;
                SonomaMorph(positionOS, normalOS, input.topoElev, input.morphPos, input.morphNrm.xyz);

                ShadowVar o;
                float3 positionWS = TransformObjectToWorld(positionOS);
                float3 normalWS   = TransformObjectToWorldNormal(normalOS);

                #if _CASTING_PUNCTUAL_LIGHT_SHADOW
                    float3 lightDir = normalize(_LightPosition - positionWS);
                #else
                    float3 lightDir = _LightDirection;
                #endif

                float4 positionCS = TransformWorldToHClip(ApplyShadowBias(positionWS, normalWS, lightDir));
                #if UNITY_REVERSED_Z
                    positionCS.z = min(positionCS.z, UNITY_NEAR_CLIP_VALUE);
                #else
                    positionCS.z = max(positionCS.z, UNITY_NEAR_CLIP_VALUE);
                #endif
                o.positionCS = positionCS;
                return o;
            }

            half4 ShadowFrag(ShadowVar i) : SV_Target { return 0; }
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

            // POSITION alone was enough before the morph; the depth prepass now has to
            // move its vertices exactly as ForwardLit does, so it needs TEXCOORD2 too, and
            // TEXCOORD1, which the morph flattens the vertex by before measuring.
            struct DAttr { float4 positionOS : POSITION; float4 topoElev : TEXCOORD1; float4 morphPos : TEXCOORD2; };
            struct DVar  { float4 positionCS : SV_POSITION; };

            DVar DepthVert(DAttr i)
            {
                DVar o;
                float3 positionOS = i.positionOS.xyz;
                SonomaMorphPosition(positionOS, i.topoElev, i.morphPos);
                o.positionCS = TransformObjectToHClip(positionOS);
                return o;
            }
            half4 DepthFrag(DVar i) : SV_Target { return 0; }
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

            struct DNAttr
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float4 topoElev   : TEXCOORD1;   // the morph flattens by it; see SonomaMorphFactor
                float4 morphPos   : TEXCOORD2;
                float4 morphNrm   : TEXCOORD3;   // .w unused here; the layout is shared
            };
            struct DNVar  { float4 positionCS : SV_POSITION; float3 normalWS : TEXCOORD0; };

            DNVar DNVert(DNAttr i)
            {
                DNVar o;
                float3 positionOS = i.positionOS.xyz;
                float3 normalOS   = i.normalOS;
                SonomaMorph(positionOS, normalOS, i.topoElev, i.morphPos, i.morphNrm.xyz);

                o.positionCS = TransformObjectToHClip(positionOS);
                o.normalWS   = TransformObjectToWorldNormal(normalOS);
                return o;
            }
            half4 DNFrag(DNVar i) : SV_Target
            {
                float3 n = normalize(i.normalWS);
                return half4(n * 0.5 + 0.5, 1);
            }
            ENDHLSL
        }
    }

    FallBack "Hidden/Universal Render Pipeline/FallbackError"
}
