using System;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

namespace FidelityFX
{
    /// <summary>
    /// The package's native plugin, fidelityfx_unity_dx12.dll (built from Native~): its shared core. Each effect has its
    /// own bindings on top (e.g. BrixelizerGINative).
    /// </summary>
    public static class FidelityFXNative
    {
        public const string Dll = "fidelityfx_unity_dx12";

        /// <summary>D3D_SHADER_MODEL values (0x66 for 6.6).</summary>
        public const int ShaderModel6_2 = 0x62, ShaderModel6_6 = 0x66;

        [DllImport(Dll)] static extern int FFXU_GetShaderModel();
        /// <summary>The render event every effect issues with its own event id; the plugin routes it.</summary>
        [DllImport(Dll)] public static extern IntPtr FFXU_GetRenderEventFunc();

        static bool loaded, available;

        /// <summary>Whether the plugin runs here: a Direct3D 12 device and the DLL present. Logs once why not.</summary>
        public static bool Available
        {
            get
            {
                if (loaded)
                    return available;
                loaded = true;
                if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12)
                {
                    Debug.LogWarning("FidelityFX for Unity needs Direct3D 12; its effects are off for " + SystemInfo.graphicsDeviceType + ".");
                    return false;
                }
                try
                {
                    FFXU_GetShaderModel();
                    available = true;
                }
                catch (DllNotFoundException)
                {
                    Debug.LogWarning("FidelityFX for Unity is off: fidelityfx_unity_dx12.dll isn't built yet. Run the package's Native~/build.bat.");
                }
                catch (EntryPointNotFoundException)
                {
                    Debug.LogError("fidelityfx_unity_dx12.dll is older than the package's C# code: rebuild it with Native~/build.bat.");
                }
                return available;
            }
        }

        /// <summary>The device's highest shader model (D3D_SHADER_MODEL, 0x66 for 6.6), or 0 when the plugin doesn't run.</summary>
        public static int ShaderModel => Available ? FFXU_GetShaderModel() : 0;
    }
}
