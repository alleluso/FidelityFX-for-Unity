using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace FidelityFX.SSSR
{
    /// <summary>
    /// AMD FidelityFX Stochastic Screen Space Reflections, with its reflections denoiser, through the package's native
    /// plugin (D3D12). After the deferred lights (and Brixelizer GI) it turns the G-buffer into SSSR's inputs, dispatches
    /// SSSR on Unity's command list, and adds SSSR's reflections to the lit colour. What misses and rough surfaces reflect
    /// is the Reflection Fallback: a cubemap, as AMD's SSSR does (the scene then has no URP reflections of its own), or
    /// URP's reflection probes, evaluated per pixel and handed to SSSR (patches/sssr-pixel-fallback.patch), which then
    /// replaces them: they're turned off for the G-buffer pass (Deferred+ with Reflection Probe Blending).
    /// </summary>
    [DisallowMultipleRendererFeature("FidelityFX SSSR")]
    [Tooltip("AMD FidelityFX Stochastic Screen Space Reflections: denoised glossy reflections of what's on screen, " +
             "falling back to a cubemap or to URP's reflection probes. D3D12, Deferred rendering path.")]
    [HelpURL("https://gpuopen.com/fidelityfx-sssr/")]
    public class SSSRFeature : ScriptableRendererFeature
    {
        public enum SamplesPerQuad { One = 1, Two = 2, Four = 4 }
        public enum ReflectionFallback { Cubemap, ReflectionProbes }
        public enum DebugView { None, Reflections, Fallback, HitsOnly }

        [Header("Reflections")]
        [Tooltip("SSSR's reflections multiplier. 1 is physically correct.")]
        [SerializeField, Min(0)] float intensity = 1f;
        [Tooltip("What rays that miss and surfaces above the roughness threshold reflect. Cubemap: the Environment cubemap, " +
                 "as AMD's SSSR does; URP still adds its own reflections, so the scene needs no reflection probes and no " +
                 "environment reflections. Reflection Probes: URP's blended, box-projected probes, which SSSR replaces " +
                 "(Deferred+, Probe Blending).")]
        [SerializeField] ReflectionFallback reflectionFallback = ReflectionFallback.Cubemap;
        [Tooltip("Cubemap fallback: the cubemap. Empty: the scene's default reflection.")]
        [SerializeField] Texture environment;
        [Tooltip("Cubemap fallback: the cubemap's multiplier (iblFactor; 1 for an HDR cubemap).")]
        [SerializeField, Min(0)] float environmentIntensity = 1f;

        [Header("Tracing")]
        [Tooltip("Surfaces rougher than this (perceptual) trace no rays and take the fallback.")]
        [SerializeField, Range(0, 1)] float roughnessThreshold = 0.2f;
        [Tooltip("Thickness the depth buffer is assumed to have, for accepting hits. Higher: streaks; lower: holes.")]
        [SerializeField, Min(0)] float depthBufferThickness = 0.015f;
        [Tooltip("Rays per 2x2 quad at least; variance-guided tracing adds up to 4.")]
        [SerializeField] SamplesPerQuad samplesPerQuad = SamplesPerQuad.One;
        [Tooltip("Trace an extra ray where the reflection changed from last frame by more than the variance threshold.")]
        [SerializeField] bool temporalVarianceGuidedTracing = true;
        [Tooltip("Luminance change between frames that triggers an extra ray.")]
        [SerializeField, Min(0)] float varianceThreshold = 0f;
        [Tooltip("Depth-hierarchy lookups per ray at most. Most rays end after about 20.")]
        [SerializeField, Range(1, 256)] int maxTraversalIntersections = 128;
        [Tooltip("A ray loop stops early when fewer threads than this are still marching.")]
        [SerializeField, Range(0, 64)] int minTraversalOccupancy = 4;
        [Tooltip("Finest depth-hierarchy mip rays use. Mirrors always use 0.")]
        [SerializeField, Range(0, 6)] int mostDetailedMip = 0;

        [Header("Denoiser")]
        [Tooltip("How much history the denoiser keeps. Higher: less noise, more ghosting.")]
        [SerializeField, Range(0, 1)] float temporalStabilityFactor = 0.7f;

        [Header("Debug")]
        [Tooltip("Full-screen radiance, before the BRDF. Reflections: SSSR's output. Fallback: what misses and rough " +
                 "surfaces get. Hits Only: SSSR with a black fallback, so only what it found on screen, by its confidence.")]
        [SerializeField] DebugView debugView;
        [Tooltip("Hidden/FidelityFX/SSSR: inputs, composite and debug passes.")]
        [SerializeField] Shader shader;

        Material material;
        SSSRPass pass;
        ProbesPass probesOff, probesOn;
        State state;
        static bool warnedAtlas;

        /// <summary>GPU time of the last timed frame's SSSR dispatches, in milliseconds, and their count.</summary>
        public float GpuMs(out int dispatches)
        {
            dispatches = 0;
            return state != null ? SSSRNative.SSSR_GetGpuMs(out dispatches) : 0f;
        }

        /// <summary>The plugin's SSSR status: 1 running, 0 waiting, negative failed (see sssr.cpp).</summary>
        public int Status => state != null ? SSSRNative.SSSR_GetStatus() : 0;

        public override void Create()
        {
            if (shader == null)
                shader = Shader.Find("Hidden/FidelityFX/SSSR");
            if (material == null && shader != null)
                material = CoreUtils.CreateEngineMaterial(shader);
            // After Brixelizer GI's composite and lit history, which run at the same event.
            pass = new SSSRPass(this) { renderPassEvent = RenderPassEvent.AfterRenderingDeferredLights + 1 };
            pass.ConfigureInput(ScriptableRenderPassInput.Depth | ScriptableRenderPassInput.Motion);
            probesOff = new ProbesPass(false) { renderPassEvent = RenderPassEvent.BeforeRenderingGbuffer };
            probesOn = new ProbesPass(true) { renderPassEvent = RenderPassEvent.AfterRenderingGbuffer };
        }

        /// <summary>
        /// Whether the active pipeline asset blends reflection probes (always with the GPU Resident Drawer). Without it each
        /// renderer samples its own probe (bound per object), which can't be turned off for the G-buffer pass, so SSSR is
        /// skipped.
        /// </summary>
        public static bool ProbeBlending =>
            UniversalRenderPipeline.asset is { } asset
            && (asset.reflectionProbeBlending || asset.gpuResidentDrawerMode != GPUResidentDrawerMode.Disabled);

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            if (material == null || !FidelityFXCameras.Supported(renderingData.cameraData) || !SSSRNative.Load()
                || (reflectionFallback == ReflectionFallback.ReflectionProbes && !ProbeBlending))
                return;
            bool probes = reflectionFallback == ReflectionFallback.ReflectionProbes;
            if (probes && !ProbeAtlas.Found)
            {
                if (!warnedAtlas)
                    Debug.LogError("FidelityFX SSSR: URP's reflection probe atlas wasn't found (URP changed?); the Reflection Probes fallback is off.");
                warnedAtlas = true;
                return;
            }
            state ??= new State();
            if (SSSRNative.SSSR_GetStatus() < 0)
                return;
            state.ReleaseUnusedViews();
            // The camera's view is settled here, before the G-buffer pass: its probes go dark only if SSSR then replaces them.
            if (state.GetView(renderingData.cameraData.camera) == null)
                return;
            if (probes)
            {
                renderer.EnqueuePass(probesOff);
                renderer.EnqueuePass(probesOn);
            }
            renderer.EnqueuePass(pass);
        }

        protected override void Dispose(bool disposing)
        {
            state?.Dispose();
            state = null;
            CoreUtils.Destroy(material);
            material = null;
        }

        /// <summary>
        /// URP's reflection-probe atlas (Deferred+ keeps every visible probe in it), read through URP's internals: it isn't
        /// public, and the probes have to be restored after the G-buffer pass.
        /// </summary>
        static class ProbeAtlas
        {
            const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            static readonly FieldInfo ForwardLights = typeof(UniversalRenderer).GetField("m_ForwardLights", Flags);
            static readonly PropertyInfo Manager = ForwardLights?.FieldType.GetProperty("reflectionProbeManager", Flags);
            static readonly PropertyInfo Atlas = Manager?.PropertyType.GetProperty("atlasRT", Flags);

            public static bool Found => Atlas != null;

            public static Texture Get(ScriptableRenderer renderer) =>
                Found && renderer is UniversalRenderer ? Atlas.GetValue(Manager.GetValue(ForwardLights.GetValue(renderer))) as Texture : null;
        }

        /// <summary>
        /// Turns URP's reflection probes off for the G-buffer pass (before it) and back on (after it). Off, the probe atlas
        /// is black and the sky cubemap's intensity 0, so the G-buffer pass adds no probe reflection to the lit image and the
        /// composite only adds SSSR's, under the same BRDF and occlusion: nothing is subtracted, so the lit image's
        /// precision (LDR, B10G11R11) doesn't matter. Back on for everything after it that reads probes (forward and
        /// transparent objects); the deferred lights don't.
        /// </summary>
        sealed class ProbesPass : ScriptableRenderPass
        {
            static readonly int AtlasId = Shader.PropertyToID("urp_ReflProbes_Atlas");
            static readonly int SkyDecodeId = Shader.PropertyToID("_GlossyEnvironmentCubeMap_HDR");
            readonly bool on;

            class Data
            {
                public Texture atlas;
                public Vector4 skyDecode;
            }

            public ProbesPass(bool on) => this.on = on;

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                if (frameData.Get<UniversalRenderingData>().renderingMode != RenderingMode.DeferredPlus)
                    return;
                var atlas = on ? ProbeAtlas.Get(frameData.Get<UniversalCameraData>().renderer) : Texture2D.blackTexture;
                if (atlas == null)
                    return;
                using var builder = renderGraph.AddUnsafePass<Data>(on ? "SSSR Probes On" : "SSSR Probes Off", out var data);
                data.atlas = atlas;
                data.skyDecode = on ? ReflectionProbe.defaultTextureHDRDecodeValues : Vector4.zero;
                builder.AllowPassCulling(false);
                builder.AllowGlobalStateModification(true);
                builder.SetRenderFunc((Data d, UnsafeGraphContext context) =>
                {
                    context.cmd.SetGlobalTexture(AtlasId, d.atlas);
                    context.cmd.SetGlobalVector(SkyDecodeId, d.skyDecode);
                });
            }
        }

        /// <summary>The views of the cameras SSSR runs for.</summary>
        sealed class State : IDisposable
        {
            const float UnusedViewSeconds = 1f;
            readonly Dictionary<Camera, View> views = new();
            readonly List<Camera> unused = new();
            /// <summary>The plugin's views per effect: its descriptor budget (Native~/src/ffxu_core.h).</summary>
            const int MaxViews = 1;
            public readonly IntPtr renderEvent = FidelityFXNative.FFXU_GetRenderEventFunc();
            public readonly int eventId = SSSRNative.SSSR_GetEventId();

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

            /// <summary>Frees the views of destroyed cameras, and of disabled ones not rendered for a second (a timeline
            /// cutting between cameras).</summary>
            public void ReleaseUnusedViews()
            {
                float now = Time.realtimeSinceStartup;
                foreach (var pair in views)
                    if (pair.Key == null || (!pair.Key.isActiveAndEnabled && now - pair.Value.lastRendered > UnusedViewSeconds))
                        unused.Add(pair.Key);
                foreach (var camera in unused)
                {
                    views[camera].Dispose();
                    views.Remove(camera);
                }
                unused.Clear();
            }

            public void Dispose()
            {
                foreach (var view in views.Values)
                    view.Dispose();
                views.Clear();
            }
        }

        /// <summary>One camera: its SSSR context in the plugin (by id), its textures, and last frame's camera.</summary>
        sealed class View : IDisposable
        {
            public readonly int id;
            public NativeTarget depth, normal, roughness, motion, color, fallback, output;
            public int width, height;
            public Matrix4x4 prevViewProjection;
            public bool hasHistory;
            public float lastRendered;
            public int lastFrame; // Time.frameCount

            public View(int id) => this.id = id;

            public void Resize(int newWidth, int newHeight)
            {
                if (newWidth == width && newHeight == height && output != null)
                    return;
                ReleaseTargets();
                width = newWidth;
                height = newHeight;
                depth = new NativeTarget("SSSR Depth", width, height, GraphicsFormat.R32_SFloat, false);
                normal = new NativeTarget("SSSR Normal", width, height, GraphicsFormat.R16G16B16A16_SFloat, false);
                roughness = new NativeTarget("SSSR Roughness", width, height, GraphicsFormat.R8_UNorm, false);
                motion = new NativeTarget("SSSR Motion", width, height, GraphicsFormat.R16G16_SFloat, false);
                color = new NativeTarget("SSSR Color", width, height, GraphicsFormat.R16G16B16A16_SFloat, false);
                fallback = new NativeTarget("SSSR Fallback", width, height, GraphicsFormat.R16G16B16A16_SFloat, false);
                output = new NativeTarget("SSSR Reflections", width, height, GraphicsFormat.R16G16B16A16_SFloat, true);
                hasHistory = false;
            }

            void ReleaseTargets()
            {
                foreach (var target in new[] { depth, normal, roughness, motion, color, fallback, output })
                    target?.Dispose();
            }

            public void Dispose()
            {
                SSSRNative.SSSR_ReleaseView(id);
                ReleaseTargets();
            }
        }

        class SSSRPass : ScriptableRenderPass
        {
            static readonly int MotionVectorsId = Shader.PropertyToID("_SSSR_MotionVectors");
            static readonly int LitColorId = Shader.PropertyToID("_SSSR_LitColor");
            static readonly int GBufferNormalsId = Shader.PropertyToID("_SSSR_GBufferNormals");
            static readonly int CameraDepthId = Shader.PropertyToID("_CameraDepthTexture");
            static readonly int[] GBufferIds = { Shader.PropertyToID("_GBuffer0"), Shader.PropertyToID("_GBuffer1"), Shader.PropertyToID("_GBuffer2") };
            static readonly int ReflectionsId = Shader.PropertyToID("_SSSR_Reflections");
            static readonly int InverseViewProjectionId = Shader.PropertyToID("_SSSR_InverseViewProjection");
            static readonly int CameraPositionId = Shader.PropertyToID("_SSSR_CameraPosition");
            static readonly int ScreenSizeId = Shader.PropertyToID("_SSSR_ScreenSize");
            static readonly int ParamsId = Shader.PropertyToID("_SSSR_Params");
            static readonly int InputParamsId = Shader.PropertyToID("_SSSR_InputParams");
            static readonly int FallbackId = Shader.PropertyToID("_SSSR_Fallback");
            static readonly int EnvironmentId = Shader.PropertyToID("_SSSR_Environment");
            static readonly int EnvironmentParamsId = Shader.PropertyToID("_SSSR_EnvironmentParams");

            readonly SSSRFeature feature;
            readonly MaterialPropertyBlock inputProperties = new(), compositeProperties = new();

            public SSSRPass(SSSRFeature feature)
            {
                this.feature = feature;
                profilingSampler = new ProfilingSampler("FidelityFX SSSR");
            }

            class InputsData
            {
                public Material material;
                public MaterialPropertyBlock properties;
                public TextureHandle gBuffer2, depth, motionVectors, litColor;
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
                public int pass;
                public TextureHandle gBuffer0, gBuffer1, gBuffer2, depth, reflections, fallback;
                public Texture environment;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                var resources = frameData.Get<UniversalResourceData>();
                var cameraData = frameData.Get<UniversalCameraData>();
                var gBuffer = resources.gBuffer;
                if (gBuffer == null || gBuffer.Length < 3 || !gBuffer[0].IsValid() || !gBuffer[1].IsValid() || !gBuffer[2].IsValid()
                    || !resources.motionVectorColor.IsValid() || !resources.cameraDepthTexture.IsValid())
                    return;

                bool probes = feature.reflectionFallback == ReflectionFallback.ReflectionProbes;
                // The probes are only off for the G-buffer pass in Deferred+ (ProbesPass); elsewhere they'd count twice.
                if (probes && frameData.Get<UniversalRenderingData>().renderingMode != RenderingMode.DeferredPlus)
                    return;
                var view = feature.state.GetView(cameraData.camera);
                if (view == null)
                    return;
                bool hitsOnly = feature.debugView == DebugView.HitsOnly;
                var target = cameraData.cameraTargetDescriptor;
                view.Resize(target.width, target.height);

                // SSSR gets top-down images (the Inputs pass mirrors Unity's upside-down render textures) and the
                // matching unflipped, reversed-Z projection. The composite works on Unity's textures, with the flipped
                // projection they were rendered with.
                var viewMatrix = cameraData.GetViewMatrix();
                var projection = GL.GetGPUProjectionMatrix(cameraData.GetProjectionMatrix(), false);
                var renderProjection = GL.GetGPUProjectionMatrix(cameraData.GetProjectionMatrix(), true);
                var viewProjection = projection * viewMatrix;
                if (!view.hasHistory)
                    view.prevViewProjection = viewProjection;
                var cameraPosition = cameraData.camera.transform.position;
                var screenSize = new Vector4(view.width, view.height, 1f / view.width, 1f / view.height);
                var environment = feature.environment != null ? feature.environment : ReflectionProbe.defaultTexture;
                if (environment == null || probes || hitsOnly)
                    environment = CoreUtils.blackCubeTexture;
                var shownEnvironment = feature.environment != null ? feature.environment : ReflectionProbe.defaultTexture;
                if (shownEnvironment == null)
                    shownEnvironment = CoreUtils.blackCubeTexture;

                var frame = new SSSRNative.Frame
                {
                    color = view.color.pointer,
                    depth = view.depth.pointer,
                    motionVectors = view.motion.pointer,
                    normal = view.normal.pointer,
                    roughness = view.roughness.pointer,
                    environment = environment.GetNativeTexturePtr(),
                    fallback = view.fallback.pointer,
                    output = view.output.pointer,
                    invViewProjection = viewProjection.inverse,
                    projection = projection,
                    invProjection = projection.inverse,
                    view = viewMatrix,
                    invView = viewMatrix.inverse,
                    prevViewProjection = view.prevViewProjection,
                    motionVectorScale = Vector2.one,
                    // Negative selects the per-pixel fallback (the patch); otherwise the cubemap's multiplier.
                    iblFactor = probes ? -1f : feature.environmentIntensity,
                    // No history (a new view, or a cut to another camera): the denoiser takes nothing from its history,
                    // which still holds the previous shot.
                    temporalStabilityFactor = view.hasHistory ? feature.temporalStabilityFactor : 0f,
                    depthBufferThickness = feature.depthBufferThickness,
                    roughnessThreshold = feature.roughnessThreshold,
                    varianceThreshold = feature.varianceThreshold,
                    maxTraversalIntersections = (uint)feature.maxTraversalIntersections,
                    minTraversalOccupancy = (uint)feature.minTraversalOccupancy,
                    mostDetailedMip = (uint)feature.mostDetailedMip,
                    samplesPerQuad = (uint)feature.samplesPerQuad,
                    temporalVarianceGuidedTracing = feature.temporalVarianceGuidedTracing ? 1u : 0u,
                    viewId = view.id,
                    width = view.width,
                    height = view.height,
                    depthInverted = SystemInfo.usesReversedZBuffer ? 1 : 0,
                };

                var depthTarget = renderGraph.ImportTexture(view.depth.handle);
                var normalTarget = renderGraph.ImportTexture(view.normal.handle);
                var roughness = renderGraph.ImportTexture(view.roughness.handle);
                var motion = renderGraph.ImportTexture(view.motion.handle);
                var color = renderGraph.ImportTexture(view.color.handle);
                var fallback = renderGraph.ImportTexture(view.fallback.handle);
                var output = renderGraph.ImportTexture(view.output.handle);

                using (var builder = renderGraph.AddRasterRenderPass<InputsData>("SSSR Inputs", out var data))
                {
                    data.material = feature.material;
                    data.properties = inputProperties;
                    data.gBuffer2 = gBuffer[2];
                    data.depth = resources.cameraDepthTexture;
                    data.motionVectors = resources.motionVectorColor;
                    data.litColor = resources.activeColorTexture;
                    builder.UseTexture(gBuffer[2]);
                    builder.UseTexture(resources.cameraDepthTexture);
                    builder.UseTexture(resources.motionVectorColor);
                    builder.UseTexture(resources.activeColorTexture);
                    builder.SetRenderAttachment(depthTarget, 0);
                    builder.SetRenderAttachment(normalTarget, 1);
                    builder.SetRenderAttachment(roughness, 2);
                    builder.SetRenderAttachment(motion, 3);
                    // This frame's lit colour (with Brixelizer GI when it runs): what rays hit.
                    builder.SetRenderAttachment(color, 4);
                    builder.SetRenderAttachment(fallback, 5);
                    // The reflection-probe atlas and cluster data are URP's globals.
                    builder.UseAllGlobalTextures(true);
                    inputProperties.Clear();
                    inputProperties.SetVector(ScreenSizeId, screenSize);
                    inputProperties.SetMatrix(InverseViewProjectionId, (renderProjection * viewMatrix).inverse);
                    inputProperties.SetVector(CameraPositionId, cameraPosition);
                    inputProperties.SetVector(InputParamsId, new Vector4(probes && !hitsOnly ? 1f : 0f, 0f));
                    builder.SetRenderFunc((InputsData d, RasterGraphContext context) =>
                    {
                        d.properties.SetTexture(GBufferIds[2], d.gBuffer2);
                        d.properties.SetTexture(GBufferNormalsId, d.gBuffer2);
                        d.properties.SetTexture(CameraDepthId, d.depth);
                        d.properties.SetTexture(MotionVectorsId, d.motionVectors);
                        d.properties.SetTexture(LitColorId, d.litColor);
                        context.cmd.DrawProcedural(Matrix4x4.identity, d.material, 0, MeshTopology.Triangles, 3, 1, d.properties);
                    });
                }

                // AMD: the output has to be cleared before every dispatch.
                using (var builder = renderGraph.AddRasterRenderPass<CompositeData>("SSSR Clear", out _))
                {
                    builder.SetRenderAttachment(output, 0);
                    builder.AllowPassCulling(false);
                    builder.SetRenderFunc((CompositeData d, RasterGraphContext context) =>
                        context.cmd.ClearRenderTarget(false, true, Color.clear));
                }

                int slot = SSSRNative.SSSR_SubmitFrame(ref frame);
                using (var builder = renderGraph.AddUnsafePass<DispatchData>("SSSR Dispatch", out var data))
                {
                    data.renderEvent = feature.state.renderEvent;
                    data.eventId = feature.state.eventId;
                    data.slot = slot;
                    foreach (var input in new[] { depthTarget, normalTarget, roughness, motion, color, fallback })
                        builder.UseTexture(input);
                    builder.UseTexture(output, AccessFlags.ReadWrite);
                    builder.AllowPassCulling(false);
                    builder.SetRenderFunc((DispatchData d, UnsafeGraphContext context) =>
                        context.cmd.IssuePluginEventAndData(d.renderEvent, d.eventId, (IntPtr)d.slot));
                }

                // The reflection-probe atlas, cluster data and SSAO are URP's globals.
                void Composite(string name, TextureHandle target, int shaderPass, float debugView, MaterialPropertyBlock properties)
                {
                    using var builder = renderGraph.AddRasterRenderPass<CompositeData>(name, out var data);
                    data.material = feature.material;
                    data.properties = properties;
                    data.pass = shaderPass;
                    data.gBuffer0 = gBuffer[0];
                    data.gBuffer1 = gBuffer[1];
                    data.gBuffer2 = gBuffer[2];
                    data.depth = resources.cameraDepthTexture;
                    data.reflections = output;
                    data.fallback = fallback;
                    data.environment = shownEnvironment;
                    foreach (var input in new[] { gBuffer[0], gBuffer[1], gBuffer[2], resources.cameraDepthTexture, output, fallback })
                        builder.UseTexture(input);
                    builder.SetRenderAttachment(target, 0);
                    builder.UseAllGlobalTextures(true);
                    builder.AllowPassCulling(false);
                    properties.Clear();
                    properties.SetMatrix(InverseViewProjectionId, (renderProjection * viewMatrix).inverse);
                    properties.SetVector(CameraPositionId, cameraPosition);
                    properties.SetVector(ScreenSizeId, screenSize);
                    properties.SetVector(ParamsId, new Vector4(feature.intensity, debugView));
                    properties.SetVector(EnvironmentParamsId, new Vector4(feature.environmentIntensity,
                        Mathf.Log(Mathf.Max(shownEnvironment.width, 1), 2f), probes ? 0f : 1f));
                    builder.SetRenderFunc((CompositeData d, RasterGraphContext context) =>
                    {
                        d.properties.SetTexture(GBufferIds[0], d.gBuffer0);
                        d.properties.SetTexture(GBufferIds[1], d.gBuffer1);
                        d.properties.SetTexture(GBufferIds[2], d.gBuffer2);
                        d.properties.SetTexture(CameraDepthId, d.depth);
                        d.properties.SetTexture(ReflectionsId, d.reflections);
                        d.properties.SetTexture(FallbackId, d.fallback);
                        d.properties.SetTexture(EnvironmentId, d.environment);
                        context.cmd.DrawProcedural(Matrix4x4.identity, d.material, d.pass, MeshTopology.Triangles, 3, 1, d.properties);
                    });
                }

                Composite("SSSR Composite", resources.activeColorTexture, feature.debugView == DebugView.None ? 1 : 2,
                    (float)feature.debugView, compositeProperties);

                view.prevViewProjection = viewProjection;
                view.hasHistory = true;
            }
        }
    }
}
