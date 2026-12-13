using System;
using System.Runtime.InteropServices;
using UnityEngine;
using FidelityFX;

namespace BrixelizerGI
{
    /// <summary>
    /// Brixelizer GI's bindings in fidelityfx_unity_dx12.dll (Native~/src/brixelizer_gi.cpp). The structs mirror the ones there;
    /// <see cref="Load"/> checks their sizes against the DLL's.
    /// </summary>
    public static class BrixelizerGINative
    {
        const string Dll = FidelityFXNative.Dll;

        [StructLayout(LayoutKind.Sequential)]
        public struct Settings : IEquatable<Settings>
        {
            public float voxelSize;
            public float cascadeRatio;
            public int cascadeCount;
            public uint maxReferences;
            public uint triangleSwapSize;
            public uint maxBricksPerBake;
            public int internalResolution;
            public int depthInverted;
            public int disableSpecular;

            public bool Equals(Settings other) =>
                voxelSize == other.voxelSize && cascadeRatio == other.cascadeRatio && cascadeCount == other.cascadeCount &&
                maxReferences == other.maxReferences && triangleSwapSize == other.triangleSwapSize &&
                maxBricksPerBake == other.maxBricksPerBake && internalResolution == other.internalResolution &&
                depthInverted == other.depthInverted && disableSpecular == other.disableSpecular;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct InstanceDesc
        {
            public Vector3 aabbMin;
            public Vector3 aabbMax;
            public Vector4 row0, row1, row2; // object to world, 3x4
            public int vertexBuffer;
            public uint vertexOffset;
            public uint vertexStride;
            public uint vertexCount;
            public int vertexHalf;
            public int indexBuffer;
            public uint indexOffset;
            public uint triangleCount;
            public int index16;
        }

        public enum DebugMode
        {
            None = 0,
            SdfDistance, SdfUVW, SdfIterations, SdfGradient, SdfBrickId, SdfCascadeId,
            RadianceCache, IrradianceCache,
        }

        /// <summary>One frame of Brixelizer GI. Matrices are Unity's (column major), which is the layout FidelityFX's
        /// "row major" arrays expect for its row-vector maths.</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct Frame
        {
            public IntPtr depth, historyDepth, normal, historyNormal, roughness, motionVectors, prevLitOutput, noise,
                environment, diffuseGI, specularGI, debugOutput;
            public Matrix4x4 view, projection, prevView, prevProjection, inverseView, inverseProjection;
            public Vector3 cameraPosition;
            public Vector3 sdfCenter;
            public Vector2 motionVectorScale;
            public float rayPushoff;
            public float sdfSolveEpsilon;
            public float specularRayPushoff;
            public float specularSdfSolveEpsilon;
            public float tMin;
            public float tMax;
            public float roughnessThreshold;
            public float environmentIntensity;
            public DebugMode debugMode;
            /// <summary>One Brixelizer GI context and history per view (camera).</summary>
            public int viewId;
            public int displayWidth;
            public int displayHeight;
            /// <summary>1 for the frame's first view: it updates the shared distance field.</summary>
            public int updateBrixelizer;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Stats
        {
            /// <summary>1 running, 0 waiting for the first frame, -1 not D3D12, -2 shader model below 6.6,
            /// -3 context creation failed, -4 a FidelityFX call failed.</summary>
            public int status;
            public int highestShaderModel;
            public uint freeBricks;
            public uint staticTriangles, staticReferences, staticBricks;
            public uint dynamicTriangles, dynamicReferences, dynamicBricks;
            public uint scratchBytes;
            public int bufferCount;
            public int instanceCount;
            /// <summary>GPU time of the last timed frame: the distance field update, and every view's Brixelizer GI
            /// dispatches (<see cref="gpuDispatches"/> of them).</summary>
            public float gpuUpdateMs, gpuGIMs;
            public int gpuDispatches;
        }

        [DllImport(Dll)] static extern int BGI_StructSize(int which);
        [DllImport(Dll)] public static extern int BGI_GetEventId();
        [DllImport(Dll)] public static extern IntPtr BGI_GetRenderEventFunc();
        [DllImport(Dll)] public static extern int BGI_GetStatus();
        [DllImport(Dll)] public static extern void BGI_Configure(ref Settings settings);
        [DllImport(Dll)] public static extern int BGI_RegisterBuffer(IntPtr resource, uint byteSize);
        [DllImport(Dll)] public static extern void BGI_UnregisterBuffer(int handle);
        [DllImport(Dll)] public static extern int BGI_CreateInstance(ref InstanceDesc desc);
        [DllImport(Dll)] public static extern void BGI_DestroyInstance(int handle);
        [DllImport(Dll)] public static extern void BGI_ClearScene();
        [DllImport(Dll)] public static extern void BGI_ReleaseView(int viewId);
        [DllImport(Dll)] public static extern int BGI_SubmitFrame(ref Frame frame, InstanceDesc[] dynamics, int dynamicCount);
        [DllImport(Dll)] public static extern void BGI_GetStats(out Stats stats);

        static bool loaded, available;

        /// <summary>Whether Brixelizer GI can run here: the plugin available (<see cref="FidelityFXNative.Available"/>)
        /// and its structs matching these.</summary>
        public static bool Load()
        {
            if (loaded)
                return available;
            loaded = true;
            if (!FidelityFXNative.Available)
                return false;
            available = BGI_StructSize(0) == Marshal.SizeOf<Settings>() && BGI_StructSize(1) == Marshal.SizeOf<InstanceDesc>() &&
                        BGI_StructSize(2) == Marshal.SizeOf<Frame>() && BGI_StructSize(3) == Marshal.SizeOf<Stats>();
            if (!available)
                Debug.LogError("fidelityfx_unity_dx12.dll does not match BrixelizerGINative.cs: rebuild it with the package's Native~/build.bat.");
            return available;
        }
    }
}
