using UnityEditor;
using UnityEngine;
using FidelityFX;
using FidelityFX.Editor;
using UnityEngine.Rendering.Universal;

namespace BrixelizerGI.Editor
{
    /// <summary>Default inspector, without the Script field (or the Layers field with the Objects source), under the
    /// package's header, with stats and the requirements checklist.</summary>
    [CustomEditor(typeof(BrixelizerGIFeature))]
    sealed class BrixelizerGIFeatureEditor : UnityEditor.Editor
    {
        const double StatsRefreshSeconds = 0.25;
        const float GpuSmoothingSeconds = 1f;
        const uint AtlasBricks = 1 << 18; // FFX_BRIXELIZER_MAX_BRICKS
        static readonly string[] LayersExcluded = { "m_Script" };
        static readonly string[] ObjectsExcluded = { "m_Script", "layers" };

        Texture2D logo;
        UniversalRendererData renderer;
        // Highest per-update counts since the inspector opened: a static cascade only does work on the frames
        // something changes, so the last frame alone usually reads zero.
        uint peakReferences, peakTriangleBytes, peakBricks;
        // GPU times averaged over about a second: single frames jump by milliseconds.
        float gpuUpdateMs, gpuGIMs;
        double nextRepaint, lastSample;

        void OnEnable()
        {
            EditorApplication.update += RefreshStats;
            logo = FidelityFXInspector.Load("Editor/BrixelizerGI/Logos/logo.png");
            renderer = FidelityFXInspector.RendererOf(target);
        }

        void OnDisable() => EditorApplication.update -= RefreshStats;

        // Samples every editor update, so the peaks and averages see every frame, and repaints a few times a second.
        void RefreshStats()
        {
            double now = EditorApplication.timeSinceStartup;
            float elapsed = (float)(now - lastSample);
            lastSample = now;
            if (!EditorApplication.isPlaying)
                return;
            Sample(1f - Mathf.Exp(-elapsed / GpuSmoothingSeconds));
            if (now < nextRepaint)
                return;
            nextRepaint = now + StatsRefreshSeconds;
            Repaint();
        }

        void Sample(float blend)
        {
            var stats = ((BrixelizerGIFeature)target).Stats;
            if (stats.status != 1)
                return;
            peakReferences = Max(peakReferences, stats.staticReferences, stats.dynamicReferences);
            peakTriangleBytes = Max(peakTriangleBytes, stats.staticTriangles, stats.dynamicTriangles);
            peakBricks = Max(peakBricks, stats.staticBricks, stats.dynamicBricks);
            // The first sample starts the averages instead of rising to them from zero.
            if (gpuGIMs == 0f)
                blend = 1f;
            gpuUpdateMs = Mathf.Lerp(gpuUpdateMs, stats.gpuUpdateMs, blend);
            gpuGIMs = Mathf.Lerp(gpuGIMs, stats.gpuGIMs, blend);
        }

        public override void OnInspectorGUI()
        {
            FidelityFXInspector.Header(logo);

            serializedObject.Update();
            bool objects = serializedObject.FindProperty("source").enumValueIndex == (int)SceneSource.Objects;
            DrawPropertiesExcluding(serializedObject, objects ? ObjectsExcluded : LayersExcluded);
            serializedObject.ApplyModifiedProperties();

            EditorGUILayout.Space();
            DrawStats();
            DrawCompatibility();
        }

        void DrawStats()
        {
            var stats = ((BrixelizerGIFeature)target).Stats;
            if (stats.status != 1)
                return;
            // Outside Play mode the inspector only repaints now and then: take what the plugin has.
            if (!EditorApplication.isPlaying)
                Sample(1f);

            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.LabelField("Stats", EditorStyles.boldLabel);
                    if (GUILayout.Button("Reset Peaks", EditorStyles.miniButton, GUILayout.ExpandWidth(false)))
                        peakReferences = peakTriangleBytes = peakBricks = 0;
                }
                Budget("References per update", peakReferences, serializedObject.FindProperty("maxReferences").intValue);
                Budget("Triangle bytes per update", peakTriangleBytes, serializedObject.FindProperty("triangleSwapSize").intValue);
                Budget("Bricks per update", peakBricks, serializedObject.FindProperty("maxBricksPerBake").intValue);
                EditorGUILayout.LabelField("Free atlas bricks", $"{stats.freeBricks:N0} / {AtlasBricks:N0}");
                EditorGUILayout.LabelField("Instances", $"{stats.instanceCount:N0} ({stats.bufferCount:N0} buffers)");
                EditorGUILayout.LabelField("GPU update", $"{gpuUpdateMs:F2} ms");
                EditorGUILayout.LabelField("GPU GI", $"{gpuGIMs:F2} ms ({stats.gpuDispatches} dispatches)");
                EditorGUILayout.LabelField("Scratch buffer", $"{stats.scratchBytes / (1024f * 1024f):F1} MB");
            }
            EditorGUILayout.Space();
        }

        static uint Max(uint a, uint b, uint c) => System.Math.Max(a, System.Math.Max(b, c));

        // Peak against its limit, red once the limit is reached: work past it is dropped.
        static void Budget(string label, uint peak, int limit)
        {
            var style = peak >= limit ? new GUIStyle(EditorStyles.label) { normal = { textColor = new Color(1f, 0.4f, 0.4f) } } : EditorStyles.label;
            EditorGUILayout.LabelField(label, $"peak {peak:N0} / {limit:N0}", style);
        }

        void DrawCompatibility()
        {
            using (FidelityFXInspector.BeginRequirements())
            {
                FidelityFXInspector.RenderingPathRow(renderer, deferred: true);
                FidelityFXInspector.Direct3DRows();
                bool loaded = SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Direct3D12 && BrixelizerGINative.Load();
                FidelityFXInspector.PluginRows(loaded, FidelityFXNative.ShaderModel6_6);
            }
        }
    }
}
