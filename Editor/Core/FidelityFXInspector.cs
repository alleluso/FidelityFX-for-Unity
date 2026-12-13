using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace FidelityFX.Editor
{
    /// <summary>
    /// Pieces every effect's inspector shares: the header (the effect's logo left, AMD's branding right), and the
    /// requirements checklist with its common rows.
    /// </summary>
    public static class FidelityFXInspector
    {
        public const string PackagePath = "Packages/com.alleluso.fidelityfx-unity/";

        const float HeaderHeight = 35;
        const float Gap = 8;
        const float Padding = 16;

        public enum Result { Passed, Failed, Unchecked }

        static Texture2D brand;

        /// <summary>A texture of the package, by its path inside it.</summary>
        public static Texture2D Load(string path) => AssetDatabase.LoadAssetAtPath<Texture2D>(PackagePath + path);

        /// <summary>The renderer a feature belongs to (features are sub-assets of their renderer), or null.</summary>
        public static UniversalRendererData RendererOf(Object feature) =>
            AssetDatabase.LoadMainAssetAtPath(AssetDatabase.GetAssetPath(feature)) as UniversalRendererData;

        /// <summary>
        /// The effect's logo on the left and AMD's branding on the right at half its height,
        /// both top-anchored. Both logos occupy equal horizontal space and shrink together
        /// when the inspector is too narrow. Without a logo, <paramref name="title"/> in its place.
        /// </summary>
        public static void Header(Texture2D logo, string title = null)
        {
            if (brand == null)
                brand = Load("Editor/Core/Logos/brand.png");

            GUILayout.Space(Padding);
            Rect row = EditorGUILayout.GetControlRect(false, HeaderHeight);

            float brandHeight = HeaderHeight * 0.5f;
            float brandAspect = (float)brand.width / brand.height;
            float brandWidth = brandHeight * brandAspect;

            if (logo == null)
            {
                GUI.DrawTexture(
                    new Rect(row.xMax - brandWidth, row.y, brandWidth, brandHeight),
                    brand);

                GUI.Label(
                    new Rect(row.x, row.y, row.width - brandWidth - Gap, row.height),
                    title,
                    EditorStyles.largeLabel);

                return;
            }

            float logoAspect = (float)logo.width / logo.height;

            // Use the wider aspect ratio to determine a shared horizontal allocation.
            float sharedAspect = Mathf.Max(logoAspect, brandAspect);

            // Both logos receive the same horizontal space.
            float totalAspect = sharedAspect * 2f;

            // Calculate a common scale that fits the available width and height.
            float height = Mathf.Min(
                row.height,
                (row.width - Gap) / totalAspect);

            float logoWidth = height * logoAspect;
            float scaledBrandHeight = height * 0.5f;
            float scaledBrandWidth = scaledBrandHeight * brandAspect;

            GUI.DrawTexture(
                new Rect(row.x, row.y, logoWidth, height),
                logo,
                ScaleMode.ScaleToFit);

            GUI.DrawTexture(
                new Rect(row.xMax - scaledBrandWidth, row.y, scaledBrandWidth, scaledBrandHeight),
                brand,
                ScaleMode.ScaleToFit);
        }

        /// <summary>The checklist's box and title; the rows go inside.</summary>
        public static EditorGUILayout.VerticalScope BeginRequirements()
        {
            var scope = new EditorGUILayout.VerticalScope(EditorStyles.helpBox);
            EditorGUILayout.LabelField("Requirements", EditorStyles.boldLabel);
            return scope;
        }

        /// <summary>The renderer's rendering path: Deferred+, or Deferred as well when <paramref name="deferred"/>.</summary>
        public static void RenderingPathRow(UniversalRendererData renderer, bool deferred)
        {
            bool passed = renderer == null || (deferred ? renderer.usesDeferredLighting : renderer.renderingMode == RenderingMode.DeferredPlus);
            Row(passed ? Result.Passed : Result.Failed, "Rendering Path",
                $"The renderer uses {renderer?.renderingMode}. Only {(deferred ? "Deferred / Deferred+" : "Deferred+")} is supported.");
        }

        /// <summary>Direct3D 12 in the editor and first in the Windows Graphics APIs.</summary>
        public static void Direct3DRows()
        {
            var editorApi = SystemInfo.graphicsDeviceType;
            Row(editorApi == GraphicsDeviceType.Direct3D12 ? Result.Passed : Result.Failed, "Direct3D 12 - Editor",
                $"The editor runs on {editorApi}: put Direct3D 12 first in the Windows Graphics APIs and restart.");
            var playerApi = PlayerSettings.GetGraphicsAPIs(BuildTarget.StandaloneWindows64)[0];
            Row(playerApi == GraphicsDeviceType.Direct3D12 ? Result.Passed : Result.Failed, "Direct3D 12 - Windows Builds",
                $"Builds run on {playerApi}: put Direct3D 12 first in the Windows Graphics APIs.");
        }

        /// <summary>The native plugin loaded and matching the effect's bindings (<paramref name="effectLoaded"/>), and the
        /// device's shader model, which only a Direct3D 12 device with the plugin can report.</summary>
        public static void PluginRows(bool effectLoaded, int shaderModel)
        {
            bool d3d12 = SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D12;
            Row(d3d12 && !effectLoaded ? Result.Failed : Result.Passed, "Native Plugin",
                FidelityFXNative.Dll + ".dll is missing or doesn't match the C# side.");
            int reported = effectLoaded ? FidelityFXNative.ShaderModel : 0;
            var result = reported == 0 ? Result.Unchecked : reported >= shaderModel ? Result.Passed : Result.Failed;
            Row(result, $"Shader Model {shaderModel >> 4}.{shaderModel & 0xf}",
                result == Result.Failed ? $"The GPU reports {reported >> 4}.{reported & 0xf}." : "Checked on a Direct3D 12 device with the plugin loaded.");
        }

        /// <summary>A checklist row: a pass, fail or unchecked icon and its label, with <paramref name="help"/> under it
        /// unless it passed.</summary>
        public static void Row(Result result, string label, string help)
        {
            string icon = result switch
            {
                Result.Passed => "TestPassed",
                Result.Failed => "TestFailed",
                _ => "TestIgnored"
            };
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Label(EditorGUIUtility.IconContent(icon), GUILayout.Width(18), GUILayout.Height(EditorGUIUtility.singleLineHeight));
                EditorGUILayout.LabelField(label);
            }
            if (result == Result.Passed)
                return;
            using (new EditorGUI.IndentLevelScope())
                EditorGUILayout.LabelField(help, EditorStyles.wordWrappedMiniLabel);
        }
    }
}
