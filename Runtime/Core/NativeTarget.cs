using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace FidelityFX
{
    /// <summary>
    /// A render texture the native plugin reads or writes, with its RTHandle (to import into the render graph) and its
    /// native pointer. Like every engine object the effects create, it is HideAndDontSave: a project that enters Play
    /// mode without a domain reload keeps the features across Play mode, and on exit Unity would unload unflagged objects
    /// made during it while the plugin still holds their D3D12 resources (the GPU then hangs).
    /// </summary>
    public sealed class NativeTarget : IDisposable
    {
        public readonly RenderTexture texture;
        public readonly RTHandle handle;
        public readonly IntPtr pointer;

        public NativeTarget(string name, int width, int height, GraphicsFormat format, bool randomWrite)
        {
            var desc = new RenderTextureDescriptor(width, height, format, GraphicsFormat.None)
            {
                enableRandomWrite = randomWrite,
                useMipMap = false,
                msaaSamples = 1,
            };
            texture = new RenderTexture(desc)
            {
                name = name,
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave,
            };
            texture.Create();
            handle = RTHandles.Alloc(texture);
            pointer = texture.GetNativeTexturePtr();
        }

        public void Dispose()
        {
            RTHandles.Release(handle);
            texture.Release();
            CoreUtils.Destroy(texture);
        }
    }
}
