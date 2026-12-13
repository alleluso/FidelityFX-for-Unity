using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace BrixelizerGI
{
    /// <summary>Which renderers Brixelizer GI voxelizes.</summary>
    public enum SceneSource
    {
        /// <summary>Every enabled MeshRenderer and SkinnedMeshRenderer on the feature's layers.</summary>
        Layers,
        /// <summary>Only the renderers marked with a <see cref="BrixelizerGIObject"/>.</summary>
        Objects,
    }

    /// <summary>
    /// Keeps Brixelizer's instances in step with the renderers the <see cref="SceneSource"/> picks. A renderer at rest
    /// is a static instance, baked once. While it moves (a skinned one: while its pose changes) it is a dynamic instance,
    /// re-submitted every frame, and it becomes static again on the first frame it doesn't. Only static instances get
    /// lit: Brixelizer rebuilds the dynamic cascade every frame, so dynamic bricks never keep Brixelizer GI's radiance
    /// cache and anything tracing into them, the object's own surface included, sees black. Opaque submeshes only
    /// (transparent ones don't block light); shadows-only renderers count, as light blockers.
    /// </summary>
    sealed class BrixelizerGIScene : IDisposable
    {
        const int TransparentQueue = (int)RenderQueue.GeometryLast + 1;

        /// <summary>A mesh's GPU buffers, registered with the plugin while any tracked renderer uses the mesh. A skinned
        /// renderer reads only its index buffer.</summary>
        sealed class MeshBuffers
        {
            public Mesh mesh;
            public GraphicsBuffer vertices, indices;
            public int vertexHandle = -1, indexHandle = -1;
            public uint positionOffset, stride;
            public bool half;
            public int users;
            public bool Valid => vertexHandle >= 0 && indexHandle >= 0;
        }

        sealed class Tracked
        {
            public MeshFilter filter;
            public SkinnedMeshRenderer skinned;
            public Mesh mesh;
            public MeshBuffers buffers;
            public Matrix4x4 matrix;
            public bool moving;
            public int seenFrame;
            public readonly List<int> instances = new();
            /// <summary>A skinned renderer's output buffers, registered by native pointer. With motion vectors Unity
            /// keeps two and swaps them every frame.</summary>
            public readonly Dictionary<IntPtr, int> skinnedBuffers = new();
            /// <summary>The skinned output buffer the static instances read, or zero when there are none.</summary>
            public IntPtr staticBuffer;
            /// <summary>A skinned renderer's last pose: its root and bone matrices, then its blend shape weights.</summary>
            public readonly List<Matrix4x4> poseMatrices = new();
            public readonly List<float> poseWeights = new();
        }

        readonly Dictionary<Renderer, Tracked> tracked = new();
        readonly Dictionary<Mesh, MeshBuffers> meshes = new();
        readonly List<Renderer> removed = new();
        readonly List<IntPtr> staleBuffers = new();
        readonly List<Material> materials = new();
        BrixelizerGINative.InstanceDesc[] dynamics = new BrixelizerGINative.InstanceDesc[64];
        int dynamicCount;
        int frame;

        public BrixelizerGIScene()
        {
            // The DLL outlives domain reloads: drop what an earlier domain registered.
            BrixelizerGINative.BGI_ClearScene();
        }

        public BrixelizerGINative.InstanceDesc[] Dynamics => dynamics;
        public int DynamicCount => dynamicCount;

        public void Sync(SceneSource source, LayerMask layers)
        {
            frame++;
            dynamicCount = 0;
            if (source == SceneSource.Objects)
            {
                foreach (var marked in BrixelizerGIObject.Enabled)
                    if (marked.Renderer != null)
                        Track(marked.Renderer);
            }
            else
            {
                foreach (var renderer in Object.FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
                    if ((layers.value & (1 << renderer.gameObject.layer)) != 0)
                        Track(renderer);
                foreach (var renderer in Object.FindObjectsByType<SkinnedMeshRenderer>(FindObjectsSortMode.None))
                    if ((layers.value & (1 << renderer.gameObject.layer)) != 0)
                        Track(renderer);
            }

            foreach (var pair in tracked)
                if (pair.Value.seenFrame != frame)
                    removed.Add(pair.Key);
            foreach (var renderer in removed)
            {
                Release(tracked[renderer]);
                tracked.Remove(renderer);
            }
            removed.Clear();
        }

        void Track(Renderer renderer)
        {
            if (!renderer.enabled)
                return;
            if (!tracked.TryGetValue(renderer, out var entry))
            {
                entry = renderer is SkinnedMeshRenderer skinned
                    ? new Tracked { skinned = skinned }
                    : new Tracked { filter = renderer.GetComponent<MeshFilter>() };
                if (entry.skinned == null && entry.filter == null)
                    return;
                tracked.Add(renderer, entry);
            }
            entry.seenFrame = frame;
            if (entry.skinned != null)
                TrackSkinned(entry);
            else
                TrackMesh(renderer, entry);
        }

        void TrackMesh(Renderer renderer, Tracked entry)
        {
            // Static batching replaces the filter's mesh with the combined, world-space one.
            var mesh = entry.filter.sharedMesh;
            var matrix = renderer.isPartOfStaticBatch ? Matrix4x4.identity : renderer.localToWorldMatrix;
            if (mesh != entry.mesh)
            {
                Release(entry);
                entry.mesh = mesh;
                entry.matrix = matrix;
                entry.moving = false;
                if (mesh != null)
                {
                    entry.buffers = Acquire(mesh);
                    AddMeshInstances(renderer, entry, false);
                }
                return;
            }
            if (entry.buffers == null || !entry.buffers.Valid)
                return;

            bool moved = matrix != entry.matrix;
            entry.matrix = matrix;
            if (moved)
            {
                if (!entry.moving)
                    DestroyInstances(entry);
                entry.moving = true;
                AddMeshInstances(renderer, entry, true);
            }
            else if (entry.moving)
            {
                entry.moving = false;
                AddMeshInstances(renderer, entry, false);
            }
        }

        void AddMeshInstances(Renderer renderer, Tracked entry, bool dynamic)
        {
            var buffers = entry.buffers;
            if (buffers.Valid)
                AddInstances(renderer, entry, buffers.vertexHandle, buffers.positionOffset, buffers.stride, buffers.half, dynamic);
        }

        /// <summary>
        /// Submits the renderer's skinned vertices: as static instances while its pose holds, as dynamic ones while it
        /// changes. Unity skins into buffers of float3 positions (then normals and tangents when the mesh has them), in
        /// the space of the root bone, or of the renderer when it has none. Reading their native pointers waits for the
        /// render thread, once per frame.
        /// </summary>
        void TrackSkinned(Tracked entry)
        {
            var renderer = entry.skinned;
            var mesh = renderer.sharedMesh;
            if (mesh != entry.mesh)
            {
                Release(entry);
                entry.mesh = mesh;
                entry.poseMatrices.Clear();
                entry.poseWeights.Clear();
                if (mesh != null)
                {
                    entry.buffers = Acquire(mesh);
                    // A raw buffer, which the plugin reads as a byte address buffer.
                    renderer.vertexBufferTarget |= GraphicsBuffer.Target.Raw;
                }
            }
            if (entry.buffers == null || entry.buffers.indexHandle < 0)
                return;

            using var current = renderer.GetVertexBuffer();
            if (current == null) // not skinned yet
                return;
            using var previous = renderer.GetPreviousVertexBuffer();
            var currentPointer = current.GetNativeBufferPtr();
            var previousPointer = previous != null ? previous.GetNativeBufferPtr() : IntPtr.Zero;
            foreach (var pointer in entry.skinnedBuffers.Keys)
                if (pointer != currentPointer && pointer != previousPointer)
                    staleBuffers.Add(pointer);
            foreach (var pointer in staleBuffers)
            {
                // Unity replaced the buffer the static instances read (a new mesh or vertex buffer target).
                if (pointer == entry.staticBuffer)
                {
                    DestroyInstances(entry);
                    entry.staticBuffer = IntPtr.Zero;
                }
                int stale = entry.skinnedBuffers[pointer];
                if (stale >= 0)
                    BrixelizerGINative.BGI_UnregisterBuffer(stale);
                entry.skinnedBuffers.Remove(pointer);
            }
            staleBuffers.Clear();

            uint byteSize = (uint)(current.count * current.stride);
            if (!entry.skinnedBuffers.TryGetValue(currentPointer, out int handle))
            {
                handle = BrixelizerGINative.BGI_RegisterBuffer(currentPointer, byteSize);
                entry.skinnedBuffers.Add(currentPointer, handle);
            }
            if (handle < 0)
                return;

            var root = renderer.rootBone != null ? renderer.rootBone : renderer.transform;
            entry.matrix = root.localToWorldMatrix;
            bool posed = UpdatePose(entry, renderer);
            uint stride = byteSize / (uint)mesh.vertexCount;
            if (posed)
            {
                if (entry.staticBuffer != IntPtr.Zero)
                {
                    DestroyInstances(entry);
                    entry.staticBuffer = IntPtr.Zero;
                }
                AddInstances(renderer, entry, handle, 0, stride, false, true);
            }
            else if (entry.staticBuffer == IntPtr.Zero)
            {
                // Baked from this frame's buffer; the other one holds the same pose from next frame on.
                entry.staticBuffer = currentPointer;
                AddInstances(renderer, entry, handle, 0, stride, false, false);
            }
        }

        /// <summary>Records the skinned renderer's pose (root and bone matrices, blend shape weights) and returns
        /// whether it changed since last frame. The first pose recorded counts as unchanged.</summary>
        static bool UpdatePose(Tracked entry, SkinnedMeshRenderer renderer)
        {
            var bones = renderer.bones;
            int shapes = entry.mesh.blendShapeCount;
            bool first = entry.poseMatrices.Count == 0;
            bool changed = !first && (entry.poseMatrices.Count != bones.Length + 1 || entry.poseWeights.Count != shapes);
            if (first || changed)
            {
                entry.poseMatrices.Clear();
                entry.poseWeights.Clear();
                for (int i = 0; i <= bones.Length; i++)
                    entry.poseMatrices.Add(default);
                for (int i = 0; i < shapes; i++)
                    entry.poseWeights.Add(0f);
            }
            for (int i = 0; i <= bones.Length; i++)
            {
                var matrix = i == 0 ? entry.matrix : bones[i - 1] != null ? bones[i - 1].localToWorldMatrix : Matrix4x4.identity;
                changed |= !first && matrix != entry.poseMatrices[i];
                entry.poseMatrices[i] = matrix;
            }
            for (int i = 0; i < shapes; i++)
            {
                float weight = renderer.GetBlendShapeWeight(i);
                changed |= !first && weight != entry.poseWeights[i];
                entry.poseWeights[i] = weight;
            }
            return changed;
        }

        /// <summary>Adds one instance per opaque triangle submesh: static ones to the plugin, dynamic ones to this
        /// frame's list.</summary>
        void AddInstances(Renderer renderer, Tracked entry, int vertexBuffer, uint positionOffset, uint stride, bool half, bool dynamic)
        {
            var buffers = entry.buffers;
            var mesh = entry.mesh;
            var bounds = renderer.bounds;
            renderer.GetSharedMaterials(materials);
            bool batched = renderer is MeshRenderer { isPartOfStaticBatch: true };
            int first = batched ? ((MeshRenderer)renderer).subMeshStartIndex : 0;
            int count = batched ? materials.Count : mesh.subMeshCount;
            for (int i = 0; i < count; i++)
            {
                var material = i < materials.Count ? materials[i] : null;
                if (material == null || material.renderQueue >= TransparentQueue)
                    continue;
                var subMesh = mesh.GetSubMesh(first + i);
                if (subMesh.topology != MeshTopology.Triangles || subMesh.indexCount == 0)
                    continue;

                var desc = new BrixelizerGINative.InstanceDesc
                {
                    aabbMin = bounds.min,
                    aabbMax = bounds.max,
                    row0 = entry.matrix.GetRow(0),
                    row1 = entry.matrix.GetRow(1),
                    row2 = entry.matrix.GetRow(2),
                    vertexBuffer = vertexBuffer,
                    vertexOffset = positionOffset + (uint)subMesh.baseVertex * stride,
                    vertexStride = stride,
                    vertexCount = (uint)(subMesh.firstVertex - subMesh.baseVertex + subMesh.vertexCount),
                    vertexHalf = half ? 1 : 0,
                    indexBuffer = buffers.indexHandle,
                    indexOffset = (uint)subMesh.indexStart * (mesh.indexFormat == IndexFormat.UInt16 ? 2u : 4u),
                    triangleCount = (uint)subMesh.indexCount / 3,
                    index16 = mesh.indexFormat == IndexFormat.UInt16 ? 1 : 0,
                };
                if (dynamic)
                {
                    if (dynamicCount == dynamics.Length)
                        Array.Resize(ref dynamics, dynamics.Length * 2);
                    dynamics[dynamicCount++] = desc;
                }
                else
                {
                    entry.instances.Add(BrixelizerGINative.BGI_CreateInstance(ref desc));
                }
            }
        }

        void DestroyInstances(Tracked entry)
        {
            foreach (int instance in entry.instances)
                BrixelizerGINative.BGI_DestroyInstance(instance);
            entry.instances.Clear();
        }

        MeshBuffers Acquire(Mesh mesh)
        {
            if (!meshes.TryGetValue(mesh, out var buffers))
            {
                buffers = new MeshBuffers { mesh = mesh };
                meshes.Add(mesh, buffers);
                Register(buffers);
            }
            buffers.users++;
            return buffers;
        }

        static void Register(MeshBuffers buffers)
        {
            var mesh = buffers.mesh;
            if (!mesh.HasVertexAttribute(VertexAttribute.Position))
                return;
            var format = mesh.GetVertexAttributeFormat(VertexAttribute.Position);
            int dimension = mesh.GetVertexAttributeDimension(VertexAttribute.Position);
            buffers.half = format == VertexAttributeFormat.Float16;
            if (!(format == VertexAttributeFormat.Float32 && dimension >= 3) && !(buffers.half && dimension == 4))
            {
                Debug.LogWarning($"Brixelizer GI skips mesh '{mesh.name}': positions are {format}x{dimension}.");
                return;
            }
            int stream = mesh.GetVertexAttributeStream(VertexAttribute.Position);
            buffers.positionOffset = (uint)mesh.GetVertexAttributeOffset(VertexAttribute.Position);
            buffers.stride = (uint)mesh.GetVertexBufferStride(stream);
            buffers.vertices = mesh.GetVertexBuffer(stream);
            buffers.indices = mesh.GetIndexBuffer();
            if (buffers.vertices == null || buffers.indices == null)
                return;
            buffers.vertexHandle = BrixelizerGINative.BGI_RegisterBuffer(buffers.vertices.GetNativeBufferPtr(),
                (uint)(buffers.vertices.count * buffers.vertices.stride));
            buffers.indexHandle = BrixelizerGINative.BGI_RegisterBuffer(buffers.indices.GetNativeBufferPtr(),
                (uint)(buffers.indices.count * buffers.indices.stride));
        }

        void Release(Tracked entry)
        {
            DestroyInstances(entry);
            UnregisterSkinned(entry);
            var buffers = entry.buffers;
            entry.buffers = null;
            entry.mesh = null;
            if (buffers == null || --buffers.users > 0)
                return;
            meshes.Remove(buffers.mesh);
            Unregister(buffers);
        }

        static void UnregisterSkinned(Tracked entry)
        {
            foreach (int handle in entry.skinnedBuffers.Values)
                if (handle >= 0)
                    BrixelizerGINative.BGI_UnregisterBuffer(handle);
            entry.skinnedBuffers.Clear();
            entry.staticBuffer = IntPtr.Zero;
        }

        static void Unregister(MeshBuffers buffers)
        {
            if (buffers.vertexHandle >= 0)
                BrixelizerGINative.BGI_UnregisterBuffer(buffers.vertexHandle);
            if (buffers.indexHandle >= 0)
                BrixelizerGINative.BGI_UnregisterBuffer(buffers.indexHandle);
            buffers.vertices?.Dispose();
            buffers.indices?.Dispose();
        }

        /// <summary>Draws the opaque submeshes of the tracked renderers the cameras see, the ones that get GI.</summary>
        public void DrawRenderers(RasterCommandBuffer cmd, Material material, int pass)
        {
            foreach (var (renderer, entry) in tracked)
            {
                if (!renderer.isVisible || renderer.shadowCastingMode == ShadowCastingMode.ShadowsOnly || entry.mesh == null)
                    continue;
                renderer.GetSharedMaterials(materials);
                bool batched = renderer is MeshRenderer { isPartOfStaticBatch: true };
                int count = batched ? materials.Count : Mathf.Min(materials.Count, entry.mesh.subMeshCount);
                for (int i = 0; i < count; i++)
                    if (materials[i] != null && materials[i].renderQueue < TransparentQueue)
                        cmd.DrawRenderer(renderer, material, i, pass);
            }
        }

        public void Dispose()
        {
            foreach (var entry in tracked.Values)
            {
                DestroyInstances(entry);
                UnregisterSkinned(entry);
            }
            foreach (var buffers in meshes.Values)
                Unregister(buffers);
            tracked.Clear();
            meshes.Clear();
        }
    }
}
