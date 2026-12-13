using System;
using System.Collections.Generic;
using FidelityFX;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.RenderGraphModule.Util;
using UnityEngine.Rendering.Universal;

namespace BrixelizerGI
{
    /// <summary>
    /// AMD FidelityFX Brixelizer GI: dynamic diffuse and specular global illumination traced against a sparse distance
    /// field of the scene, through the package's native plugin, fidelityfx_unity_dx12.dll (Native~, D3D12 only). After the deferred lights it
    /// turns the G-buffer into the plugin's inputs, runs Brixelizer and Brixelizer GI on Unity's command list, adds the
    /// GI to the lit colour like image-based lighting, and keeps that colour as next frame's radiance (multi-bounce).
    /// Requires the Deferred or Deferred+ rendering path (same G-buffer). GI replaces baked indirect light: with lightmaps, probes or skybox ambient
    /// still on, indirect light is counted twice.
    /// </summary>
    [DisallowMultipleRendererFeature("FidelityFX Brixelizer GI")]
    [Tooltip("AMD FidelityFX Brixelizer GI: dynamic diffuse and specular GI traced against a sparse distance field. " +
             "D3D12, Deferred or Deferred+ only.")]
    [HelpURL("https://gpuopen.com/fidelityfx-brixelizer/")]
    public class BrixelizerGIFeature : ScriptableRendererFeature
    {
        public enum InternalResolution
        {
            Native, ThreeQuarters, Half, Quarter
        }

        public enum DebugView
        {
            None, DiffuseGI, SpecularGI,
            SdfDistance, SdfUVW, SdfIterations, SdfGradient, SdfBrickId, SdfCascadeId,
            RadianceCache, IrradianceCache,
        }

        [Header("Scene")]
        [Tooltip("Renderers voxelized into the distance field, and the only ones that receive GI. Layers: mesh and " +
                 "skinned mesh renderers on Layers. Objects: renderers with a Brixelizer GI Object.")]
        [SerializeField] SceneSource source = SceneSource.Layers;
        [Tooltip("Layers voxelized with the Layers source.")]
        [SerializeField] LayerMask layers = (1 << 0) | (1 << 6) | (1 << 7) | (1 << 9) | (1 << 10) | (1 << 11) | (1 << 14) | (1 << 15);

        [Header("Distance Field")]
        [Tooltip("Voxel (brick) edge of the finest cascade, in metres. A brick is 8x8x8 distance values.")]
        [SerializeField, Min(0.001f)] float voxelSize = 0.02f;
        [Tooltip("Voxel size ratio between consecutive cascades.")]
        [SerializeField, Min(1.1f)] float cascadeRatio = 2f;
        [Tooltip("Nested cascades centred on the camera, each 64 bricks wide and coarser outward. The field spans " +
                 "64 x Voxel Size x Cascade Ratio^(Count - 1); nothing outside it gets GI.")]
        [SerializeField, Range(1, 8)] int cascadeCount = 6;
        [Tooltip("Triangle-to-voxel references per update. Sizes the GPU scratch buffer; raise when Stats report references at this limit.")]
        [SerializeField, Min(1024)] int maxReferences = 1 << 22;
        [Tooltip("Triangle scratch storage per update, in bytes. Sizes the GPU scratch buffer; raise when Stats report triangles at this limit.")]
        [SerializeField, Min(1 << 16)] int triangleSwapSize = 32 << 20;
        [Tooltip("Bricks baked per update. Sizes the GPU scratch buffer; raise when Stats report bricks at this limit.")]
        [SerializeField, Min(64)] int maxBricksPerBake = 1 << 13;

        [Header("Lighting")]
        [Tooltip("Resolution GI is traced at, as a fraction of the camera's. Upsampled by depth and normal.")]
        [SerializeField] InternalResolution internalResolution = InternalResolution.Half;
        [Tooltip("GI dispatches per frame and camera. Each adds a frame of samples: faster convergence, for its full GPU cost.")]
        [SerializeField, Range(1, 4)] int dispatchesPerFrame = 1;
        [Tooltip("Trace specular GI. Off: diffuse only.")]
        [SerializeField] bool specular = true;
        [Tooltip("Diffuse GI multiplier.")]
        [SerializeField, Min(0)] float diffuseIntensity = 1f;
        [Tooltip("Specular GI multiplier.")]
        [SerializeField, Min(0)] float specularIntensity = 1f;
        [Tooltip("Cubemap for rays that leave the distance field. Empty: the scene's default reflection (its skybox).")]
        [SerializeField] Texture environment;
        [Tooltip("Environment cubemap multiplier.")]
        [SerializeField, Min(0)] float environmentIntensity = 1f;

        [Header("Tracing")]
        [Tooltip("Diffuse ray start offset along the normal, in finest-cascade voxels, growing with distance from the " +
                 "field's centre. Below about 1 rays start inside nearby surfaces: dark streaks near walls and corners. " +
                 "Also scales how far apart pixels can share a probe.")]
        [SerializeField, Min(0)] float rayPushoff = 1f;
        [Tooltip("Diffuse ray hit threshold, in eighths of a voxel of the cascade traced: a ray stops within twice " +
                 "this of a surface. Higher stops rays sooner and thickens surfaces.")]
        [SerializeField, Min(0)] float sdfSolveEpsilon = 0.5f;
        [Tooltip("Specular ray start offset along the normal, in finest-cascade voxels, growing with distance from " +
                 "the field's centre.")]
        [SerializeField, Min(0)] float specularRayPushoff = 1f;
        [Tooltip("Specular ray hit threshold, in eighths of a voxel of the cascade traced: a ray stops within twice " +
                 "this of a surface.")]
        [SerializeField, Min(0)] float specularSdfSolveEpsilon = 0.5f;
        [Tooltip("Surfaces rougher than this trace no specular rays.")]
        [SerializeField, Range(0, 1)] float roughnessThreshold = 0.9f;
        [Tooltip("Maximum ray length, in metres.")]
        [SerializeField, Min(0)] float tMax = 10000f;

        [Header("Debug")]
        [Tooltip("Full-screen debug output. Sdf views: the distance field. Caches: the world-space radiance and irradiance.")]
        [SerializeField] DebugView debugView;

        [Tooltip("Hidden/BrixelizerGI: inputs, composite, debug and receiver passes.")]
        [SerializeField] Shader shader;
        [Tooltip("16 independent 128x128 blue noise tiles stacked vertically (128x2048), red and green independent.")]
        [SerializeField] Texture2D blueNoise;

        Material material;
        GIPass giPass;
        DebugPass debugPass;
        State state;

        /// <summary>The plugin's last statistics, for a debug display.</summary>
        public BrixelizerGINative.Stats Stats
        {
            get
            {
                BrixelizerGINative.Stats stats = default;
                if (state != null)
                    BrixelizerGINative.BGI_GetStats(out stats);
                return stats;
            }
        }

        public override void Create()
        {
            if (shader == null)
                shader = Shader.Find("Hidden/BrixelizerGI");
#if UNITY_EDITOR
            if (blueNoise == null)
            {
                var guids = UnityEditor.AssetDatabase.FindAssets("BlueNoise128RG t:Texture2D");
                if (guids.Length > 0)
                    blueNoise = UnityEditor.AssetDatabase.LoadAssetAtPath<Texture2D>(UnityEditor.AssetDatabase.GUIDToAssetPath(guids[0]));
            }
#endif
            if (material == null && shader != null)
                material = CoreUtils.CreateEngineMaterial(shader);
            giPass = new GIPass(this) { renderPassEvent = RenderPassEvent.AfterRenderingDeferredLights };
            // Depth and motion vectors right after the G-buffer, before the deferred lights.
            giPass.ConfigureInput(ScriptableRenderPassInput.Depth | ScriptableRenderPassInput.Motion);
            debugPass = new DebugPass(this) { renderPassEvent = RenderPassEvent.BeforeRenderingPostProcessing };
        }

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            if (material == null || blueNoise == null || !FidelityFXCameras.Supported(renderingData.cameraData))
                return;
            if (!BrixelizerGINative.Load())
                return;
            state ??= new State(blueNoise);
            if (state.Status < 0)
                return;
            state.ReleaseUnusedViews();
            var source = environment != null ? environment : ReflectionProbe.defaultTexture;
            state.UpdateEnvironment(source != null ? source : CoreUtils.blackCubeTexture);
            renderer.EnqueuePass(giPass);
            if (debugView != DebugView.None)
                renderer.EnqueuePass(debugPass);
        }

        protected override void Dispose(bool disposing)
        {
            state?.Dispose();
            state = null;
            CoreUtils.Destroy(material);
            material = null;
        }

        BrixelizerGINative.Settings MakeSettings() => new()
        {
            voxelSize = voxelSize,
            cascadeRatio = cascadeRatio,
            cascadeCount = cascadeCount,
            maxReferences = (uint)maxReferences,
            triangleSwapSize = (uint)triangleSwapSize,
            maxBricksPerBake = (uint)maxBricksPerBake,
            internalResolution = (int)internalResolution,
            depthInverted = SystemInfo.usesReversedZBuffer ? 1 : 0,
            disableSpecular = specular ? 0 : 1,
        };

        BrixelizerGINative.DebugMode NativeDebugMode => debugView switch
        {
            DebugView.SdfDistance => BrixelizerGINative.DebugMode.SdfDistance,
            DebugView.SdfUVW => BrixelizerGINative.DebugMode.SdfUVW,
            DebugView.SdfIterations => BrixelizerGINative.DebugMode.SdfIterations,
            DebugView.SdfGradient => BrixelizerGINative.DebugMode.SdfGradient,
            DebugView.SdfBrickId => BrixelizerGINative.DebugMode.SdfBrickId,
            DebugView.SdfCascadeId => BrixelizerGINative.DebugMode.SdfCascadeId,
            DebugView.RadianceCache => BrixelizerGINative.DebugMode.RadianceCache,
            DebugView.IrradianceCache => BrixelizerGINative.DebugMode.IrradianceCache,
            _ => BrixelizerGINative.DebugMode.None,
        };

        /// <summary>
        /// What all lit cameras share: the scene's instances (one distance field), the blue noise, the environment,
        /// the settings; and a <see cref="View"/> per camera.
        /// </summary>
        sealed class State : IDisposable
        {
            const int NoiseFrames = 16;

            public readonly BrixelizerGIScene scene = new();
            public readonly Texture2D[] noise = new Texture2D[NoiseFrames];
            public readonly IntPtr[] noisePointers = new IntPtr[NoiseFrames];
            public Cubemap environment;
            public IntPtr environmentPointer;
            Texture environmentSource;
            BrixelizerGINative.Settings settings;
            bool configured;
            /// <summary>The frame whose first lit camera synced the scene and updated the distance field.</summary>
            public int updatedFrame = -1;
            readonly Dictionary<Camera, View> views = new();
            readonly List<Camera> deadCameras = new();
            /// <summary>The plugin's views per effect: its descriptor budget (Native~/src/ffxu_core.h).</summary>
            const int MaxViews = 1;
            const float UnusedViewSeconds = 1f;
            public readonly IntPtr renderEvent = BrixelizerGINative.BGI_GetRenderEventFunc();
            public readonly int eventId = BrixelizerGINative.BGI_GetEventId();

            public int Status => BrixelizerGINative.BGI_GetStatus();

            public State(Texture2D blueNoise)
            {
                // Brixelizer GI reads the noise untransformed at (pixel & 127): it needs a different texture every
                // frame, or its temporal filters accumulate one fixed pattern. The asset stacks 16 independent
                // 128x128 two-channel blue noise tiles vertically.
                const int size = 128;
                var source = blueNoise.GetPixels32();
                var bytes = new byte[size * size * 2];
                for (int frame = 0; frame < NoiseFrames; frame++)
                {
                    for (int i = 0; i < size * size; i++)
                    {
                        var texel = source[frame * size * size + i];
                        bytes[2 * i] = texel.r;
                        bytes[2 * i + 1] = texel.g;
                    }
                    var texture = new Texture2D(size, size, TextureFormat.RG16, false, true)
                    {
                        name = "Brixelizer GI Blue Noise " + frame,
                        filterMode = FilterMode.Point,
                        wrapMode = TextureWrapMode.Repeat,
                        hideFlags = HideFlags.HideAndDontSave,
                    };
                    texture.SetPixelData(bytes, 0);
                    texture.Apply(false, true);
                    noise[frame] = texture;
                    noisePointers[frame] = texture.GetNativeTexturePtr();
                }
            }

            public View GetView(Camera camera)
            {
                if (!views.TryGetValue(camera, out var view))
                {
                    // At the plugin's limit, the view of a camera that hasn't rendered this frame passes to this one (a
                    // cut): its plugin context, textures and world-space caches carry on, only its screen-space history
                    // restarts (hasHistory). Nothing is destroyed, so there's no wait for the render thread and no new
                    // context. A view already rendered this frame stays with its camera (several screen cameras active:
                    // only the first gets the effect).
                    if (views.Count >= MaxViews)
                    {
                        Camera previous = null;
                        foreach (var pair in views)
                            if (pair.Value.lastFrame != Time.frameCount && (previous == null || pair.Value.lastFrame < views[previous].lastFrame))
                                previous = pair.Key;
                        if (previous == null)
                            return null;
                        view = views[previous];
                        views.Remove(previous);
                        view.hasHistory = false;
                    }
                    else
                        view = new View(camera.GetInstanceID());
                    views.Add(camera, view);
                }
                view.lastRendered = Time.realtimeSinceStartup;
                view.lastFrame = Time.frameCount;
                return view;
            }

            public View FindView(Camera camera) => views.TryGetValue(camera, out var view) ? view : null;

            /// <summary>
            /// Frees the views of cameras that are gone or switched off: destroyed (a closed Scene view, a removed
            /// camera), or disabled and not rendered for <see cref="UnusedViewSeconds"/> (a timeline cutting between
            /// cameras). The plugin holds one view per effect; GetView hands it to a new camera on a cut.
            /// The delay spares a disabled camera that something renders by hand.
            /// </summary>
            public void ReleaseUnusedViews()
            {
                float now = Time.realtimeSinceStartup;
                foreach (var pair in views)
                    if (pair.Key == null || (!pair.Key.isActiveAndEnabled && now - pair.Value.lastRendered > UnusedViewSeconds))
                        deadCameras.Add(pair.Key);
                foreach (var camera in deadCameras)
                {
                    views[camera].Dispose();
                    views.Remove(camera);
                }
                deadCameras.Clear();
            }

            public void Configure(in BrixelizerGINative.Settings next)
            {
                if (configured && settings.Equals(next))
                    return;
                settings = next;
                configured = true;
                BrixelizerGINative.BGI_Configure(ref settings);
            }

            /// <summary>Brixelizer GI samples a cubemap at mip 0: an uncompressed copy of the source. ConvertTexture
            /// needs a texture destination, not a render texture.</summary>
            public void UpdateEnvironment(Texture source)
            {
                if (source == environmentSource && environment != null)
                    return;
                environmentSource = source;
                int size = Mathf.Min(source.width, 256);
                if (environment == null || environment.width != size)
                {
                    CoreUtils.Destroy(environment);
                    environment = new Cubemap(size, TextureFormat.RGBAHalf, false, true)
                    {
                        name = "Brixelizer GI Environment",
                        hideFlags = HideFlags.HideAndDontSave,
                    };
                    environment.Apply(false, false);
                    environmentPointer = environment.GetNativeTexturePtr();
                }
                if (!Graphics.ConvertTexture(source, environment))
                    Debug.LogWarning($"Brixelizer GI could not convert the environment '{source.name}' to a cubemap.");
            }

            public void Dispose()
            {
                scene.Dispose();
                foreach (var view in views.Values)
                    view.Dispose();
                // The plugin frees the views' contexts at its next frame (URP disposes and recreates the feature on
                // entering and leaving Play mode), or when the device shuts down.
                views.Clear();
                foreach (var texture in noise)
                    CoreUtils.Destroy(texture);
                CoreUtils.Destroy(environment);
            }
        }

        /// <summary>
        /// One lit camera: its Brixelizer GI context in the plugin (by id), the textures the plugin reads and writes
        /// (it needs their native pointers, so they are owned here and imported into the render graph), and its last
        /// frame's camera.
        /// </summary>
        sealed class View : IDisposable
        {
            public readonly int id;
            public NativeTarget[] depth = new NativeTarget[2], normal = new NativeTarget[2];
            public NativeTarget roughness, motion, prevLit, diffuse, specular, debug;
            public int width, height;
            public int current; // index of this frame's depth and normal; the other one is history
            public Matrix4x4 prevView, prevProjection;
            public bool hasHistory;
            public float lastRendered; // Time.realtimeSinceStartup
            public int lastFrame; // Time.frameCount

            public View(int id) => this.id = id;

            /// <summary>Reallocates the textures for a new size; the plugin recreates the context to match.</summary>
            public void Resize(int newWidth, int newHeight)
            {
                if (newWidth == width && newHeight == height && diffuse != null)
                    return;
                ReleaseTargets();
                width = newWidth;
                height = newHeight;
                for (int i = 0; i < 2; i++)
                {
                    depth[i] = new NativeTarget("Brixelizer GI Depth " + i, width, height, GraphicsFormat.R32_SFloat, false);
                    normal[i] = new NativeTarget("Brixelizer GI Normal " + i, width, height, GraphicsFormat.R16G16B16A16_SFloat, false);
                }
                roughness = new NativeTarget("Brixelizer GI Roughness", width, height, GraphicsFormat.R8_UNorm, false);
                motion = new NativeTarget("Brixelizer GI Motion", width, height, GraphicsFormat.R16G16_SFloat, false);
                prevLit = new NativeTarget("Brixelizer GI Lit History", width, height, GraphicsFormat.R16G16B16A16_SFloat, false);
                diffuse = new NativeTarget("Brixelizer GI Diffuse", width, height, GraphicsFormat.R16G16B16A16_SFloat, true);
                specular = new NativeTarget("Brixelizer GI Specular", width, height, GraphicsFormat.R16G16B16A16_SFloat, true);
                debug = new NativeTarget("Brixelizer GI Debug", width, height, GraphicsFormat.R16G16B16A16_SFloat, true);
                current = 0;
                hasHistory = false;
            }

            void ReleaseTargets()
            {
                foreach (var target in new[] { depth[0], depth[1], normal[0], normal[1], roughness, motion, prevLit, diffuse, specular, debug })
                    target?.Dispose();
            }

            public void Dispose()
            {
                BrixelizerGINative.BGI_ReleaseView(id);
                ReleaseTargets();
            }
        }

        class GIPass : ScriptableRenderPass
        {
            static readonly int MotionVectorsId = Shader.PropertyToID("_BGI_MotionVectors");
            static readonly int GBufferNormalsId = Shader.PropertyToID("_BGI_GBufferNormals");
            static readonly int CameraDepthId = Shader.PropertyToID("_CameraDepthTexture");
            static readonly int[] GBufferIds = { Shader.PropertyToID("_GBuffer0"), Shader.PropertyToID("_GBuffer1"), Shader.PropertyToID("_GBuffer2") };
            static readonly int DiffuseId = Shader.PropertyToID("_BGI_DiffuseGI");
            static readonly int SpecularId = Shader.PropertyToID("_BGI_SpecularGI");
            static readonly int OcclusionId = Shader.PropertyToID("_ScreenSpaceOcclusionTexture");
            static readonly int InverseViewProjectionId = Shader.PropertyToID("_BGI_InverseViewProjection");
            static readonly int CameraPositionId = Shader.PropertyToID("_BGI_CameraPosition");
            static readonly int ScreenSizeId = Shader.PropertyToID("_BGI_ScreenSize");
            static readonly int IntensityId = Shader.PropertyToID("_BGI_Intensity");
            static readonly int ReceiversId = Shader.PropertyToID("_BGI_Receivers");
            static readonly int ViewProjectionId = Shader.PropertyToID("_BGI_ViewProjection");
            static readonly int GIBoundsId = Shader.PropertyToID("_BGI_GIBounds");

            readonly BrixelizerGIFeature feature;
            readonly MaterialPropertyBlock inputProperties = new(), compositeProperties = new();

            public GIPass(BrixelizerGIFeature feature)
            {
                this.feature = feature;
                profilingSampler = new ProfilingSampler("Brixelizer GI");
            }

            class ReceiversData
            {
                public BrixelizerGIScene scene;
                public Material material;
                public Matrix4x4 viewProjection;
            }

            class InputsData
            {
                public Material material;
                public MaterialPropertyBlock properties;
                public TextureHandle gBuffer2, depth, motionVectors, receivers;
            }

            class ClearData
            {
                public Color color;
            }

            class DispatchData
            {
                public IntPtr renderEvent;
                public int eventId, slot;
            }

            class CompositeData
            {
                public Material material;
                public MaterialPropertyBlock properties;
                public TextureHandle gBuffer0, gBuffer1, gBuffer2, depth, diffuse, specular, occlusion;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                var resources = frameData.Get<UniversalResourceData>();
                var cameraData = frameData.Get<UniversalCameraData>();
                var gBuffer = resources.gBuffer;
                // Forward and Forward+ have no G-buffer.
                if (gBuffer == null || gBuffer.Length < 3 || !gBuffer[0].IsValid() || !gBuffer[1].IsValid() || !gBuffer[2].IsValid()
                    || !resources.motionVectorColor.IsValid() || !resources.cameraDepthTexture.IsValid())
                    return;

                var state = feature.state;
                var view = state.GetView(cameraData.camera);
                if (view == null)
                    return;
                var target = cameraData.cameraTargetDescriptor;
                view.Resize(target.width, target.height);
                state.Configure(feature.MakeSettings());
                // The distance field is synced with the scene and updated by the frame's first lit camera (with one
                // view there is only one). Brixelizer draws its distance field debug views only while updating, so in
                // those every lit camera updates (the later ones resubmit the same dynamic instances).
                bool firstCamera = Time.frameCount != state.updatedFrame;
                if (firstCamera)
                {
                    state.updatedFrame = Time.frameCount;
                    state.scene.Sync(feature.source, feature.layers);
                }
                bool update = firstCamera || feature.debugView is >= DebugView.SdfDistance and <= DebugView.SdfCascadeId;

                // Brixelizer GI gets top-down images (the Inputs pass mirrors Unity's upside-down render textures) and
                // the matching unflipped, reversed-Z projection. The composite works on Unity's textures, with the
                // flipped projection they were rendered with.
                var viewMatrix = cameraData.GetViewMatrix();
                var projection = GL.GetGPUProjectionMatrix(cameraData.GetProjectionMatrix(), false);
                var renderProjection = GL.GetGPUProjectionMatrix(cameraData.GetProjectionMatrix(), true);
                var inverseViewProjection = (renderProjection * viewMatrix).inverse;
                var screenSize = new Vector4(view.width, view.height, 1f / view.width, 1f / view.height);
                if (!view.hasHistory)
                {
                    view.prevView = viewMatrix;
                    view.prevProjection = projection;
                }
                int history = 1 - view.current;
                var cameraPosition = cameraData.camera.transform.position;
                var debugMode = feature.NativeDebugMode;
                var frame = new BrixelizerGINative.Frame
                {
                    depth = view.depth[view.current].pointer,
                    historyDepth = view.depth[history].pointer,
                    normal = view.normal[view.current].pointer,
                    historyNormal = view.normal[history].pointer,
                    roughness = view.roughness.pointer,
                    motionVectors = view.motion.pointer,
                    prevLitOutput = view.prevLit.pointer,
                    environment = state.environmentPointer,
                    diffuseGI = view.diffuse.pointer,
                    specularGI = view.specular.pointer,
                    debugOutput = view.debug.pointer,
                    view = viewMatrix,
                    projection = projection,
                    prevView = view.prevView,
                    prevProjection = view.prevProjection,
                    inverseView = viewMatrix.inverse,
                    inverseProjection = projection.inverse,
                    cameraPosition = cameraPosition,
                    sdfCenter = cameraPosition,
                    motionVectorScale = Vector2.one,
                    rayPushoff = feature.rayPushoff,
                    sdfSolveEpsilon = feature.sdfSolveEpsilon,
                    specularRayPushoff = feature.specularRayPushoff,
                    specularSdfSolveEpsilon = feature.specularSdfSolveEpsilon,
                    tMin = 0f,
                    tMax = feature.tMax,
                    roughnessThreshold = feature.roughnessThreshold,
                    environmentIntensity = feature.environmentIntensity,
                    debugMode = debugMode,
                    viewId = view.id,
                    displayWidth = view.width,
                    displayHeight = view.height,
                    updateBrixelizer = update ? 1 : 0,
                };

                // Brixelizer GI fills the cascades around the centre, each 64 of its voxels wide, snapped to its voxel grid:
                // a voxel less covers the snapping.
                float outerVoxel = feature.voxelSize * Mathf.Pow(feature.cascadeRatio, feature.cascadeCount - 1);
                var giBounds = new Vector4(frame.sdfCenter.x, frame.sdfCenter.y, frame.sdfCenter.z, 31f * outerVoxel);

                var receivers = renderGraph.CreateTexture(new TextureDesc(target.width, target.height)
                {
                    colorFormat = GraphicsFormat.R8_UNorm,
                    clearBuffer = true,
                    clearColor = Color.clear,
                    name = "_BGI_Receivers",
                });
                using (var builder = renderGraph.AddRasterRenderPass<ReceiversData>("Brixelizer GI Receivers", out var data))
                {
                    data.scene = state.scene;
                    data.material = feature.material;
                    data.viewProjection = renderProjection * viewMatrix;
                    builder.SetRenderAttachment(receivers, 0);
                    builder.SetRenderAttachmentDepth(resources.activeDepthTexture, AccessFlags.Read);
                    builder.AllowGlobalStateModification(true);
                    builder.SetRenderFunc((ReceiversData d, RasterGraphContext context) =>
                    {
                        context.cmd.SetGlobalMatrix(ViewProjectionId, d.viewProjection);
                        d.scene.DrawRenderers(context.cmd, d.material, 3);
                    });
                }

                var depthTarget = renderGraph.ImportTexture(view.depth[view.current].handle);
                var historyDepth = renderGraph.ImportTexture(view.depth[history].handle);
                var normalTarget = renderGraph.ImportTexture(view.normal[view.current].handle);
                var historyNormal = renderGraph.ImportTexture(view.normal[history].handle);
                var roughness = renderGraph.ImportTexture(view.roughness.handle);
                var motion = renderGraph.ImportTexture(view.motion.handle);
                var prevLit = renderGraph.ImportTexture(view.prevLit.handle);
                var diffuse = renderGraph.ImportTexture(view.diffuse.handle);
                var specular = renderGraph.ImportTexture(view.specular.handle);
                var debug = renderGraph.ImportTexture(view.debug.handle);

                // No history (a new view, or a cut to another camera): the history depth at the far plane makes every
                // pixel disoccluded, so nothing of the previous shot is reprojected or fed to the radiance cache (with
                // the previous frame's lit colour, cleared too). The world-space caches carry on.
                if (!view.hasHistory)
                {
                    var farDepth = SystemInfo.usesReversedZBuffer ? Color.clear : Color.white;
                    foreach (var (texture, value, name) in new[] { (historyDepth, farDepth, "Brixelizer GI Reset Depth History"),
                                 (historyNormal, new Color(0f, 1f, 0f, 0f), "Brixelizer GI Reset Normal History"),
                                 (prevLit, Color.clear, "Brixelizer GI Reset Lit History") })
                    {
                        using var builder = renderGraph.AddRasterRenderPass<ClearData>(name, out var data);
                        data.color = value;
                        builder.SetRenderAttachment(texture, 0);
                        builder.AllowPassCulling(false);
                        builder.SetRenderFunc((ClearData d, RasterGraphContext context) => context.cmd.ClearRenderTarget(false, true, d.color));
                    }
                }

                using (var builder = renderGraph.AddRasterRenderPass<InputsData>("Brixelizer GI Inputs", out var data))
                {
                    data.material = feature.material;
                    data.properties = inputProperties;
                    data.gBuffer2 = gBuffer[2];
                    data.depth = resources.cameraDepthTexture;
                    data.motionVectors = resources.motionVectorColor;
                    data.receivers = receivers;
                    builder.UseTexture(receivers);
                    builder.UseTexture(gBuffer[2]);
                    builder.UseTexture(resources.cameraDepthTexture);
                    builder.UseTexture(resources.motionVectorColor);
                    builder.SetRenderAttachment(depthTarget, 0);
                    builder.SetRenderAttachment(normalTarget, 1);
                    builder.SetRenderAttachment(roughness, 2);
                    builder.SetRenderAttachment(motion, 3);
                    inputProperties.Clear();
                    inputProperties.SetVector(ScreenSizeId, screenSize);
                    inputProperties.SetMatrix(InverseViewProjectionId, inverseViewProjection);
                    inputProperties.SetVector(CameraPositionId, cameraPosition);
                    inputProperties.SetVector(GIBoundsId, giBounds);
                    builder.SetRenderFunc((InputsData d, RasterGraphContext context) =>
                    {
                        d.properties.SetTexture(GBufferIds[2], d.gBuffer2);
                        d.properties.SetTexture(GBufferNormalsId, d.gBuffer2);
                        d.properties.SetTexture(CameraDepthId, d.depth);
                        d.properties.SetTexture(MotionVectorsId, d.motionVectors);
                        d.properties.SetTexture(ReceiversId, d.receivers);
                        context.cmd.DrawProcedural(Matrix4x4.identity, d.material, 0, MeshTopology.Triangles, 3, 1, d.properties);
                    });
                }

                for (int dispatch = 0; dispatch < feature.dispatchesPerFrame; dispatch++)
                {
                    // Extra dispatches take this frame's depth and normal as their history, with the same camera and no
                    // motion: to Brixelizer GI they are further frames of a still camera, each with its own noise tile.
                    // Only the first updates the distance field and carries the dynamic instances.
                    if (dispatch > 0)
                    {
                        frame.historyDepth = frame.depth;
                        frame.historyNormal = frame.normal;
                        frame.prevView = viewMatrix;
                        frame.prevProjection = projection;
                        frame.motionVectorScale = Vector2.zero;
                        frame.updateBrixelizer = 0;
                    }
                    frame.noise = state.noisePointers[(Time.frameCount * feature.dispatchesPerFrame + dispatch) % state.noisePointers.Length];
                    int slot = BrixelizerGINative.BGI_SubmitFrame(ref frame, state.scene.Dynamics,
                        frame.updateBrixelizer == 1 ? state.scene.DynamicCount : 0);

                    // The plugin reads and writes these outside the graph's knowledge; declaring them keeps the order.
                    using var builder = renderGraph.AddUnsafePass<DispatchData>("Brixelizer GI Dispatch", out var data);
                    data.renderEvent = state.renderEvent;
                    data.eventId = state.eventId;
                    data.slot = slot;
                    foreach (var input in new[] { depthTarget, historyDepth, normalTarget, historyNormal, roughness, motion, prevLit })
                        builder.UseTexture(input);
                    builder.UseTexture(diffuse, AccessFlags.ReadWrite);
                    builder.UseTexture(specular, AccessFlags.ReadWrite);
                    builder.UseTexture(debug, AccessFlags.ReadWrite);
                    builder.AllowPassCulling(false);
                    builder.SetRenderFunc((DispatchData d, UnsafeGraphContext context) =>
                        context.cmd.IssuePluginEventAndData(d.renderEvent, d.eventId, (IntPtr)d.slot));
                }

                using (var builder = renderGraph.AddRasterRenderPass<CompositeData>("Brixelizer GI Composite", out var data))
                {
                    var occlusion = resources.ssaoTexture.IsValid() ? resources.ssaoTexture : renderGraph.defaultResources.whiteTexture;
                    data.material = feature.material;
                    data.properties = compositeProperties;
                    data.gBuffer0 = gBuffer[0];
                    data.gBuffer1 = gBuffer[1];
                    data.gBuffer2 = gBuffer[2];
                    data.depth = resources.cameraDepthTexture;
                    data.diffuse = diffuse;
                    data.specular = specular;
                    data.occlusion = occlusion;
                    foreach (var input in new[] { gBuffer[0], gBuffer[1], gBuffer[2], resources.cameraDepthTexture, diffuse, specular, occlusion })
                        builder.UseTexture(input);
                    builder.SetRenderAttachment(resources.activeColorTexture, 0);

                    var properties = compositeProperties;
                    properties.Clear();
                    properties.SetMatrix(InverseViewProjectionId, inverseViewProjection);
                    properties.SetVector(CameraPositionId, cameraPosition);
                    properties.SetVector(ScreenSizeId, screenSize);
                    properties.SetVector(GIBoundsId, giBounds);
                    properties.SetVector(IntensityId, new Vector4(feature.diffuseIntensity, feature.specular ? feature.specularIntensity : 0f));
                    builder.SetRenderFunc((CompositeData d, RasterGraphContext context) =>
                    {
                        d.properties.SetTexture(GBufferIds[0], d.gBuffer0);
                        d.properties.SetTexture(GBufferIds[1], d.gBuffer1);
                        d.properties.SetTexture(GBufferIds[2], d.gBuffer2);
                        d.properties.SetTexture(CameraDepthId, d.depth);
                        d.properties.SetTexture(DiffuseId, d.diffuse);
                        d.properties.SetTexture(SpecularId, d.specular);
                        d.properties.SetTexture(OcclusionId, d.occlusion);
                        context.cmd.DrawProcedural(Matrix4x4.identity, d.material, 1, MeshTopology.Triangles, 3, 1, d.properties);
                    });
                }

                // Lit opaques with GI: next frame's radiance cache input, which makes the GI multi-bounce.
                // Mirrored to top-down, like the other inputs.
                renderGraph.AddBlitPass(resources.activeColorTexture, prevLit, new Vector2(1f, -1f), new Vector2(0f, 1f),
                    filterMode: RenderGraphUtils.BlitFilterMode.ClampNearest, passName: "Brixelizer GI Lit History");

                view.prevView = viewMatrix;
                view.prevProjection = projection;
                view.hasHistory = true;
                view.current = history;
            }
        }

        class DebugPass : ScriptableRenderPass
        {
            static readonly int DebugTextureId = Shader.PropertyToID("_BGI_DebugTexture");
            static readonly int ScreenSizeId = Shader.PropertyToID("_BGI_ScreenSize");
            readonly BrixelizerGIFeature feature;
            readonly MaterialPropertyBlock properties = new();

            public DebugPass(BrixelizerGIFeature feature)
            {
                this.feature = feature;
                profilingSampler = new ProfilingSampler("Brixelizer GI Debug");
            }

            class Data
            {
                public Material material;
                public MaterialPropertyBlock properties;
                public TextureHandle source;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                var view = feature.state.FindView(frameData.Get<UniversalCameraData>().camera);
                if (view == null || view.diffuse == null)
                    return;
                var resources = frameData.Get<UniversalResourceData>();
                var source = feature.debugView switch
                {
                    DebugView.DiffuseGI => view.diffuse.handle,
                    DebugView.SpecularGI => view.specular.handle,
                    _ => view.debug.handle,
                };
                using var builder = renderGraph.AddRasterRenderPass<Data>("Brixelizer GI Debug", out var data);
                data.material = feature.material;
                data.properties = properties;
                data.source = renderGraph.ImportTexture(source);
                builder.UseTexture(data.source);
                builder.SetRenderAttachment(resources.activeColorTexture, 0);
                properties.SetVector(ScreenSizeId, new Vector4(view.width, view.height, 1f / view.width, 1f / view.height));
                builder.SetRenderFunc((Data d, RasterGraphContext context) =>
                {
                    d.properties.SetTexture(DebugTextureId, d.source);
                    context.cmd.DrawProcedural(Matrix4x4.identity, d.material, 2, MeshTopology.Triangles, 3, 1, d.properties);
                });
            }
        }
    }
}
