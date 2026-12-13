// FidelityFX for Unity: Brixelizer GI (AMD FidelityFX Brixelizer and Brixelizer GI) on the shared core (ffxu_core.h).
//
// Threading: the C# side calls the BGI_* functions on the main thread. They only edit the tables below, under
// s_Mutex. All FidelityFX work happens on Unity's render thread, in the effect's render event, recorded onto Unity's
// own command list (IUnityGraphicsD3D12v8::CommandRecordingState). Unity-owned resources are brought into the states
// we declare to FidelityFX with RequestResourceState; FidelityFX returns every external resource to its declared state
// at the end of each dispatch, so Unity's state tracking stays correct without NotifyResourceState.
#include "ffxu_core.h"

#include <cmath>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <vector>

#include <FidelityFX/host/ffx_brixelizer.h>
#include <FidelityFX/host/ffx_brixelizergi.h>

using namespace ffxu;

// ---------------------------------------------------------------------------------------------------------------------
// Structures shared with C# (BrixelizerGINative.cs). Pointers first so both sides agree on padding; the C# side checks
// the sizes against BGI_StructSize at startup.
// ---------------------------------------------------------------------------------------------------------------------

struct BGISettings
{
    float    voxelSize;          // Edge of a cascade-0 voxel in world units. A voxel holds an 8^3 SDF brick.
    float    cascadeRatio;       // Voxel size ratio between consecutive cascades.
    int32_t  cascadeCount;       // 1..8 (each cascade uses a static, a dynamic and a merged slot of the 24).
    uint32_t maxReferences;      // Triangle-voxel references per update.
    uint32_t triangleSwapSize;   // Bytes of triangle swap space per update.
    uint32_t maxBricksPerBake;   // Bricks baked per update.
    int32_t  internalResolution; // FfxBrixelizerGIInternalResolution
    int32_t  depthInverted;
    int32_t  disableSpecular;
};

struct BGIInstanceDesc
{
    float    aabbMin[3];
    float    aabbMax[3];
    float    transform[12];      // object to world, 3x4 row major
    int32_t  vertexBuffer;       // BGI_RegisterBuffer handle
    uint32_t vertexOffset;       // bytes
    uint32_t vertexStride;       // bytes
    uint32_t vertexCount;
    int32_t  vertexHalf;         // 0: float3 positions, 1: half4 positions
    int32_t  indexBuffer;        // BGI_RegisterBuffer handle
    uint32_t indexOffset;        // bytes
    uint32_t triangleCount;
    int32_t  index16;
};

enum BGIDebugMode
{
    BGI_DEBUG_NONE = 0,
    BGI_DEBUG_SDF_DISTANCE,
    BGI_DEBUG_SDF_UVW,
    BGI_DEBUG_SDF_ITERATIONS,
    BGI_DEBUG_SDF_GRADIENT,
    BGI_DEBUG_SDF_BRICK_ID,
    BGI_DEBUG_SDF_CASCADE_ID,
    BGI_DEBUG_RADIANCE_CACHE,
    BGI_DEBUG_IRRADIANCE_CACHE,
};

struct BGIFrame
{
    // ID3D12Resource* of Unity textures.
    void* depth;            // R32 float, device depth
    void* historyDepth;
    void* normal;           // RGBA16 float, world normal in [-1, 1]
    void* historyNormal;
    void* roughness;        // R8 unorm, perceptual roughness
    void* motionVectors;    // RG16 float
    void* prevLitOutput;    // RGBA16 float, last frame's lit opaque colour
    void* noise;            // RG8 unorm, 128x128 blue noise
    void* environment;      // RGBA16 float cubemap
    void* diffuseGI;        // RGBA16 float UAV
    void* specularGI;       // RGBA16 float UAV
    void* debugOutput;      // RGBA16 float UAV, used when debugMode != NONE

    // Matrices as Unity's Matrix4x4 lays them out (column major, column vectors). Read as FidelityFX's "row major"
    // arrays these are the transposes, i.e. the row-vector form FidelityFX multiplies with.
    float view[16];
    float projection[16];   // GPU projection (flipped for render textures, reversed Z)
    float prevView[16];
    float prevProjection[16];
    float inverseView[16];
    float inverseProjection[16];

    float cameraPosition[3];
    float sdfCenter[3];
    float motionVectorScale[2];

    float rayPushoff;
    float sdfSolveEpsilon;
    float specularRayPushoff;
    float specularSdfSolveEpsilon;
    float tMin;
    float tMax;
    float roughnessThreshold;
    float environmentIntensity;

    int32_t debugMode;      // BGIDebugMode

    int32_t viewId;           // one Brixelizer GI context and history per view (camera)
    int32_t displayWidth;
    int32_t displayHeight;
    int32_t updateBrixelizer; // the frame's first view updates the shared distance field
};

struct BGIStats
{
    int32_t  status;            // 1 running, 0 not started, negative: see BGI_GetStatus
    int32_t  highestShaderModel; // e.g. 0x66
    uint32_t freeBricks;
    uint32_t staticTriangles;
    uint32_t staticReferences;
    uint32_t staticBricks;
    uint32_t dynamicTriangles;
    uint32_t dynamicReferences;
    uint32_t dynamicBricks;
    uint32_t scratchBytes;
    int32_t  bufferCount;
    int32_t  instanceCount;
    float    gpuUpdateMs;    // GPU time of the last timed frame's distance field update
    float    gpuGIMs;        // GPU time of the last timed frame's Brixelizer GI dispatches, all views
    int32_t  gpuDispatches;  // Brixelizer GI dispatches in that frame
};

// ---------------------------------------------------------------------------------------------------------------------
// State
// ---------------------------------------------------------------------------------------------------------------------

namespace
{
constexpr int      kEventId        = 0x42474931; // "BGI1"
constexpr uint32_t kFrameSlots     = 64; // views x dispatches per frame, with frames in flight
constexpr uint32_t kNoFfxIndex     = 0xffffffffu;
constexpr int      kMaxViews       = 1; // each costs the backend ~102,400 descriptors (ffxu_core.h)


std::mutex s_Mutex;

struct Buffer
{
    ID3D12Resource* resource = nullptr; // null when the slot is free
    uint32_t        ffxIndex = kNoFfxIndex;
};

struct Instance
{
    BGIInstanceDesc         desc{};
    bool                    used = false;
    FfxBrixelizerInstanceID id   = FFX_BRIXELIZER_INVALID_ID;
};

struct FrameSlot
{
    BGIFrame                     frame{};
    std::vector<BGIInstanceDesc> dynamics;
};

std::vector<Buffer>                  s_Buffers;
std::vector<Instance>                s_Instances;
std::vector<uint32_t>                s_BuffersToUnregister;   // FidelityFX buffer indices
std::vector<FfxBrixelizerInstanceID> s_InstancesToDelete;
FrameSlot                            s_Slots[kFrameSlots];
uint32_t                             s_NextSlot = 0;

BGISettings s_Settings{};
bool        s_HaveSettings = false;
bool        s_BrixelizerDirty = true;
uint32_t    s_GISettingsVersion = 1; // bumped when a setting every view's context depends on changes

// A view's Brixelizer GI context: its screen probes, caches and history are per view.
struct View
{
    int32_t                 id = 0;
    bool                    used = false;
    bool                    created = false;
    int32_t                 width = 0, height = 0;
    uint32_t                settingsVersion = 0;
    FfxBrixelizerGIContext* context = nullptr; // ~0.8 MB, heap
};
View                 s_Views[kMaxViews];
std::vector<int32_t> s_ViewsToRelease;

int32_t s_Status = 0; // see BGI_GetStatus

// FidelityFX
FfxBrixelizerContextDescription       s_BrixelizerDesc{};
FfxBrixelizerContext*                 s_Brixelizer = nullptr;     // ~23 MB, heap
FfxBrixelizerBakedUpdateDescription*  s_Baked = nullptr;          // ~8 MB, heap
bool                                  s_BrixelizerCreated = false;
FfxBrixelizerGIDispatchDescription    s_GIDesc{};
FfxBrixelizerGIDebugDescription       s_GIDebugDesc{};
FfxBrixelizerUpdateDescription        s_UpdateDesc{};
FfxBrixelizerDebugVisualizationDescription s_SdfDebugDesc{};
FfxBrixelizerStats                    s_FfxStats{};
uint32_t                              s_FrameIndex = 0;
std::vector<FfxBrixelizerInstanceDescription> s_FfxInstanceDescs;
std::vector<FfxBrixelizerInstanceID*>         s_FfxInstanceIdTargets;

// Resources Brixelizer leaves to the caller.
ID3D12Resource* s_SdfAtlas = nullptr;
ID3D12Resource* s_BrickAABBs = nullptr;
ID3D12Resource* s_CascadeAABBTrees[FFX_BRIXELIZER_MAX_CASCADES] = {};
ID3D12Resource* s_CascadeBrickMaps[FFX_BRIXELIZER_MAX_CASCADES] = {};
ID3D12Resource* s_Scratch = nullptr;
size_t          s_ScratchSize = 0;
uint32_t        s_ScratchLimits[3] = {}; // the maxReferences, triangleSwapSize and maxBricksPerBake it was sized for

// -- errors ---------------------------------------------------------------------------------------------------------

#define BGI_CHECK(call)                                                                                                \
    do                                                                                                                 \
    {                                                                                                                  \
        FfxErrorCode bgiError = (call);                                                                                \
        if (bgiError != FFX_OK)                                                                                        \
        {                                                                                                              \
            Log(kUnityLogTypeError, "BrixelizerGI: %s failed (0x%x)", #call, (unsigned)bgiError);                      \
            return false;                                                                                              \
        }                                                                                                              \
    } while (0)

// -- D3D12 helpers ----------------------------------------------------------------------------------------------------

ID3D12Resource* CreateSdfAtlas()
{
    D3D12_HEAP_PROPERTIES heap = {};
    heap.Type = D3D12_HEAP_TYPE_DEFAULT;
    D3D12_RESOURCE_DESC desc = {};
    desc.Dimension        = D3D12_RESOURCE_DIMENSION_TEXTURE3D;
    desc.Width            = FFX_BRIXELIZER_STATIC_CONFIG_SDF_ATLAS_SIZE;
    desc.Height           = FFX_BRIXELIZER_STATIC_CONFIG_SDF_ATLAS_SIZE;
    desc.DepthOrArraySize = FFX_BRIXELIZER_STATIC_CONFIG_SDF_ATLAS_SIZE;
    desc.MipLevels        = 1;
    desc.Format           = DXGI_FORMAT_R8_UNORM;
    desc.SampleDesc.Count = 1;
    desc.Flags            = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
    ID3D12Resource* resource = nullptr;
    if (FAILED(s_Device->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_UNORDERED_ACCESS,
                                                 nullptr, IID_PPV_ARGS(&resource))))
    {
        Log(kUnityLogTypeError, "BrixelizerGI: could not create the SDF atlas");
        return nullptr;
    }
    resource->SetName(L"Brixelizer SDF Atlas");
    return resource;
}

// -- FidelityFX resources -------------------------------------------------------------------------------------------

void FillBrixelizerResources(FfxResource& sdfAtlas, FfxResource& brickAABBs, FfxResource* aabbTrees, FfxResource* brickMaps)
{
    sdfAtlas   = TextureResource(s_SdfAtlas, FFX_RESOURCE_STATE_UNORDERED_ACCESS, L"Brixelizer SDF Atlas");
    brickAABBs = BufferResource(s_BrickAABBs, FFX_RESOURCE_STATE_COMMON, FFX_RESOURCE_USAGE_UAV, L"Brixelizer Brick AABBs");
    for (uint32_t i = 0; i < FFX_BRIXELIZER_MAX_CASCADES; ++i)
    {
        aabbTrees[i] = BufferResource(s_CascadeAABBTrees[i], FFX_RESOURCE_STATE_COMMON, FFX_RESOURCE_USAGE_UAV, L"Brixelizer Cascade AABB Tree");
        brickMaps[i] = BufferResource(s_CascadeBrickMaps[i], FFX_RESOURCE_STATE_COMMON, FFX_RESOURCE_USAGE_UAV, L"Brixelizer Cascade Brick Map");
    }
}

bool CreateBrixelizerResources()
{
    if (s_SdfAtlas)
        return true;
    s_SdfAtlas   = CreateSdfAtlas();
    s_BrickAABBs = CreateBuffer(FFX_BRIXELIZER_BRICK_AABBS_SIZE, L"Brixelizer Brick AABBs");
    bool ok      = s_SdfAtlas && s_BrickAABBs;
    for (uint32_t i = 0; i < FFX_BRIXELIZER_MAX_CASCADES; ++i)
    {
        s_CascadeAABBTrees[i] = CreateBuffer(FFX_BRIXELIZER_CASCADE_AABB_TREE_SIZE, L"Brixelizer Cascade AABB Tree");
        s_CascadeBrickMaps[i] = CreateBuffer(FFX_BRIXELIZER_CASCADE_BRICK_MAP_SIZE, L"Brixelizer Cascade Brick Map");
        ok = ok && s_CascadeAABBTrees[i] && s_CascadeBrickMaps[i];
    }
    return ok;
}

void ReleaseBrixelizerResources()
{
    Release(s_SdfAtlas);
    Release(s_BrickAABBs);
    for (uint32_t i = 0; i < FFX_BRIXELIZER_MAX_CASCADES; ++i)
    {
        Release(s_CascadeAABBTrees[i]);
        Release(s_CascadeBrickMaps[i]);
    }
    Release(s_Scratch);
    s_ScratchSize = 0;
}

// -- contexts ---------------------------------------------------------------------------------------------------------

void DestroyView(View& view)
{
    if (view.created)
        ffxBrixelizerGIContextDestroy(view.context);
    view.created = false;
}

void DestroyBrixelizer()
{
    // The views' radiance and irradiance caches are per brick of this context.
    for (View& view : s_Views)
        DestroyView(view);
    if (s_BrixelizerCreated)
        ffxBrixelizerContextDestroy(s_Brixelizer);
    s_BrixelizerCreated = false;
    // The context owned the FidelityFX buffer indices and instance IDs: everything is registered again on the next
    // update, and pending removals refer to the old context.
    for (Buffer& buffer : s_Buffers)
        buffer.ffxIndex = kNoFfxIndex;
    for (Instance& instance : s_Instances)
        instance.id = FFX_BRIXELIZER_INVALID_ID;
    s_BuffersToUnregister.clear();
    s_InstancesToDelete.clear();
}

bool CreateBrixelizer()
{
    if (!CreateBrixelizerResources())
        return false;

    s_BrixelizerDesc = {};
    s_BrixelizerDesc.numCascades = (uint32_t)s_Settings.cascadeCount;
    s_BrixelizerDesc.flags = (FfxBrixelizerContextFlags)(FFX_BRIXELIZER_CONTEXT_FLAG_DEBUG_CONTEXT_READBACK_BUFFERS |
                                                         FFX_BRIXELIZER_CONTEXT_FLAG_DEBUG_CASCADE_READBACK_BUFFERS);
    float voxelSize = s_Settings.voxelSize;
    for (int i = 0; i < s_Settings.cascadeCount; ++i)
    {
        s_BrixelizerDesc.cascadeDescs[i].flags     = (FfxBrixelizerCascadeFlag)(FFX_BRIXELIZER_CASCADE_STATIC | FFX_BRIXELIZER_CASCADE_DYNAMIC);
        s_BrixelizerDesc.cascadeDescs[i].voxelSize = voxelSize;
        voxelSize *= s_Settings.cascadeRatio;
    }
    s_BrixelizerDesc.backendInterface = s_Backend;
    BGI_CHECK(ffxBrixelizerContextCreate(&s_BrixelizerDesc, s_Brixelizer));
    s_BrixelizerCreated = true;
    return true;
}

bool EnsureBrixelizer()
{
    if (!s_BrixelizerDirty)
        return true;
    bool anyView = false;
    for (const View& view : s_Views)
        anyView = anyView || view.created;
    if (s_BrixelizerCreated || anyView)
        WaitForGpu();
    DestroyBrixelizer();
    s_BrixelizerDirty = false;
    if (CreateBrixelizer())
        return true;
    s_Status = -3;
    return false;
}

// The view's slot with a context for its size and the current settings, or null when all slots are taken.
View* EnsureView(int32_t id, int32_t width, int32_t height)
{
    View* view = nullptr;
    for (View& slot : s_Views)
        if (slot.used && slot.id == id)
            view = &slot;
    for (int i = 0; i < kMaxViews && !view; ++i)
        if (!s_Views[i].used)
        {
            view = &s_Views[i];
            view->used = true;
            view->id = id;
            if (!view->context)
                view->context = static_cast<FfxBrixelizerGIContext*>(calloc(1, sizeof(FfxBrixelizerGIContext)));
        }
    if (!view)
    {
        Log(kUnityLogTypeWarning, "BrixelizerGI: more than %d views; view %d gets no GI", kMaxViews, id);
        return nullptr;
    }
    if (view->created && view->width == width && view->height == height && view->settingsVersion == s_GISettingsVersion)
        return view;

    if (view->created)
        WaitForGpu();
    DestroyView(*view);

    FfxBrixelizerGIContextDescription desc = {};
    uint32_t flags = 0;
    if (s_Settings.depthInverted)
        flags |= FFX_BRIXELIZER_GI_FLAG_DEPTH_INVERTED;
    if (s_Settings.disableSpecular)
        flags |= FFX_BRIXELIZER_GI_FLAG_DISABLE_SPECULAR;
    desc.flags              = (FfxBrixelizerGIFlags)flags;
    desc.internalResolution = (FfxBrixelizerGIInternalResolution)s_Settings.internalResolution;
    desc.displaySize        = {(uint32_t)width, (uint32_t)height};
    desc.backendInterface   = s_Backend;
    FfxErrorCode error = ffxBrixelizerGIContextCreate(view->context, &desc);
    if (error != FFX_OK)
    {
        Log(kUnityLogTypeError, "BrixelizerGI: ffxBrixelizerGIContextCreate failed (0x%x)", (unsigned)error);
        s_Status = -3;
        return nullptr;
    }
    view->created         = true;
    view->width           = width;
    view->height          = height;
    view->settingsVersion = s_GISettingsVersion;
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

// -- scene tables -----------------------------------------------------------------------------------------------------

bool ToFfxInstance(const BGIInstanceDesc& in, bool dynamic, FfxBrixelizerInstanceDescription& out)
{
    if (in.vertexBuffer < 0 || in.vertexBuffer >= (int)s_Buffers.size() || in.indexBuffer < 0 || in.indexBuffer >= (int)s_Buffers.size())
        return false;
    const Buffer& vb = s_Buffers[in.vertexBuffer];
    const Buffer& ib = s_Buffers[in.indexBuffer];
    if (vb.ffxIndex == kNoFfxIndex || ib.ffxIndex == kNoFfxIndex)
        return false;

    out = {};
    out.maxCascade = (uint32_t)s_Settings.cascadeCount - 1; // unused by SDK 1.1.4
    memcpy(out.aabb.min, in.aabbMin, sizeof(out.aabb.min));
    memcpy(out.aabb.max, in.aabbMax, sizeof(out.aabb.max));
    memcpy(out.transform, in.transform, sizeof(out.transform));
    out.indexFormat        = in.index16 ? FFX_INDEX_TYPE_UINT16 : FFX_INDEX_TYPE_UINT32;
    out.indexBuffer        = ib.ffxIndex;
    out.indexBufferOffset  = in.indexOffset;
    out.triangleCount      = in.triangleCount;
    out.vertexBuffer       = vb.ffxIndex;
    out.vertexStride       = in.vertexStride;
    out.vertexBufferOffset = in.vertexOffset;
    out.vertexCount        = in.vertexCount;
    out.vertexFormat       = in.vertexHalf ? FFX_SURFACE_FORMAT_R16G16B16A16_FLOAT : FFX_SURFACE_FORMAT_R32G32B32_FLOAT;
    out.flags              = dynamic ? FFX_BRIXELIZER_INSTANCE_FLAG_DYNAMIC : FFX_BRIXELIZER_INSTANCE_FLAG_NONE;
    return true;
}

// Applies the main thread's changes to the Brixelizer context, in dependency order: instances go before the buffers
// they read, buffers are registered before the instances that read them.
bool SyncScene(const FrameSlot& slot)
{
    if (!s_InstancesToDelete.empty())
    {
        BGI_CHECK(ffxBrixelizerDeleteInstances(s_Brixelizer, s_InstancesToDelete.data(), (uint32_t)s_InstancesToDelete.size()));
        s_InstancesToDelete.clear();
    }
    if (!s_BuffersToUnregister.empty())
    {
        BGI_CHECK(ffxBrixelizerUnregisterBuffers(s_Brixelizer, s_BuffersToUnregister.data(), (uint32_t)s_BuffersToUnregister.size()));
        s_BuffersToUnregister.clear();
    }

    std::vector<FfxBrixelizerBufferDescription> bufferDescs;
    for (Buffer& buffer : s_Buffers)
    {
        if (!buffer.resource || buffer.ffxIndex != kNoFfxIndex)
            continue;
        FfxBrixelizerBufferDescription desc = {};
        desc.buffer   = BufferResource(buffer.resource, FFX_RESOURCE_STATE_GENERIC_READ, FFX_RESOURCE_USAGE_READ_ONLY, L"Mesh Buffer");
        desc.outIndex = &buffer.ffxIndex;
        bufferDescs.push_back(desc);
    }
    if (!bufferDescs.empty())
        BGI_CHECK(ffxBrixelizerRegisterBuffers(s_Brixelizer, bufferDescs.data(), (uint32_t)bufferDescs.size()));

    s_FfxInstanceDescs.clear();
    for (Instance& instance : s_Instances)
    {
        if (!instance.used || instance.id != FFX_BRIXELIZER_INVALID_ID)
            continue;
        FfxBrixelizerInstanceDescription desc;
        if (!ToFfxInstance(instance.desc, false, desc))
            continue;
        desc.outInstanceID = &instance.id;
        s_FfxInstanceDescs.push_back(desc);
    }
    for (const BGIInstanceDesc& dynamic : slot.dynamics)
    {
        FfxBrixelizerInstanceDescription desc;
        if (ToFfxInstance(dynamic, true, desc))
            s_FfxInstanceDescs.push_back(desc);
    }
    if (!s_FfxInstanceDescs.empty())
        BGI_CHECK(ffxBrixelizerCreateInstances(s_Brixelizer, s_FfxInstanceDescs.data(), (uint32_t)s_FfxInstanceDescs.size()));
    return true;
}

// -- frame ------------------------------------------------------------------------------------------------------------

void RequestMeshBufferStates()
{
    // Unity keeps mesh buffers in (or promotes them to) GENERIC_READ, which includes the compute read Brixelizer's
    // voxelizer needs.
    for (const Buffer& buffer : s_Buffers)
        if (buffer.resource)
            s_D3D12->RequestResourceState(buffer.resource, D3D12_RESOURCE_STATE_GENERIC_READ);
}

void RequestTextureStates(const BGIFrame& frame)
{
    void* inputs[] = {frame.depth, frame.historyDepth, frame.normal, frame.historyNormal, frame.roughness,
                      frame.motionVectors, frame.prevLitOutput, frame.noise, frame.environment};
    for (void* input : inputs)
        s_D3D12->RequestResourceState(static_cast<ID3D12Resource*>(input), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);

    s_D3D12->RequestResourceState(static_cast<ID3D12Resource*>(frame.diffuseGI), D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
    s_D3D12->RequestResourceState(static_cast<ID3D12Resource*>(frame.specularGI), D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
    if (frame.debugMode != BGI_DEBUG_NONE)
        s_D3D12->RequestResourceState(static_cast<ID3D12Resource*>(frame.debugOutput), D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
}

uint32_t MergedCascade(int index)
{
    // ffxBrixelizerContextCreate lays the cascades out as static [0, n), dynamic [n, 2n), merged [2n, 3n).
    return 2u * (uint32_t)s_Settings.cascadeCount + (uint32_t)index;
}

bool UpdateBrixelizer(const BGIFrame& frame, ID3D12GraphicsCommandList* commandList)
{
    s_UpdateDesc = {};
    FfxResource aabbTrees[FFX_BRIXELIZER_MAX_CASCADES];
    FfxResource brickMaps[FFX_BRIXELIZER_MAX_CASCADES];
    FillBrixelizerResources(s_UpdateDesc.resources.sdfAtlas, s_UpdateDesc.resources.brickAABBs, aabbTrees, brickMaps);
    for (uint32_t i = 0; i < FFX_BRIXELIZER_MAX_CASCADES; ++i)
    {
        s_UpdateDesc.resources.cascadeResources[i].aabbTree = aabbTrees[i];
        s_UpdateDesc.resources.cascadeResources[i].brickMap = brickMaps[i];
    }
    s_UpdateDesc.frameIndex = s_FrameIndex;
    memcpy(s_UpdateDesc.sdfCenter, frame.sdfCenter, sizeof(s_UpdateDesc.sdfCenter));
    s_UpdateDesc.populateDebugAABBsFlags = FFX_BRIXELIZER_POPULATE_AABBS_NONE;
    s_UpdateDesc.maxReferences    = s_Settings.maxReferences;
    s_UpdateDesc.triangleSwapSize = s_Settings.triangleSwapSize;
    s_UpdateDesc.maxBricksPerBake = s_Settings.maxBricksPerBake;
    s_UpdateDesc.outStats         = &s_FfxStats;

    if (frame.debugMode >= BGI_DEBUG_SDF_DISTANCE && frame.debugMode <= BGI_DEBUG_SDF_CASCADE_ID)
    {
        s_SdfDebugDesc = {};
        memcpy(s_SdfDebugDesc.inverseViewMatrix, frame.inverseView, sizeof(s_SdfDebugDesc.inverseViewMatrix));
        memcpy(s_SdfDebugDesc.inverseProjectionMatrix, frame.inverseProjection, sizeof(s_SdfDebugDesc.inverseProjectionMatrix));
        s_SdfDebugDesc.debugState        = (FfxBrixelizerTraceDebugModes)(frame.debugMode - BGI_DEBUG_SDF_DISTANCE);
        s_SdfDebugDesc.startCascadeIndex = MergedCascade(0);
        s_SdfDebugDesc.endCascadeIndex   = MergedCascade(s_Settings.cascadeCount - 1);
        s_SdfDebugDesc.sdfSolveEps       = frame.sdfSolveEpsilon;
        s_SdfDebugDesc.tMin              = frame.tMin;
        s_SdfDebugDesc.tMax              = frame.tMax;
        s_SdfDebugDesc.renderWidth       = (uint32_t)frame.displayWidth;
        s_SdfDebugDesc.renderHeight      = (uint32_t)frame.displayHeight;
        s_SdfDebugDesc.output            = TextureResource(frame.debugOutput, FFX_RESOURCE_STATE_UNORDERED_ACCESS, L"Debug Output");
        s_UpdateDesc.debugVisualizationDesc = &s_SdfDebugDesc;
    }

    size_t scratchSize = 0;
    s_UpdateDesc.outScratchBufferSize = &scratchSize;
    BGI_CHECK(ffxBrixelizerBakeUpdate(s_Brixelizer, &s_UpdateDesc, s_Baked));

    // The size comes almost entirely from the three limits. Grown when an update needs more (the job and instance
    // counts add a little); reallocated when the limits change, so lowering them frees the memory.
    const uint32_t limits[3] = {s_Settings.maxReferences, s_Settings.triangleSwapSize, s_Settings.maxBricksPerBake};
    if (scratchSize > s_ScratchSize || memcmp(limits, s_ScratchLimits, sizeof(limits)) != 0)
    {
        if (s_Scratch)
            WaitForGpu();
        Release(s_Scratch);
        s_ScratchSize = 0;
        s_Scratch = CreateBuffer(scratchSize, L"Brixelizer Scratch");
        if (!s_Scratch)
            return false;
        s_ScratchSize = scratchSize;
        memcpy(s_ScratchLimits, limits, sizeof(limits));
    }

    FfxResource scratch = BufferResource(s_Scratch, FFX_RESOURCE_STATE_COMMON, FFX_RESOURCE_USAGE_UAV, L"Brixelizer Scratch");
    BGI_CHECK(ffxBrixelizerUpdate(s_Brixelizer, s_Baked, scratch, ffxGetCommandListDX12(commandList)));
    return true;
}

bool DispatchGI(const BGIFrame& frame, View& view, ID3D12GraphicsCommandList* commandList)
{
    s_GIDesc = {};
    memcpy(s_GIDesc.view, frame.view, sizeof(s_GIDesc.view));
    memcpy(s_GIDesc.projection, frame.projection, sizeof(s_GIDesc.projection));
    memcpy(s_GIDesc.prevView, frame.prevView, sizeof(s_GIDesc.prevView));
    memcpy(s_GIDesc.prevProjection, frame.prevProjection, sizeof(s_GIDesc.prevProjection));
    memcpy(s_GIDesc.cameraPosition, frame.cameraPosition, sizeof(s_GIDesc.cameraPosition));

    s_GIDesc.startCascade        = MergedCascade(0);
    s_GIDesc.endCascade          = MergedCascade(s_Settings.cascadeCount - 1);
    s_GIDesc.rayPushoff          = frame.rayPushoff;
    s_GIDesc.sdfSolveEps         = frame.sdfSolveEpsilon;
    s_GIDesc.specularRayPushoff  = frame.specularRayPushoff;
    s_GIDesc.specularSDFSolveEps = frame.specularSdfSolveEpsilon;
    s_GIDesc.tMin                = frame.tMin;
    s_GIDesc.tMax                = frame.tMax;

    s_GIDesc.environmentMap = TextureResource(frame.environment, FFX_RESOURCE_STATE_COMPUTE_READ, L"Environment Map");
    s_GIDesc.prevLitOutput  = TextureResource(frame.prevLitOutput, FFX_RESOURCE_STATE_COMPUTE_READ, L"Prev Lit Output");
    s_GIDesc.depth          = TextureResource(frame.depth, FFX_RESOURCE_STATE_COMPUTE_READ, L"Depth");
    s_GIDesc.historyDepth   = TextureResource(frame.historyDepth, FFX_RESOURCE_STATE_COMPUTE_READ, L"History Depth");
    s_GIDesc.normal         = TextureResource(frame.normal, FFX_RESOURCE_STATE_COMPUTE_READ, L"Normal");
    s_GIDesc.historyNormal  = TextureResource(frame.historyNormal, FFX_RESOURCE_STATE_COMPUTE_READ, L"History Normal");
    s_GIDesc.roughness      = TextureResource(frame.roughness, FFX_RESOURCE_STATE_COMPUTE_READ, L"Roughness");
    s_GIDesc.motionVectors  = TextureResource(frame.motionVectors, FFX_RESOURCE_STATE_COMPUTE_READ, L"Motion Vectors");
    s_GIDesc.noiseTexture   = TextureResource(frame.noise, FFX_RESOURCE_STATE_COMPUTE_READ, L"Blue Noise");

    // The input textures hold world normals in [-1, 1] and perceptual roughness in the red channel.
    s_GIDesc.normalsUnpackMul        = 1.0f;
    s_GIDesc.normalsUnpackAdd        = 0.0f;
    s_GIDesc.isRoughnessPerceptual   = true;
    s_GIDesc.roughnessChannel        = 0;
    s_GIDesc.roughnessThreshold      = frame.roughnessThreshold;
    s_GIDesc.environmentMapIntensity = frame.environmentIntensity;
    s_GIDesc.motionVectorScale       = {frame.motionVectorScale[0], frame.motionVectorScale[1]};

    FillBrixelizerResources(s_GIDesc.sdfAtlas, s_GIDesc.bricksAABBs, s_GIDesc.cascadeAABBTrees, s_GIDesc.cascadeBrickMaps);

    s_GIDesc.outputDiffuseGI  = TextureResource(frame.diffuseGI, FFX_RESOURCE_STATE_UNORDERED_ACCESS, L"Diffuse GI");
    s_GIDesc.outputSpecularGI = TextureResource(frame.specularGI, FFX_RESOURCE_STATE_UNORDERED_ACCESS, L"Specular GI");

    BGI_CHECK(ffxBrixelizerGetRawContext(s_Brixelizer, &s_GIDesc.brixelizerContext));
    BGI_CHECK(ffxBrixelizerGIContextDispatch(view.context, &s_GIDesc, ffxGetCommandListDX12(commandList)));

    if (frame.debugMode == BGI_DEBUG_RADIANCE_CACHE || frame.debugMode == BGI_DEBUG_IRRADIANCE_CACHE)
    {
        s_GIDebugDesc = {};
        memcpy(s_GIDebugDesc.view, frame.view, sizeof(s_GIDebugDesc.view));
        memcpy(s_GIDebugDesc.projection, frame.projection, sizeof(s_GIDebugDesc.projection));
        s_GIDebugDesc.startCascade     = s_GIDesc.startCascade;
        s_GIDebugDesc.endCascade       = s_GIDesc.endCascade;
        s_GIDebugDesc.outputSize[0]    = (uint32_t)frame.displayWidth;
        s_GIDebugDesc.outputSize[1]    = (uint32_t)frame.displayHeight;
        s_GIDebugDesc.debugMode        = frame.debugMode == BGI_DEBUG_RADIANCE_CACHE ? FFX_BRIXELIZER_GI_DEBUG_MODE_RADIANCE_CACHE
                                                                                      : FFX_BRIXELIZER_GI_DEBUG_MODE_IRRADIANCE_CACHE;
        s_GIDebugDesc.normalsUnpackMul = 1.0f;
        s_GIDebugDesc.normalsUnpackAdd = 0.0f;
        s_GIDebugDesc.depth            = s_GIDesc.depth;
        s_GIDebugDesc.normal           = s_GIDesc.normal;
        FillBrixelizerResources(s_GIDebugDesc.sdfAtlas, s_GIDebugDesc.bricksAABBs, s_GIDebugDesc.cascadeAABBTrees, s_GIDebugDesc.cascadeBrickMaps);
        s_GIDebugDesc.outputDebug       = TextureResource(frame.debugOutput, FFX_RESOURCE_STATE_UNORDERED_ACCESS, L"Debug Output");
        s_GIDebugDesc.brixelizerContext = s_GIDesc.brixelizerContext;
        BGI_CHECK(ffxBrixelizerGIContextDebugVisualization(view.context, &s_GIDebugDesc, ffxGetCommandListDX12(commandList)));
    }
    return true;
}

void ExecuteFrame(const FrameSlot& slot)
{
    if (!s_Device || !s_HaveSettings || s_Status < 0)
        return;
    const BGIFrame& frame = slot.frame;
    if (!EnsureBrixelizer())
        return;
    View* view = EnsureView(frame.viewId, frame.displayWidth, frame.displayHeight);
    if (!view)
        return;

    // Scene changes and dynamic instances go with the update (Brixelizer discards dynamic instances at each one).
    if (frame.updateBrixelizer)
    {
        if (!SyncScene(slot))
        {
            s_Status = -4;
            return;
        }
        RequestMeshBufferStates();
    }
    RequestTextureStates(frame);

    UnityGraphicsD3D12RecordingState recording = {};
    if (!s_D3D12->CommandRecordingState(&recording) || !recording.commandList)
    {
        Log(kUnityLogTypeError, "BrixelizerGI: Unity's command list is not available");
        return;
    }

    int32_t timing = BeginTiming();
    Timestamp(recording.commandList, timing);
    if (frame.updateBrixelizer)
    {
        if (!UpdateBrixelizer(frame, recording.commandList))
        {
            s_Status = -4;
            return;
        }
        ++s_FrameIndex;
    }
    Timestamp(recording.commandList, timing < 0 ? -1 : timing + 1);
    if (!DispatchGI(frame, *view, recording.commandList))
    {
        s_Status = -4;
        return;
    }
    EndTiming(recording.commandList, timing, kTimingBrixelizerUpdate, kTimingBrixelizerGI);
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
    if (s_HighestShaderModel < D3D_SHADER_MODEL_6_6)
    {
        Log(kUnityLogTypeError, "BrixelizerGI: Brixelizer needs shader model 6.6");
        s_Status = -2;
        return;
    }
    s_Brixelizer = static_cast<FfxBrixelizerContext*>(calloc(1, sizeof(FfxBrixelizerContext)));
    s_Baked      = static_cast<FfxBrixelizerBakedUpdateDescription*>(calloc(1, sizeof(FfxBrixelizerBakedUpdateDescription)));
    s_BrixelizerDirty = true;
    s_Status = 0;
}

// The core has waited for the GPU.
void Shutdown()
{
    std::lock_guard<std::mutex> lock(s_Mutex);
    DestroyBrixelizer();
    ReleaseBrixelizerResources();
    for (View& view : s_Views)
    {
        free(view.context);
        view = View{};
    }
    s_ViewsToRelease.clear();
    free(s_Brixelizer);
    free(s_Baked);
    s_Brixelizer = nullptr;
    s_Baked = nullptr;
}

void RenderEvent(void* data)
{
    std::lock_guard<std::mutex> lock(s_Mutex);
    ReleaseViews();
    ExecuteFrame(s_Slots[(uint32_t)(uintptr_t)data % kFrameSlots]);
}

template <typename T>
int Allocate(std::vector<T>& items, bool (*isFree)(const T&))
{
    for (size_t i = 0; i < items.size(); ++i)
        if (isFree(items[i]))
            return (int)i;
    items.emplace_back();
    return (int)items.size() - 1;
}

} // namespace

extern const ffxu::Effect kBrixelizerGIEffect = {
    kEventId, FFX_BRIXELIZER_CONTEXT_COUNT + FFX_BRIXELIZER_GI_CONTEXT_COUNT * kMaxViews, Initialize, Shutdown, RenderEvent};

// ---------------------------------------------------------------------------------------------------------------------
// Exports
// ---------------------------------------------------------------------------------------------------------------------

extern "C"
{

UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API BGI_StructSize(int which)
{
    switch (which)
    {
    case 0: return (int)sizeof(BGISettings);
    case 1: return (int)sizeof(BGIInstanceDesc);
    case 2: return (int)sizeof(BGIFrame);
    case 3: return (int)sizeof(BGIStats);
    default: return 0;
    }
}

// Frees a view's Brixelizer GI context at the start of the next render event, which waits for the GPU first. No event
// is issued just for that: one issued outside a frame (Graphics.ExecuteCommandBuffer while URP disposes the feature on
// entering or leaving Play mode) hung the GPU. Contexts still pending when the device shuts down are freed then.
UNITY_INTERFACE_EXPORT void UNITY_INTERFACE_API BGI_ReleaseView(int viewId)
{
    std::lock_guard<std::mutex> lock(s_Mutex);
    s_ViewsToRelease.push_back(viewId);
}

UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API BGI_GetEventId()
{
    return kEventId;
}

UNITY_INTERFACE_EXPORT UnityRenderingEventAndData UNITY_INTERFACE_API BGI_GetRenderEventFunc()
{
    return RenderEventFunc();
}

// 1: running, 0: waiting for the first frame, -1: not D3D12 / no device, -2: shader model below 6.6,
// -3: context creation failed, -4: a FidelityFX call failed (see the console).
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API BGI_GetStatus()
{
    std::lock_guard<std::mutex> lock(s_Mutex);
    return s_Status;
}

UNITY_INTERFACE_EXPORT void UNITY_INTERFACE_API BGI_Configure(const BGISettings* settings)
{
    std::lock_guard<std::mutex> lock(s_Mutex);
    const BGISettings& next = *settings;
    if (!s_HaveSettings || next.voxelSize != s_Settings.voxelSize || next.cascadeRatio != s_Settings.cascadeRatio ||
        next.cascadeCount != s_Settings.cascadeCount)
        s_BrixelizerDirty = true;
    if (!s_HaveSettings || next.internalResolution != s_Settings.internalResolution || next.depthInverted != s_Settings.depthInverted ||
        next.disableSpecular != s_Settings.disableSpecular)
        ++s_GISettingsVersion;
    s_Settings = next;
    s_HaveSettings = true;
    // A failed FidelityFX call is retried after a settings change.
    if (s_Status < -2)
    {
        s_Status = 0;
        s_BrixelizerDirty = true;
    }
}

// Registers a mesh vertex or index buffer (the ID3D12Resource of a GraphicsBuffer). Returns a handle, or -1 when the
// resource isn't a buffer of at least byteSize bytes (Unity would then be sub-allocating it).
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API BGI_RegisterBuffer(void* resource, uint32_t byteSize)
{
    auto* d3d = static_cast<ID3D12Resource*>(resource);
    D3D12_RESOURCE_DESC desc = d3d->GetDesc();
    if (desc.Dimension != D3D12_RESOURCE_DIMENSION_BUFFER || desc.Width < byteSize)
    {
        Log(kUnityLogTypeError, "BrixelizerGI: mesh buffer is not a standalone D3D12 buffer (%llu bytes, expected %u)",
            (unsigned long long)desc.Width, byteSize);
        return -1;
    }
    std::lock_guard<std::mutex> lock(s_Mutex);
    int handle = Allocate<Buffer>(s_Buffers, [](const Buffer& b) { return b.resource == nullptr; });
    s_Buffers[handle].resource = d3d;
    s_Buffers[handle].ffxIndex = kNoFfxIndex;
    return handle;
}

UNITY_INTERFACE_EXPORT void UNITY_INTERFACE_API BGI_UnregisterBuffer(int handle)
{
    std::lock_guard<std::mutex> lock(s_Mutex);
    Buffer& buffer = s_Buffers[handle];
    if (buffer.ffxIndex != kNoFfxIndex)
        s_BuffersToUnregister.push_back(buffer.ffxIndex);
    buffer = Buffer{};
}

UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API BGI_CreateInstance(const BGIInstanceDesc* desc)
{
    std::lock_guard<std::mutex> lock(s_Mutex);
    int handle = Allocate<Instance>(s_Instances, [](const Instance& i) { return !i.used; });
    s_Instances[handle].desc = *desc;
    s_Instances[handle].used = true;
    s_Instances[handle].id   = FFX_BRIXELIZER_INVALID_ID;
    return handle;
}

UNITY_INTERFACE_EXPORT void UNITY_INTERFACE_API BGI_DestroyInstance(int handle)
{
    std::lock_guard<std::mutex> lock(s_Mutex);
    Instance& instance = s_Instances[handle];
    if (instance.id != FFX_BRIXELIZER_INVALID_ID)
        s_InstancesToDelete.push_back(instance.id);
    instance = Instance{};
}

// Forgets every buffer and instance. The C# side calls it when it starts, since a domain reload loses its handles
// while this DLL stays loaded.
UNITY_INTERFACE_EXPORT void UNITY_INTERFACE_API BGI_ClearScene()
{
    std::lock_guard<std::mutex> lock(s_Mutex);
    for (Instance& instance : s_Instances)
        if (instance.used && instance.id != FFX_BRIXELIZER_INVALID_ID)
            s_InstancesToDelete.push_back(instance.id);
    for (Buffer& buffer : s_Buffers)
        if (buffer.resource && buffer.ffxIndex != kNoFfxIndex)
            s_BuffersToUnregister.push_back(buffer.ffxIndex);
    s_Instances.clear();
    s_Buffers.clear();
}

// Copies a frame's parameters and its dynamic instances. Returns the data to pass to IssuePluginEventAndData.
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API BGI_SubmitFrame(const BGIFrame* frame, const BGIInstanceDesc* dynamics, int dynamicCount)
{
    std::lock_guard<std::mutex> lock(s_Mutex);
    uint32_t   index = s_NextSlot++ % kFrameSlots;
    FrameSlot& slot  = s_Slots[index];
    slot.frame = *frame;
    slot.dynamics.assign(dynamics, dynamics + dynamicCount);
    return (int)index;
}

UNITY_INTERFACE_EXPORT void UNITY_INTERFACE_API BGI_GetStats(BGIStats* stats)
{
    std::lock_guard<std::mutex> lock(s_Mutex);
    *stats = {};
    stats->status             = s_Status;
    stats->highestShaderModel = s_HighestShaderModel;
    stats->freeBricks         = s_FfxStats.contextStats.freeBricks;
    stats->staticTriangles    = s_FfxStats.staticCascadeStats.trianglesAllocated;
    stats->staticReferences   = s_FfxStats.staticCascadeStats.referencesAllocated;
    stats->staticBricks       = s_FfxStats.staticCascadeStats.bricksAllocated;
    stats->dynamicTriangles   = s_FfxStats.dynamicCascadeStats.trianglesAllocated;
    stats->dynamicReferences  = s_FfxStats.dynamicCascadeStats.referencesAllocated;
    stats->dynamicBricks      = s_FfxStats.dynamicCascadeStats.bricksAllocated;
    stats->scratchBytes       = (uint32_t)s_ScratchSize;
    stats->gpuUpdateMs        = GpuMs(kTimingBrixelizerUpdate);
    stats->gpuGIMs            = GpuMs(kTimingBrixelizerGI);
    stats->gpuDispatches      = GpuEvents(kTimingBrixelizerGI);
    for (const Buffer& buffer : s_Buffers)
        stats->bufferCount += buffer.resource ? 1 : 0;
    for (const Instance& instance : s_Instances)
        stats->instanceCount += instance.used ? 1 : 0;
}

} // extern "C"
