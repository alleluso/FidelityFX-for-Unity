using UnityEngine;
using UnityEngine.Rendering.Universal;

namespace FidelityFX
{
    /// <summary>Which cameras get the FidelityFX effects.</summary>
    public static class FidelityFXCameras
    {
        /// <summary>
        /// Base game cameras that draw to the screen. Scene view, previews, reflection probes, overlay cameras and cameras
        /// rendering into a texture are skipped. Each effect has one view: with several such cameras active, the one
        /// holding it keeps it and the others render without the effect until it stops rendering.
        /// </summary>
        public static bool Supported(in CameraData cameraData) =>
            cameraData.cameraType == CameraType.Game
            && cameraData.renderType == CameraRenderType.Base
            && cameraData.camera.targetTexture == null;
    }
}
