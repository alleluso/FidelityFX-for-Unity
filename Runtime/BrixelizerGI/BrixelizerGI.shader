// Fullscreen passes around the native Brixelizer GI dispatch (see BrixelizerGIFeature).
//   0 Inputs:    G-buffer, depth and motion vectors -> the textures Brixelizer GI reads, top-down.
//   1 Composite: adds the diffuse and specular GI to the lit colour, like image-based lighting.
//   2 Debug:     shows a debug texture full screen.
//   3 Receivers: marks the pixels of the renderers Brixelizer GI tracks, the only ones that get GI.
Shader "Hidden/BrixelizerGI"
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

        float4 _BGI_ScreenSize; // width, height, 1/width, 1/height

        // Brixelizer GI works on top-down images with an unflipped projection (as AMD's framework renders them). On
        // D3D, Unity renders into textures upside down, so its textures and ours are mirrored vertically.
        uint2 Mirror(uint2 pixel)
        {
            return uint2(pixel.x, (uint)_BGI_ScreenSize.y - 1u - pixel.y);
        }

        float4x4 _BGI_InverseViewProjection; // of the flipped projection Unity rendered its textures with
        float4 _BGI_CameraPosition;
        float4 _BGI_GIBounds; // xyz: the distance field's centre, w: half the outermost cascade's edge

        // 1 inside the distance field, fading to 0 over the last eighth (4 voxels) of its outermost cascade. Past it,
        // rays start outside the field and only now and then hit a surface in it, which shows as noise.
        float GIWeight(float3 positionWS)
        {
            float3 offset = abs(positionWS - _BGI_GIBounds.xyz);
            float inside = _BGI_GIBounds.w - max(offset.x, max(offset.y, offset.z));
            return saturate(inside * 8.0 / _BGI_GIBounds.w);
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
            float2 uv = (pixel + 0.5) * _BGI_ScreenSize.zw;
            float4 position = mul(_BGI_InverseViewProjection, float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, deviceDepth, 1.0));
            return position.xyz / position.w;
        }
        ENDHLSL

        Pass
        {
            Name "Inputs"

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag

            TEXTURE2D_X(_BGI_MotionVectors);
            TEXTURE2D_X(_BGI_Receivers);

            // The G-buffer's normals, bound under a name of our own: URP declares _GBuffer2 only without framebuffer fetch.
            TEXTURE2D_X_HALF(_BGI_GBufferNormals);

            float3 ShadingNormal(int2 pixel)
            {
                return normalize(UnpackGBufferNormal(LOAD_TEXTURE2D_X(_BGI_GBufferNormals, pixel).rgb));
            }

            struct Output
            {
                float  depth     : SV_Target0;
                float4 normal    : SV_Target1;
                float  roughness : SV_Target2;
                float2 motion    : SV_Target3;
            };

            Output Frag(Varyings input)
            {
                uint2 pixel = Mirror((uint2)input.positionCS.xy);
                half4 gBuffer0, gBuffer1, gBuffer2, shadowMask;
                float depth;
                uint renderingLayers;
                LoadGBuffers(pixel, gBuffer0, gBuffer1, gBuffer2, depth, renderingLayers, shadowMask);

                // Brixelizer GI skips the background: it spawns no probes there, emits nothing into its radiance cache
                // and outputs zero. Pixels of renderers it doesn't track, and those outside the distance field, become
                // background, so they get no GI and cost none.
                bool receives = !IsBackground(depth) && LOAD_TEXTURE2D_X(_BGI_Receivers, pixel).r > 0.0
                    && GIWeight(WorldPosition(pixel, depth)) > 0.0;

                Output output;
                output.depth = receives ? depth : UNITY_RAW_FAR_CLIP_VALUE;
                // The background has no normal, but Brixelizer GI normalizes what it reads (and the averages of its
                // downsample): a zero normal there turns into NaNs that spread through the radiance cache.
                output.normal = receives ? float4(ShadingNormal(pixel), 0.0) : float4(0.0, 1.0, 0.0, 0.0);
                output.roughness = 1.0 - gBuffer2.a;
                // URP stores current minus previous position in its screen UV, V up. Brixelizer GI wants previous
                // minus current with V down.
                float2 motion = LOAD_TEXTURE2D_X(_BGI_MotionVectors, pixel).xy;
                output.motion = float2(-motion.x, motion.y);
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
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/AmbientOcclusion.hlsl"

            TEXTURE2D_X(_BGI_DiffuseGI);
            TEXTURE2D_X(_BGI_SpecularGI);
            float4 _BGI_Intensity;               // x: diffuse, y: specular

            half4 Frag(Varyings input) : SV_Target
            {
                uint2 pixel = (uint2)input.positionCS.xy;
                GBufferData gBuffer = UnpackGBuffers(pixel);
                if (IsBackground(gBuffer.depth))
                    return 0.0;

                float3 positionWS = WorldPosition(pixel, gBuffer.depth);
                float3 viewDirection = normalize(_BGI_CameraPosition.xyz - positionWS);

                BRDFData brdf = GBufferDataToBRDFData(gBuffer);
                half fresnel = Pow4(1.0 - saturate(dot(gBuffer.normalWS, viewDirection)));
                // Like URP's indirect light after the deferred lights: min(material, SSAO), SSAO sampled (it may be
                // downsampled) and remapped by its intensity.
                half ssao = GetScreenSpaceAmbientOcclusion(input.positionCS.xy * _BGI_ScreenSize.zw).indirectAmbientOcclusion;
                half occlusion = min(gBuffer.occlusion, ssao);

                uint2 giPixel = Mirror(pixel);
                half3 diffuse = LOAD_TEXTURE2D_X(_BGI_DiffuseGI, giPixel).rgb * brdf.diffuse * _BGI_Intensity.x;
                half3 specular = 0.0;
                if ((gBuffer.materialFlags & kMaterialFlagSpecularHighlightsOff) == 0)
                    specular = LOAD_TEXTURE2D_X(_BGI_SpecularGI, giPixel).rgb * EnvironmentBRDFSpecular(brdf, fresnel) * _BGI_Intensity.y;
                return half4((diffuse + specular) * occlusion * GIWeight(positionWS), 0.0);
            }
            ENDHLSL
        }

        Pass
        {
            Name "Debug"

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag

            TEXTURE2D_X(_BGI_DebugTexture);

            half4 Frag(Varyings input) : SV_Target
            {
                return half4(LOAD_TEXTURE2D_X(_BGI_DebugTexture, Mirror((uint2)input.positionCS.xy)).rgb, 1.0);
            }
            ENDHLSL
        }

        Pass
        {
            Name "Receivers"
            // Drawn over the camera's depth, which the G-buffer pass wrote with other vertex code: pulled forward so
            // the surfaces that wrote it pass the test.
            ZTest LEqual
            Offset -1, -1

            HLSLPROGRAM
            #pragma vertex ReceiverVert
            #pragma fragment ReceiverFrag

            float4x4 _BGI_ViewProjection;

            float4 ReceiverVert(float3 positionOS : POSITION) : SV_POSITION
            {
                return mul(_BGI_ViewProjection, float4(TransformObjectToWorld(positionOS), 1.0));
            }

            half4 ReceiverFrag() : SV_Target
            {
                return 1.0;
            }
            ENDHLSL
        }
    }
}
