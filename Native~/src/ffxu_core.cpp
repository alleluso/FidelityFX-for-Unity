// FidelityFX for Unity: the native plugin's shared core. See ffxu_core.h.
#include "ffxu_core.h"

#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <mutex>

// Effects: one Effect each, defined in the effect's source file.
extern const ffxu::Effect kBrixelizerGIEffect;
extern const ffxu::Effect kSssrEffect;

namespace ffxu
{

IUnityGraphicsD3D12v8* s_D3D12              = nullptr;
ID3D12Device*          s_Device             = nullptr;
FfxInterface           s_Backend{};
int32_t                s_HighestShaderModel = 0;

namespace
{

const Effect* const kEffects[] = {&kBrixelizerGIEffect, &kSssrEffect};

IUnityInterfaces* s_Interfaces     = nullptr;
IUnityGraphics*   s_Graphics       = nullptr;
IUnityLog*        s_Log            = nullptr;
void*             s_BackendScratch = nullptr;

// GPU timing: per frame in flight, each event's three timestamps and the channels of its two intervals, resolved into
// a persistently mapped readback buffer.
constexpr uint32_t kTimingFrames  = 4;  // frames in flight that can carry timings
constexpr uint32_t kTimingEvents  = 16; // timed events per frame
constexpr uint32_t kTimingQueries = kTimingFrames * kTimingEvents * 3;
struct TimingFrame
{
    UINT64   fence  = 0; // Unity's fence value that completes the frame; 0 when the record is free
    uint32_t events = 0;
    uint8_t  channels[kTimingEvents][2] = {};
};
ID3D12QueryHeap* s_TimingHeap     = nullptr;
ID3D12Resource*  s_TimingReadback = nullptr;
const UINT64*    s_TimingData     = nullptr;
double           s_TimestampMs    = 0.0; // milliseconds per timestamp tick
TimingFrame      s_TimingFrames[kTimingFrames];
uint32_t         s_TimingCurrent  = 0;
std::mutex       s_TimingMutex; // the published results, read from the main thread
float            s_GpuMs[kTimingChannels]     = {};
int32_t          s_GpuEvents[kTimingChannels] = {};

void CreateTiming()
{
    D3D12_QUERY_HEAP_DESC heapDesc = {};
    heapDesc.Type  = D3D12_QUERY_HEAP_TYPE_TIMESTAMP;
    heapDesc.Count = kTimingQueries;
    if (FAILED(s_Device->CreateQueryHeap(&heapDesc, IID_PPV_ARGS(&s_TimingHeap))))
        return;
    D3D12_HEAP_PROPERTIES heap = {};
    heap.Type = D3D12_HEAP_TYPE_READBACK;
    D3D12_RESOURCE_DESC desc = {};
    desc.Dimension        = D3D12_RESOURCE_DIMENSION_BUFFER;
    desc.Width            = kTimingQueries * sizeof(UINT64);
    desc.Height           = 1;
    desc.DepthOrArraySize = 1;
    desc.MipLevels        = 1;
    desc.SampleDesc.Count = 1;
    desc.Layout           = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
    void* data = nullptr;
    UINT64 frequency = 0;
    if (FAILED(s_Device->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_COPY_DEST, nullptr,
                                                 IID_PPV_ARGS(&s_TimingReadback))) ||
        FAILED(s_TimingReadback->Map(0, nullptr, &data)) || FAILED(s_D3D12->GetCommandQueue()->GetTimestampFrequency(&frequency)))
    {
        Log(kUnityLogTypeWarning, "FidelityFX: GPU timing is unavailable");
        return;
    }
    s_TimingData  = static_cast<const UINT64*>(data);
    s_TimestampMs = 1000.0 / (double)frequency;
}

void ReleaseTiming()
{
    if (s_TimingReadback && s_TimingData)
        s_TimingReadback->Unmap(0, nullptr);
    s_TimingData = nullptr;
    Release(s_TimingReadback);
    if (s_TimingHeap)
        s_TimingHeap->Release();
    s_TimingHeap = nullptr;
    for (TimingFrame& frame : s_TimingFrames)
        frame = TimingFrame{};
}

// Publishes the timings of the frames the GPU has finished.
void CollectTimings()
{
    if (!s_TimingData)
        return;
    UINT64 completed = s_D3D12->GetFrameFence()->GetCompletedValue();
    for (uint32_t i = 0; i < kTimingFrames; ++i)
    {
        TimingFrame& frame = s_TimingFrames[i];
        if (frame.fence == 0 || frame.fence > completed)
            continue;
        const UINT64* t = s_TimingData + i * kTimingEvents * 3;
        UINT64  ticks[kTimingChannels]  = {};
        int32_t events[kTimingChannels] = {};
        for (uint32_t e = 0; e < frame.events; ++e)
        {
            ticks[frame.channels[e][0]] += t[e * 3 + 1] - t[e * 3];
            ticks[frame.channels[e][1]] += t[e * 3 + 2] - t[e * 3 + 1];
            events[frame.channels[e][1]]++;
            if (frame.channels[e][0] != frame.channels[e][1])
                events[frame.channels[e][0]]++;
        }
        std::lock_guard<std::mutex> lock(s_TimingMutex);
        for (uint32_t c = 0; c < kTimingChannels; ++c)
        {
            s_GpuMs[c]     = (float)(ticks[c] * s_TimestampMs);
            s_GpuEvents[c] = events[c];
        }
        frame = TimingFrame{};
    }
}

// -- device lifetime --------------------------------------------------------------------------------------------------

void InitializeDevice()
{
    s_D3D12 = s_Interfaces->Get<IUnityGraphicsD3D12v8>();
    if (!s_D3D12)
    {
        Log(kUnityLogTypeError, "FidelityFX: IUnityGraphicsD3D12v8 is not available");
        return;
    }
    ID3D12Device* device = s_D3D12->GetDevice();

    D3D12_FEATURE_DATA_SHADER_MODEL shaderModel = {D3D_SHADER_MODEL_6_6};
    if (FAILED(device->CheckFeatureSupport(D3D12_FEATURE_SHADER_MODEL, &shaderModel, sizeof(shaderModel))))
        shaderModel.HighestShaderModel = D3D_SHADER_MODEL_5_1;
    s_HighestShaderModel = (int32_t)shaderModel.HighestShaderModel;
    Log(kUnityLogTypeLog, "FidelityFX: device reports shader model %d.%d", s_HighestShaderModel >> 4, s_HighestShaderModel & 0xf);

    // Our FidelityFX work is recorded on Unity's command list and changes its descriptor heaps and root signature.
    UnityD3D12PluginEventConfig config = {};
    config.graphicsQueueAccess              = kUnityD3D12GraphicsQueueAccess_DontCare;
    config.flags                            = kUnityD3D12EventConfigFlag_ModifiesCommandBuffersState;
    config.ensureActiveRenderTextureIsBound = false;
    size_t contexts = 0;
    for (const Effect* effect : kEffects)
    {
        s_D3D12->ConfigureEvent(effect->eventId, &config);
        contexts += effect->contexts;
    }

    const size_t scratchSize = ffxGetScratchMemorySizeDX12(contexts);
    s_BackendScratch = calloc(1, scratchSize);
    if (ffxGetInterfaceDX12(&s_Backend, ffxGetDeviceDX12(device), s_BackendScratch, scratchSize, contexts) != FFX_OK)
    {
        Log(kUnityLogTypeError, "FidelityFX: could not create the FidelityFX DX12 backend");
        return;
    }
    s_Device = device;
    CreateTiming();
}

void ShutdownDevice()
{
    if (s_Device)
        WaitForGpu();
    for (const Effect* effect : kEffects)
        effect->shutdown();
    ReleaseTiming();
    free(s_BackendScratch);
    s_BackendScratch     = nullptr;
    s_Backend            = FfxInterface{};
    s_Device             = nullptr;
    s_D3D12              = nullptr;
    s_HighestShaderModel = 0;
}

void UNITY_INTERFACE_API OnGraphicsDeviceEvent(UnityGfxDeviceEventType eventType)
{
    if (eventType == kUnityGfxDeviceEventInitialize)
    {
        if (s_Graphics->GetRenderer() == kUnityGfxRendererD3D12)
            InitializeDevice();
        for (const Effect* effect : kEffects)
            effect->initialize();
    }
    else if (eventType == kUnityGfxDeviceEventShutdown)
    {
        ShutdownDevice();
    }
}

void UNITY_INTERFACE_API OnRenderEvent(int eventId, void* data)
{
    if (!s_Device)
        return;
    CollectTimings();
    for (const Effect* effect : kEffects)
        if (effect->eventId == eventId)
            effect->renderEvent(data);
}

} // namespace

// -- logging and helpers ----------------------------------------------------------------------------------------------

void Log(UnityLogType type, const char* format, ...)
{
    char message[1024];
    va_list args;
    va_start(args, format);
    vsnprintf(message, sizeof(message), format, args);
    va_end(args);
    if (s_Log)
        s_Log->Log(type, message, "FidelityFX", 0);
}

void Release(ID3D12Resource*& resource)
{
    if (resource)
        resource->Release();
    resource = nullptr;
}

ID3D12Resource* CreateBuffer(UINT64 size, const wchar_t* name)
{
    D3D12_HEAP_PROPERTIES heap = {};
    heap.Type = D3D12_HEAP_TYPE_DEFAULT;
    D3D12_RESOURCE_DESC desc = {};
    desc.Dimension        = D3D12_RESOURCE_DIMENSION_BUFFER;
    desc.Width            = size;
    desc.Height           = 1;
    desc.DepthOrArraySize = 1;
    desc.MipLevels        = 1;
    desc.Format           = DXGI_FORMAT_UNKNOWN;
    desc.SampleDesc.Count = 1;
    desc.Layout           = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
    desc.Flags            = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
    ID3D12Resource* resource = nullptr;
    // Buffers are always created in COMMON (they promote and decay implicitly), so that's the state we declare.
    if (FAILED(s_Device->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_COMMON, nullptr,
                                                 IID_PPV_ARGS(&resource))))
    {
        Log(kUnityLogTypeError, "FidelityFX: could not create a %llu byte buffer", (unsigned long long)size);
        return nullptr;
    }
    resource->SetName(name);
    return resource;
}

void WaitForGpu()
{
    ID3D12Fence* fence  = s_D3D12->GetFrameFence();
    UINT64       target = s_D3D12->GetNextFrameFenceValue() - 1;
    if (fence->GetCompletedValue() >= target)
        return;
    HANDLE event = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    fence->SetEventOnCompletion(target, event);
    WaitForSingleObject(event, INFINITE);
    CloseHandle(event);
}

FfxResource TextureResource(void* resource, FfxResourceStates state, const wchar_t* name)
{
    if (!resource)
        return FfxResource{};
    auto* d3d = static_cast<ID3D12Resource*>(resource);
    return ffxGetResourceDX12(d3d, ffxGetResourceDescriptionDX12(d3d), name, state);
}

FfxResource BufferResource(ID3D12Resource* resource, FfxResourceStates state, FfxResourceUsage usage, const wchar_t* name)
{
    FfxResourceDescription desc = {};
    desc.type   = FFX_RESOURCE_TYPE_BUFFER;
    desc.format = FFX_SURFACE_FORMAT_UNKNOWN;
    desc.size   = (uint32_t)resource->GetDesc().Width;
    desc.stride = sizeof(uint32_t);
    desc.usage  = usage;
    return ffxGetResourceDX12(resource, desc, name, state);
}

// -- GPU timing -------------------------------------------------------------------------------------------------------

int32_t BeginTiming()
{
    if (!s_TimingData)
        return -1;
    UINT64       fence   = s_D3D12->GetNextFrameFenceValue();
    TimingFrame* current = &s_TimingFrames[s_TimingCurrent];
    if (current->fence != fence)
    {
        uint32_t next = (s_TimingCurrent + 1) % kTimingFrames;
        if (s_TimingFrames[next].fence != 0)
            return -1;
        s_TimingCurrent = next;
        current         = &s_TimingFrames[next];
        current->fence  = fence;
        current->events = 0;
    }
    if (current->events == kTimingEvents)
        return -1;
    return (int32_t)((s_TimingCurrent * kTimingEvents + current->events) * 3);
}

void Timestamp(ID3D12GraphicsCommandList* commandList, int32_t query)
{
    if (query >= 0)
        commandList->EndQuery(s_TimingHeap, D3D12_QUERY_TYPE_TIMESTAMP, (UINT)query);
}

void EndTiming(ID3D12GraphicsCommandList* commandList, int32_t query, TimingChannel first, TimingChannel second)
{
    if (query < 0)
        return;
    commandList->EndQuery(s_TimingHeap, D3D12_QUERY_TYPE_TIMESTAMP, (UINT)query + 2);
    commandList->ResolveQueryData(s_TimingHeap, D3D12_QUERY_TYPE_TIMESTAMP, (UINT)query, 3, s_TimingReadback,
                                  (UINT64)query * sizeof(UINT64));
    TimingFrame& frame = s_TimingFrames[s_TimingCurrent];
    frame.channels[frame.events][0] = (uint8_t)first;
    frame.channels[frame.events][1] = (uint8_t)second;
    frame.events++;
}

float GpuMs(TimingChannel channel)
{
    std::lock_guard<std::mutex> lock(s_TimingMutex);
    return s_GpuMs[channel];
}

int32_t GpuEvents(TimingChannel channel)
{
    std::lock_guard<std::mutex> lock(s_TimingMutex);
    return s_GpuEvents[channel];
}

UnityRenderingEventAndData RenderEventFunc()
{
    return OnRenderEvent;
}

} // namespace ffxu

// ---------------------------------------------------------------------------------------------------------------------
// Plugin lifetime
// ---------------------------------------------------------------------------------------------------------------------

extern "C"
{

void UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API UnityPluginLoad(IUnityInterfaces* interfaces)
{
    ffxu::s_Interfaces = interfaces;
    ffxu::s_Graphics   = interfaces->Get<IUnityGraphics>();
    ffxu::s_Log        = interfaces->Get<IUnityLog>();
    ffxu::s_Graphics->RegisterDeviceEventCallback(ffxu::OnGraphicsDeviceEvent);
    // The device may already exist when the plugin is loaded lazily.
    ffxu::OnGraphicsDeviceEvent(kUnityGfxDeviceEventInitialize);
}

void UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API UnityPluginUnload()
{
    ffxu::s_Graphics->UnregisterDeviceEventCallback(ffxu::OnGraphicsDeviceEvent);
    ffxu::OnGraphicsDeviceEvent(kUnityGfxDeviceEventShutdown);
}

// The render event every effect issues (with its own event id): it routes to the effect.
UNITY_INTERFACE_EXPORT UnityRenderingEventAndData UNITY_INTERFACE_API FFXU_GetRenderEventFunc()
{
    return ffxu::RenderEventFunc();
}

// The device's highest shader model as D3D_SHADER_MODEL (0x66 for 6.6), or 0 without a D3D12 device and backend.
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API FFXU_GetShaderModel()
{
    return ffxu::s_Device ? ffxu::s_HighestShaderModel : 0;
}

} // extern "C"
