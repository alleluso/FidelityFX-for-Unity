using FidelityFX.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace FidelityFX.SSSR.Editor
{
    /// <summary>Default inspector, without the Script field, under the package's header, with the GPU time and the
    /// requirements checklist.</summary>
    [CustomEditor(typeof(SSSRFeature))]
    sealed class SSSRFeatureEditor : UnityEditor.Editor
    {
        static readonly string[] Excluded = { "m_Script" };
        // The cubemap settings only apply to the Cubemap fallback.
        static readonly string[] ExcludedWithProbes = { "m_Script", "environment", "environmentIntensity" };
        const float GpuSmoothingSeconds = 1f;

        Texture2D logo;
        UniversalRendererData renderer;
        float gpuMs;
        double lastSample, nextRepaint;

        void OnEnable()
        {
            renderer = FidelityFXInspector.RendererOf(target);
            logo = FidelityFXInspector.Load("Editor/SSSR/Logos/logo.png");
            EditorApplication.update += Refresh;
        }

        void OnDisable() => EditorApplication.update -= Refresh;

        // Samples the GPU time every editor update in Play mode, averaged over about a second, and repaints 4 times a second.
        void Refresh()
        {
            double now = EditorApplication.timeSinceStartup;
            float elapsed = (float)(now - lastSample);
            lastSample = now;
            if (!EditorApplication.isPlaying)
                return;
            float ms = ((SSSRFeature)target).GpuMs(out _);
            gpuMs = gpuMs == 0f ? ms : Mathf.Lerp(gpuMs, ms, 1f - Mathf.Exp(-elapsed / GpuSmoothingSeconds));
            if (now < nextRepaint)
                return;
            nextRepaint = now + 0.25;
            Repaint();
        }

        public override void OnInspectorGUI()
        {
            FidelityFXInspector.Header(logo);

            serializedObject.Update();
            bool probes = serializedObject.FindProperty("reflectionFallback").enumValueIndex == (int)SSSRFeature.ReflectionFallback.ReflectionProbes;
            // Wide enough for "Temporal Variance Guided Tracing".
            float labelWidth = EditorGUIUtility.labelWidth;
            EditorGUIUtility.labelWidth = Mathf.Max(labelWidth, 210f);
            DrawPropertiesExcluding(serializedObject, probes ? ExcludedWithProbes : Excluded);
            EditorGUIUtility.labelWidth = labelWidth;
            serializedObject.ApplyModifiedProperties();
            EditorGUILayout.Space();

            var feature = (SSSRFeature)target;
            if (feature.Status == 1)
            {
                if (!EditorApplication.isPlaying)
                    gpuMs = feature.GpuMs(out _);
                using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
                {
                    EditorGUILayout.LabelField("Stats", EditorStyles.boldLabel);
                    feature.GpuMs(out int dispatches);
                    EditorGUILayout.LabelField("GPU SSSR", $"{gpuMs:F2} ms ({dispatches} dispatches)");
                }
                EditorGUILayout.Space();
            }

            using (FidelityFXInspector.BeginRequirements())
            {
                // The Cubemap fallback needs nothing from URP's probes, so plain Deferred works too.
                FidelityFXInspector.RenderingPathRow(renderer, deferred: !probes);
                if (probes)
                    FidelityFXInspector.Row(SSSRFeature.ProbeBlending ? FidelityFXInspector.Result.Passed : FidelityFXInspector.Result.Failed,
                        "Reflection Probe Blending", "Turn on Probe Blending in the URP asset's Lighting > Reflection Probes.");
                else
                    NoUrpReflectionsRow();
                FidelityFXInspector.Direct3DRows();
                bool loaded = SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D12 && SSSRNative.Load();
                FidelityFXInspector.PluginRows(loaded, FidelityFXNative.ShaderModel6_2);
                BrixelizerSpecularRow();
            }
        }

        // With the Cubemap fallback URP still adds its own reflections in the G-buffer pass (probes, and the sky's for what
        // they don't cover), and SSSR adds its reflections on top: both would count. Checked in the open scenes.
        static void NoUrpReflectionsRow()
        {
            int probes = 0;
            foreach (var probe in Object.FindObjectsByType<ReflectionProbe>(FindObjectsSortMode.None))
                if (probe.isActiveAndEnabled)
                    probes++;
            bool sky = RenderSettings.reflectionIntensity > 0f;
            string help = probes > 0 && sky ? $"{probes} reflection probe(s) are active and the environment reflections are on"
                : probes > 0 ? $"{probes} reflection probe(s) are active" : "The environment reflections are on";
            FidelityFXInspector.Row(probes == 0 && !sky ? FidelityFXInspector.Result.Passed : FidelityFXInspector.Result.Failed,
                "No URP Reflections", help + ": URP adds them too, so reflections count twice. With the Cubemap fallback, " +
                "remove the probes and set Lighting > Environment > Environment Reflections > Intensity Multiplier to 0, " +
                "or use the Reflection Probes fallback.");
        }

        // SSSR replaces Brixelizer GI's specular: with both on, reflections are counted twice. Found by reflection, so
        // the SSSR editor doesn't depend on Brixelizer GI's assembly.
        void BrixelizerSpecularRow()
        {
            if (renderer == null)
                return;
            foreach (var feature in renderer.rendererFeatures)
            {
                if (feature == null || feature.GetType().Name != "BrixelizerGIFeature" || !feature.isActive)
                    continue;
                var specular = new SerializedObject(feature).FindProperty("specular");
                bool on = specular != null && specular.boolValue;
                FidelityFXInspector.Row(on ? FidelityFXInspector.Result.Failed : FidelityFXInspector.Result.Passed,
                    "Brixelizer GI Specular Off", "SSSR replaces Brixelizer GI's specular: turn off Specular on Brixelizer GI.");
            }
        }
    }
}
