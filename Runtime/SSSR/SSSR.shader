// Fullscreen passes around the native SSSR dispatch (see SSSRFeature).
//   0 Inputs:    G-buffer, depth, motion vectors, the lit colour and the per-pixel fallback -> SSSR's inputs, top-down.
//   1 Composite: adds SSSR's reflections to the lit colour.
//   2 Debug:     SSSR's reflections (Reflections, Hits Only) or what misses and rough surfaces get (Fallback).
Shader "Hidden/FidelityFX/SSSR"
{
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }
        ZTest Always ZWrite Off Cull Off

        HLSLINCLUDE
        #pragma target 4.5
        #pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.core/Runtime/Utilities/Blit.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/GBufferInput.hlsl"

        float4 _SSSR_ScreenSize; // width, height, 1/width, 1/height
        float4x4 _SSSR_InverseViewProjection; // of the flipped projection Unity rendered its textures with
        float4 _SSSR_CameraPosition;

        // SSSR works on top-down images with an unflipped projection (as AMD's framework renders them). On D3D, Unity
        // renders into textures upside down, so its textures and ours are mirrored vertically.
        uint2 Mirror(uint2 pixel)
        {
            return uint2(pixel.x, (uint)_SSSR_ScreenSize.y - 1u - pixel.y);
        }

        bool IsBackground(float deviceDepth)
        {
        #if UNITY_REVERSED_Z
            return deviceDepth == 0.0;
        #else
            return deviceDepth == 1.0;
        #endif
        }

        // A pixel of Unity's render textures, with its device depth, in world space.
        float3 WorldPosition(int2 pixel, float deviceDepth)
        {
            float2 uv = (pixel + 0.5) * _SSSR_ScreenSize.zw;
            float4 position = mul(_SSSR_InverseViewProjection, float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, deviceDepth, 1.0));
            return position.xyz / position.w;
        }

        // The reflection direction at a pixel of Unity's render textures.
        half3 ReflectVector(uint2 pixel, float deviceDepth, half3 normalWS)
        {
            float3 positionWS = WorldPosition(pixel, deviceDepth);
            return reflect(-normalize(_SSSR_CameraPosition.xyz - positionWS), normalWS);
        }
        ENDHLSL

        Pass
        {
            Name "Inputs"

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            // The probes evaluated as Lit's G-buffer pass evaluates them (not _REFLECTION_PROBE_ATLAS, which it doesn't
            // declare and URP doesn't always enable in Deferred+).
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_BLENDING
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_BOX_PROJECTION
            #pragma multi_compile_fragment _ REFLECTION_PROBE_ROTATION
            #pragma multi_compile _ _CLUSTER_LIGHT_LOOP
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/GlobalIllumination.hlsl"

            TEXTURE2D_X(_SSSR_MotionVectors);
            TEXTURE2D_X(_SSSR_LitColor);
            // The G-buffer's normals, bound under a name of our own: URP declares _GBuffer2 only without framebuffer fetch.
            TEXTURE2D_X_HALF(_SSSR_GBufferNormals);
            float4 _SSSR_InputParams; // x: 1 to fill the per-pixel fallback with URP's reflection probes, 0 for black

            struct Output
            {
                float  depth     : SV_Target0;
                float4 normal    : SV_Target1;
                float  roughness : SV_Target2;
                float2 motion    : SV_Target3;
                float4 color     : SV_Target4; // what rays hit
                float4 fallback  : SV_Target5; // what misses and rough surfaces get (Reflection Probes fallback)
            };

            Output Frag(Varyings input)
            {
                uint2 pixel = Mirror((uint2)input.positionCS.xy);
                half4 gBuffer0, gBuffer1, gBuffer2, shadowMask;
                float depth;
                uint renderingLayers;
                LoadGBuffers(pixel, gBuffer0, gBuffer1, gBuffer2, depth, renderingLayers, shadowMask);
                bool background = IsBackground(depth);
                half3 normalWS = background ? half3(0.0, 1.0, 0.0)
                    : normalize(UnpackGBufferNormal(LOAD_TEXTURE2D_X(_SSSR_GBufferNormals, pixel).rgb));
                half perceptualRoughness = 1.0 - gBuffer2.a;

                Output output;
                output.depth = depth;
                // A unit normal on the background, where SSSR's denoiser still normalizes what it reads.
                output.normal = float4(normalWS, 0.0);
                output.roughness = perceptualRoughness;
                // URP stores current minus previous position in its screen UV, V up. SSSR (AMD's framework) wants
                // previous minus current with V down.
                float2 motion = LOAD_TEXTURE2D_X(_SSSR_MotionVectors, pixel).xy;
                output.motion = float2(-motion.x, motion.y);
                output.color = LOAD_TEXTURE2D_X(_SSSR_LitColor, pixel);
                // URP's own reflection for the pixel (Lit's GlossyEnvironmentReflection: blended, box-projected probes,
                // prefiltered for its roughness, the sky for what they don't cover). The probes are back on by now.
                output.fallback = 0.0;
                if (_SSSR_InputParams.x > 0.5 && !background)
                    output.fallback.rgb = GlossyEnvironmentReflection(ReflectVector(pixel, depth, normalWS),
                        WorldPosition(pixel, depth), perceptualRoughness, 1.0h, GetNormalizedScreenSpaceUV(float2(pixel) + 0.5));
                return output;
            }
            ENDHLSL
        }

        Pass
        {
            Name "Composite"
            Blend One One

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_fragment _ _SCREEN_SPACE_OCCLUSION
            #include "SSSRComposite.hlsl"

            half4 Frag(Varyings input) : SV_Target
            {
                CompositeTerms terms = Terms(input);
                return half4(terms.reflections * terms.environmentBrdf * terms.occlusion, 0.0);
            }
            ENDHLSL
        }

        Pass
        {
            Name "Debug"

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_fragment _ _SCREEN_SPACE_OCCLUSION
            #include "SSSRComposite.hlsl"

            TEXTURE2D_X(_SSSR_Fallback);
            TEXTURECUBE(_SSSR_Environment);
            SAMPLER(sampler_SSSR_Environment);
            float4 _SSSR_EnvironmentParams; // x: intensity, y: max mip, z: 1 for the cubemap fallback, 0 for the probes

            // Raw radiance, before the BRDF: what SSSR returns (Reflections, Hits Only) or what it falls back to.
            half4 Frag(Varyings input) : SV_Target
            {
                uint2 pixel = (uint2)input.positionCS.xy;
                if (_SSSR_Params.y < 1.5 || _SSSR_Params.y > 2.5)
                    return half4(LOAD_TEXTURE2D_X(_SSSR_Reflections, Mirror(pixel)).rgb, 1.0);
                if (_SSSR_EnvironmentParams.z < 0.5)
                    return half4(LOAD_TEXTURE2D_X(_SSSR_Fallback, Mirror(pixel)).rgb, 1.0);
                // The cubemap as SSSR samples it for surfaces it doesn't trace (ffx_sssr_classify_tiles.h).
                GBufferData gBuffer = UnpackGBuffers(pixel);
                if (IsBackground(gBuffer.depth))
                    return half4(0.0, 0.0, 0.0, 1.0);
                float mip = (1.0 - gBuffer.smoothness) * _SSSR_EnvironmentParams.y;
                half3 direction = ReflectVector(pixel, gBuffer.depth, gBuffer.normalWS);
                return half4(SAMPLE_TEXTURECUBE_LOD(_SSSR_Environment, sampler_SSSR_Environment, direction, mip).rgb
                    * _SSSR_EnvironmentParams.x, 1.0);
            }
            ENDHLSL
        }
    }
}
