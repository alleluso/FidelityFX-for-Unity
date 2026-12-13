// The composite's terms, shared by the Composite and Debug passes of SSSR.shader.
#ifndef SSSR_COMPOSITE_INCLUDED
#define SSSR_COMPOSITE_INCLUDED
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/GlobalIllumination.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/AmbientOcclusion.hlsl"

TEXTURE2D_X(_SSSR_Reflections);
float4 _SSSR_Params; // x: intensity, y: debug view (1 reflections, 2 fallback, 3 hits only)

struct CompositeTerms
{
    half3 reflections;     // SSSR's, x intensity
    half3 environmentBrdf; // EnvironmentBRDFSpecular
    half occlusion;        // what the lit colour's indirect light is multiplied by
};

// SSSR's reflections go in like URP's own probe reflection would: Lit's GlobalIllumination weighs it by
// EnvironmentBRDFSpecular and the material's occlusion, and the deferred lights (ClusterDeferred.hlsl) rescale that
// occlusion to min(material, SSAO's indirect occlusion). URP's own reflection isn't in the lit colour: with the
// Reflection Probes fallback the probes are off for the G-buffer pass, with the Cubemap fallback the scene has none.
CompositeTerms Terms(Varyings input)
{
    CompositeTerms terms = (CompositeTerms)0;
    uint2 pixel = (uint2)input.positionCS.xy;
    GBufferData gBuffer = UnpackGBuffers(pixel);
    if (IsBackground(gBuffer.depth))
        return terms;

    float3 positionWS = WorldPosition(pixel, gBuffer.depth);
    half3 viewDirection = normalize(_SSSR_CameraPosition.xyz - positionWS);
    BRDFData brdf = GBufferDataToBRDFData(gBuffer);
    half fresnel = Pow4(1.0 - saturate(dot(gBuffer.normalWS, viewDirection)));
    // SSAO as the deferred lights read it: sampled (it may be downsampled) and remapped by its intensity.
    float2 screenUV = input.positionCS.xy * _SSSR_ScreenSize.zw;
    half ssao = GetScreenSpaceAmbientOcclusion(screenUV).indirectAmbientOcclusion;

    terms.environmentBrdf = EnvironmentBRDFSpecular(brdf, fresnel);
    terms.occlusion = min(gBuffer.occlusion, ssao);
    terms.reflections = LOAD_TEXTURE2D_X(_SSSR_Reflections, Mirror(pixel)).rgb * _SSSR_Params.x;
    return terms;
}

#endif
