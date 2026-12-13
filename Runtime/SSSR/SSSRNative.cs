using System;
using System.Runtime.InteropServices;
using UnityEngine;

namespace FidelityFX.SSSR
{
    /// <summary>
    /// SSSR's bindings in fidelityfx_unity_dx12.dll (Native~/src/sssr.cpp). <see cref="Frame"/> mirrors SSSRFrame there;
    /// <see cref="Load"/> checks its size against the DLL's.
    /// </summary>
    public static class SSSRNative
    {
        const string Dll = FidelityFXNative.Dll;

        [StructLayout(LayoutKind.Sequential)]
        public struct Frame
        {
            public IntPtr color, depth, motionVectors, normal, roughness, environment, fallback, output;
            public Matrix4x4 invViewProjection, projection, invProjection, view, invView, prevViewProjection;
            public Vector2 motionVectorScale;
            public float iblFactor, temporalStabilityFactor, depthBufferThickness, roughnessThreshold, varianceThreshold;
            public uint maxTraversalIntersections, minTraversalOccupancy, mostDetailedMip, samplesPerQuad, temporalVarianceGuidedTracing;
            public int viewId, width, height, depthInverted;
        }

        [DllImport(Dll)] static extern int SSSR_StructSize();
        [DllImport(Dll)] public static extern int SSSR_GetEventId();
        [DllImport(Dll)] public static extern int SSSR_GetStatus();
        [DllImport(Dll)] public static extern int SSSR_SubmitFrame(ref Frame frame);
        [DllImport(Dll)] public static extern void SSSR_ReleaseView(int viewId);
        [DllImport(Dll)] public static extern float SSSR_GetGpuMs(out int dispatches);

        static bool loaded, available;

        /// <summary>Whether SSSR can run here: the plugin available and its frame matching <see cref="Frame"/>.</summary>
        public static bool Load()
        {
            if (loaded)
                return available;
            loaded = true;
            if (!FidelityFXNative.Available)
                return false;
            try
            {
                available = SSSR_StructSize() == Marshal.SizeOf<Frame>();
                if (!available)
                    Debug.LogError("fidelityfx_unity_dx12.dll does not match SSSRNative.cs: rebuild it with the package's Native~/build.bat.");
            }
            catch (EntryPointNotFoundException)
            {
                Debug.LogError("fidelityfx_unity_dx12.dll has no SSSR yet: rebuild it with the package's Native~/build.bat.");
            }
            return available;
        }
    }
}
