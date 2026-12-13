// FidelityFX for Unity: the native plugin's shared core (DX12, SDK 1.1.4).
//
// It owns what every effect shares: Unity's interfaces, the D3D12 device, one FidelityFX DX12 backend sized for every
// effect's contexts, GPU timing, the render event, and the plugin's load and device lifetime. Each effect (today
// Brixelizer GI, SSSR) lives in its own source file and plugs in through an Effect: its event id, its backend contexts
// and its device and render-event callbacks, listed in ffxu_core.cpp.
//
// Descriptor budget. The backend's shader-visible descriptor heap takes FFX_RING_BUFFER_DESCRIPTOR_COUNT (102,400)
// descriptors per effect context plus 65,536, and it shares the GPU with Unity's own heap. Measured on a GTX 980
// (2026-12-11): 5 contexts (~577,000 descriptors) work; 7 (~782,000) hang the GPU even though the heap is created; 13
// fail to create it (the SDK doesn't check, and the editor crashed); a backend per effect broke the frame too. So one
// backend and one view (camera) per effect: Brixelizer + Brixelizer GI + SSSR and its denoiser, 4 contexts (~475,000).
//
// Threading: Unity serializes device events and render events on its render thread. An effect's exports run on the
// main thread and only edit that effect's tables, under its own mutex; its render event does the FidelityFX work on
// Unity's command list.
#pragma once

#include <d3d12.h>
#include <dxgi.h>
#include <windows.h>

#include <cstdint>

#include "IUnityInterface.h"
#include "IUnityGraphics.h"
#include "IUnityGraphicsD3D12.h"
#include "IUnityLog.h"

#include <FidelityFX/host/backends/dx12/ffx_dx12.h>

namespace ffxu
{

// Valid between an effect's initialize and shutdown callbacks when the device is D3D12 (s_Device non-null).
extern IUnityGraphicsD3D12v8* s_D3D12;
extern ID3D12Device*          s_Device;
extern FfxInterface           s_Backend;
extern int32_t                s_HighestShaderModel; // D3D_SHADER_MODEL, e.g. 0x66; 0 without a D3D12 device

void Log(UnityLogType type, const char* format, ...);

// -- D3D12 helpers -------------------------------------------------------------------------------------------------
void            Release(ID3D12Resource*& resource);
ID3D12Resource* CreateBuffer(UINT64 size, const wchar_t* name); // UAV buffer, created and declared in COMMON
// Blocks until the GPU has finished every frame Unity has submitted. Used before destroying or replacing resources
// that earlier frames' commands may still be reading.
void WaitForGpu();

// -- FidelityFX resources ------------------------------------------------------------------------------------------
FfxResource TextureResource(void* resource, FfxResourceStates state, const wchar_t* name);
FfxResource BufferResource(ID3D12Resource* resource, FfxResourceStates state, FfxResourceUsage usage, const wchar_t* name);

// -- GPU timing ----------------------------------------------------------------------------------------------------
// A timed event writes three timestamps: BeginTiming's query at the start, query + 1 between its two intervals, and
// EndTiming's query + 2; EndTiming names the channel each interval counts towards. A frame's totals per channel are
// published once Unity's frame fence has passed it.
enum TimingChannel
{
    kTimingBrixelizerUpdate,
    kTimingBrixelizerGI,
    kTimingSssr,
    kTimingChannels
};
int32_t BeginTiming(); // the event's first query, or -1 when it isn't timed
void    Timestamp(ID3D12GraphicsCommandList* commandList, int32_t query);
void    EndTiming(ID3D12GraphicsCommandList* commandList, int32_t query, TimingChannel first, TimingChannel second);
float   GpuMs(TimingChannel channel);     // the last timed frame's total
int32_t GpuEvents(TimingChannel channel); // the last timed frame's event count

// -- effects -------------------------------------------------------------------------------------------------------
struct Effect
{
    int    eventId;  // the render event id the effect's C# side issues
    size_t contexts; // FidelityFX effect contexts it may create at once
    void (*initialize)(); // the device came up (s_Device null when it isn't D3D12 or the backend failed)
    void (*shutdown)();   // the device goes down; the GPU is idle
    void (*renderEvent)(void* data);
};

UnityRenderingEventAndData RenderEventFunc();

} // namespace ffxu
