// FidelityFX for Unity: Stochastic Screen Space Reflections (AMD FidelityFX SSSR, with its reflections denoiser) on
// the shared core (ffxu_core.h).
//
// One SSSR context per view (camera), created for the view's size. The C# side (SSSRNative.cs) prepares top-down
// inputs and submits a frame per view; the render event dispatches SSSR on Unity's command list into the view's
// output, which the C# composite then applies.
#include "ffxu_core.h"

#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <vector>

#include <FidelityFX/host/ffx_sssr.h>

using namespace ffxu;

// ---------------------------------------------------------------------------------------------------------------------
// Structures shared with C# (SSSRNative.cs). Pointers first so both sides agree on padding; the C# side checks the
// size against SSSR_StructSize at startup.
// ---------------------------------------------------------------------------------------------------------------------

struct SSSRFrame
{
    void* color;         // this frame's lit colour (SRV)
    void* depth;         // device depth, R32F
    void* motionVectors; // previous minus current, in UV, V down (RG16F)
    void* normal;        // world normal in [-1, 1] (RGBA16F)
    void* roughness;     // perceptual roughness in R (R8)
    void* environment;   // the environment cubemap (Cubemap fallback; iblFactor >= 0)
    void* fallback;      // per-pixel fallback radiance (Reflection Probes fallback; iblFactor < 0), in the BRDF texture's
                         // slot, which SSSR's shaders otherwise don't read (patches/sssr-pixel-fallback.patch)
    void* output;        // the reflections (UAV, RGBA16F), cleared by the C# side before the dispatch

    float invViewProjection[16];
    float projection[16];
    float invProjection[16];
    float view[16];
    float invView[16];
    float prevViewProjection[16];

    float    motionVectorScale[2];
    float    iblFactor;
    float    temporalStabilityFactor;
    float    depthBufferThickness;
    float    roughnessThreshold;
    float    varianceThreshold;
    uint32_t maxTraversalIntersections;
    uint32_t minTraversalOccupancy;
    uint32_t mostDetailedMip;
    uint32_t samplesPerQuad;
    uint32_t temporalVarianceGuidedTracing;
    int32_t  viewId;
    int32_t  width;
    int32_t  height;
    int32_t  depthInverted;
};

namespace
{
constexpr int      kEventId    = 0x53535352; // "SSSR"
constexpr int      kMaxViews   = 1; // each costs the backend ~2 x 102,400 descriptors (ffxu_core.h)
constexpr uint32_t kFrameSlots = 16; // views with frames in flight

struct View
{
    int32_t          id = 0;
    bool             used = false;
    bool             created = false;
    int32_t          width = 0, height = 0;
    bool             depthInverted = false;
    FfxSssrContext*  context = nullptr; // ~0.5 MB, heap
};

std::mutex           s_Mutex;
View                 s_Views[kMaxViews];
std::vector<int32_t> s_ViewsToRelease;
SSSRFrame            s_Slots[kFrameSlots];
uint32_t             s_NextSlot = 0;
int32_t              s_Status = 0; // see SSSR_GetStatus

void DestroyView(View& view)
{
    if (view.created)
        ffxSssrContextDestroy(view.context);
    view.created = false;
}

View* EnsureView(const SSSRFrame& frame)
{
    View* view = nullptr;
    for (View& slot : s_Views)
        if (slot.used && slot.id == frame.viewId)
            view = &slot;
    for (int i = 0; i < kMaxViews && !view; ++i)
        if (!s_Views[i].used)
        {
            view = &s_Views[i];
            view->used = true;
            view->id = frame.viewId;
            if (!view->context)
                view->context = static_cast<FfxSssrContext*>(calloc(1, sizeof(FfxSssrContext)));
        }
    if (!view)
    {
        Log(kUnityLogTypeWarning, "SSSR: more than %d views; view %d gets no reflections", kMaxViews, frame.viewId);
        return nullptr;
    }
    bool inverted = frame.depthInverted != 0;
    if (view->created && view->width == frame.width && view->height == frame.height && view->depthInverted == inverted)
        return view;

    if (view->created)
        WaitForGpu();
    DestroyView(*view);

    FfxSssrContextDescription desc = {};
    desc.flags                      = inverted ? FFX_SSSR_ENABLE_DEPTH_INVERTED : 0;
    desc.renderSize                 = {(uint32_t)frame.width, (uint32_t)frame.height};
    desc.normalsHistoryBufferFormat = FFX_SURFACE_FORMAT_R16G16B16A16_FLOAT;
    desc.backendInterface           = s_Backend;
    FfxErrorCode error = ffxSssrContextCreate(view->context, &desc);
    if (error != FFX_OK)
    {
        Log(kUnityLogTypeError, "SSSR: ffxSssrContextCreate failed (0x%x)", (unsigned)error);
        s_Status = -3;
        return nullptr;
    }
    view->created       = true;
    view->width         = frame.width;
    view->height        = frame.height;
    view->depthInverted = inverted;
    return view;
}

void ReleaseViews()
{
    if (s_ViewsToRelease.empty())
        return;
    bool wait = false;
    for (int32_t id : s_ViewsToRelease)
        for (const View& view : s_Views)
            wait = wait || (view.used && view.id == id && view.created);
    if (wait)
        WaitForGpu();
    for (int32_t id : s_ViewsToRelease)
        for (View& view : s_Views)
            if (view.used && view.id == id)
            {
                DestroyView(view);
                view.used = false;
            }
    s_ViewsToRelease.clear();
}

void ExecuteFrame(const SSSRFrame& frame)
{
    if (!s_Device || s_Status < 0)
        return;
    View* view = EnsureView(frame);
    if (!view)
        return;

    void* inputs[] = {frame.color, frame.depth, frame.motionVectors, frame.normal, frame.roughness, frame.environment, frame.fallback};
    for (void* input : inputs)
        s_D3D12->RequestResourceState(static_cast<ID3D12Resource*>(input), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
    s_D3D12->RequestResourceState(static_cast<ID3D12Resource*>(frame.output), D3D12_RESOURCE_STATE_UNORDERED_ACCESS);

    UnityGraphicsD3D12RecordingState recording = {};
    if (!s_D3D12->CommandRecordingState(&recording) || !recording.commandList)
    {
        Log(kUnityLogTypeError, "SSSR: Unity's command list is not available");
        return;
    }

    FfxSssrDispatchDescription desc = {};
    desc.commandList        = ffxGetCommandListDX12(recording.commandList);
    desc.color              = TextureResource(frame.color, FFX_RESOURCE_STATE_COMPUTE_READ, L"SSSR Color");
    desc.depth              = TextureResource(frame.depth, FFX_RESOURCE_STATE_COMPUTE_READ, L"SSSR Depth");
    desc.motionVectors      = TextureResource(frame.motionVectors, FFX_RESOURCE_STATE_COMPUTE_READ, L"SSSR Motion Vectors");
    desc.normal             = TextureResource(frame.normal, FFX_RESOURCE_STATE_COMPUTE_READ, L"SSSR Normal");
    desc.materialParameters = TextureResource(frame.roughness, FFX_RESOURCE_STATE_COMPUTE_READ, L"SSSR Roughness");
    desc.environmentMap     = TextureResource(frame.environment, FFX_RESOURCE_STATE_COMPUTE_READ, L"SSSR Environment");
    desc.brdfTexture        = TextureResource(frame.fallback, FFX_RESOURCE_STATE_COMPUTE_READ, L"SSSR Pixel Fallback");
    desc.output             = TextureResource(frame.output, FFX_RESOURCE_STATE_UNORDERED_ACCESS, L"SSSR Output");
    memcpy(desc.invViewProjection, frame.invViewProjection, sizeof(desc.invViewProjection));
    memcpy(desc.projection, frame.projection, sizeof(desc.projection));
    memcpy(desc.invProjection, frame.invProjection, sizeof(desc.invProjection));
    memcpy(desc.view, frame.view, sizeof(desc.view));
    memcpy(desc.invView, frame.invView, sizeof(desc.invView));
    memcpy(desc.prevViewProjection, frame.prevViewProjection, sizeof(desc.prevViewProjection));
    desc.renderSize                           = {(uint32_t)frame.width, (uint32_t)frame.height};
    desc.motionVectorScale                    = {frame.motionVectorScale[0], frame.motionVectorScale[1]};
    desc.iblFactor                            = frame.iblFactor;
    desc.normalUnPackMul                      = 1.0f;
    desc.normalUnPackAdd                      = 0.0f;
    desc.roughnessChannel                     = 0;
    desc.isRoughnessPerceptual                = true;
    desc.temporalStabilityFactor              = frame.temporalStabilityFactor;
    desc.depthBufferThickness                 = frame.depthBufferThickness;
    desc.roughnessThreshold                   = frame.roughnessThreshold;
    desc.varianceThreshold                    = frame.varianceThreshold;
    desc.maxTraversalIntersections            = frame.maxTraversalIntersections;
    desc.minTraversalOccupancy                = frame.minTraversalOccupancy;
    desc.mostDetailedMip                      = frame.mostDetailedMip;
    desc.samplesPerQuad                       = frame.samplesPerQuad;
    desc.temporalVarianceGuidedTracingEnabled = frame.temporalVarianceGuidedTracing;

    int32_t timing = BeginTiming();
    Timestamp(recording.commandList, timing);
    FfxErrorCode error = ffxSssrContextDispatch(view->context, &desc);
    if (error != FFX_OK)
    {
        Log(kUnityLogTypeError, "SSSR: ffxSssrContextDispatch failed (0x%x)", (unsigned)error);
        s_Status = -4;
        return;
    }
    Timestamp(recording.commandList, timing < 0 ? -1 : timing + 1);
    EndTiming(recording.commandList, timing, kTimingSssr, kTimingSssr);
    s_Status = 1;
}

// -- device lifetime --------------------------------------------------------------------------------------------------

void Initialize()
{
    std::lock_guard<std::mutex> lock(s_Mutex);
    if (!s_Device)
    {
        s_Status = -1;
        return;
    }
    if (s_HighestShaderModel < D3D_SHADER_MODEL_6_2)
    {
        Log(kUnityLogTypeError, "SSSR: SSSR needs shader model 6.2");
        s_Status = -2;
        return;
    }
    s_Status = 0;
}

// The core has waited for the GPU.
void Shutdown()
{
    std::lock_guard<std::mutex> lock(s_Mutex);
    for (View& view : s_Views)
    {
        DestroyView(view);
        free(view.context);
        view = View{};
    }
    s_ViewsToRelease.clear();
}

void RenderEvent(void* data)
{
    std::lock_guard<std::mutex> lock(s_Mutex);
    ReleaseViews();
    ExecuteFrame(s_Slots[(uint32_t)(uintptr_t)data % kFrameSlots]);
}

} // namespace

extern const ffxu::Effect kSssrEffect = {kEventId, FFX_SSSR_CONTEXT_COUNT * kMaxViews, Initialize, Shutdown, RenderEvent};

// ---------------------------------------------------------------------------------------------------------------------
// Exports
// ---------------------------------------------------------------------------------------------------------------------

extern "C"
{

UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API SSSR_StructSize()
{
    return (int)sizeof(SSSRFrame);
}

UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API SSSR_GetEventId()
{
    return kEventId;
}

// 1: running, 0: waiting for the first frame, -1: not D3D12 / no device, -2: shader model below 6.2,
// -3: context creation failed, -4: a FidelityFX call failed (see the console).
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API SSSR_GetStatus()
{
    std::lock_guard<std::mutex> lock(s_Mutex);
    return s_Status;
}

// Copies the frame into a slot and returns the slot index, the render event's data.
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API SSSR_SubmitFrame(const SSSRFrame* frame)
{
    std::lock_guard<std::mutex> lock(s_Mutex);
    uint32_t index = s_NextSlot++ % kFrameSlots;
    s_Slots[index] = *frame;
    return (int)index;
}

// Frees a view's context at the start of the next render event (see BGI_ReleaseView for why not sooner).
UNITY_INTERFACE_EXPORT void UNITY_INTERFACE_API SSSR_ReleaseView(int viewId)
{
    std::lock_guard<std::mutex> lock(s_Mutex);
    s_ViewsToRelease.push_back(viewId);
}

// GPU time of the last timed frame's SSSR dispatches, in milliseconds, and their count.
UNITY_INTERFACE_EXPORT float UNITY_INTERFACE_API SSSR_GetGpuMs(int* dispatches)
{
    *dispatches = GpuEvents(kTimingSssr);
    return GpuMs(kTimingSssr);
}

} // extern "C"
