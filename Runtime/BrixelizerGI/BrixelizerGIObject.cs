using System.Collections.Generic;
using UnityEngine;

namespace BrixelizerGI
{
    /// <summary>
    /// Puts this GameObject's MeshRenderer or SkinnedMeshRenderer into Brixelizer GI's distance field, when the feature's
    /// scene source is Objects: only marked renderers block and bounce light, so GI can cover a small area while the rest
    /// of the level uses lightmaps. Disable the component to take the renderer out. It runs in Edit mode too, for the
    /// Scene view.
    /// </summary>
    [ExecuteAlways, DisallowMultipleComponent]
    public sealed class BrixelizerGIObject : MonoBehaviour
    {
        static readonly List<BrixelizerGIObject> enabledObjects = new();

        /// <summary>The enabled objects, in no particular order.</summary>
        public static IReadOnlyList<BrixelizerGIObject> Enabled => enabledObjects;

        /// <summary>The MeshRenderer or SkinnedMeshRenderer on this GameObject, or null.</summary>
        public Renderer Renderer { get; private set; }

        void OnEnable()
        {
            Renderer = TryGetComponent(out MeshRenderer mesh) ? mesh : GetComponent<SkinnedMeshRenderer>();
            if (Renderer == null)
                Debug.LogWarning($"{name} has a {nameof(BrixelizerGIObject)} but no MeshRenderer or SkinnedMeshRenderer.", this);
            enabledObjects.Add(this);
        }

        void OnDisable() => enabledObjects.Remove(this);
    }
}
