# FidelityFX for Unity

AMD FidelityFX effects for Unity's Universal Render Pipeline. A native Direct3D 12 plugin records the effects on Unity's own command list, and each effect is a URP renderer feature with an inspector that checks its requirements.

**Early release**: settings and behaviour may change between versions.

**Independent project**: not affiliated with or endorsed by AMD. AMD and FidelityFX are trademarks of Advanced Micro Devices, Inc.

## Effects

### Brixelizer GI

Real-time diffuse and specular global illumination, built on [AMD FidelityFX Brixelizer and Brixelizer GI](https://gpuopen.com/fidelityfx-brixelizer/). Brixelizer voxelizes the scene into sparse signed distance fields; Brixelizer GI traces screen probes against them and accumulates lighting in a world-space radiance cache.

![Classic Sponza's floor with Brixelizer GI on (left) and off (right)](Documentation~/images/brizelizer-comp-1.jpg)

![Classic Sponza's floor with Brixelizer GI on (bottom) and off (top)](Documentation~/images/brizelizer-comp-2.jpg)

[![Watch Brixelizer GI in Classic Sponza on YouTube](https://img.shields.io/badge/Watch-Brixelizer_GI_Comparison_--_Unity_6-FF0000?logo=youtube&logoColor=white)](https://www.youtube.com/watch?v=wTm6bssKMYo)

- **No baking.** Indirect lighting follows changes to lights, materials and geometry as they happen.
- **Multiple bounces.** The radiance cache is fed with the previous frame's lit image.
- **Scoped.** Only the renderers you choose, by layer or with the **Brixelizer GI Object** component, occlude, bounce and receive GI. Everything else is untouched and costs nothing.
- **Static, moving and skinned meshes**, read directly from their GPU buffers, with nothing to mark readable.
- **Composited like image-based lighting** from URP's G-buffer, with material and screen-space ambient occlusion applied.

**Requirements**

- Unity 6000.3 or later with URP 17.3
- Windows x64 with Direct3D 12, in the editor and in builds
- Deferred or Deferred+ rendering path
- GPU with shader model 6.6
- **Specular** toggle **Off** if SSSR is enabled: SSSR provides the specular reflections.

<img src="Documentation~/images/brixelizer-gi-inspector.png" alt="Brixelizer GI's inspector: settings, stats and the requirements checklist" width="420">

### SSSR

Stochastic screen-space reflections, built on [AMD FidelityFX SSSR](https://gpuopen.com/fidelityfx-sssr/): hierarchical ray marching against the depth buffer with roughness-aware sampling, cleaned up by the FidelityFX reflections denoiser. Glossy surfaces reflect what is on screen, blurred to match their roughness.

![Classic Sponza's floor with SSSR off (left) and on (right)](Documentation~/images/sssr-off-on.jpg)

![SSSR on a smooth floor (left) and a rough one (right)](Documentation~/images/sssr-smooth-rough.jpg)

- **Reflection Fallback** decides what fills rays that leave the screen and surfaces too rough to trace:
  - **Cubemap** (default): a single environment cubemap, as in AMD's reference integration. Meant for scenes with no reflection probes and no environment reflections.
  - **Reflection Probes:** URP's own blended, box-projected probes, evaluated per pixel and blended with SSSR's hits by its confidence, before denoising. SSSR takes over the probe reflections URP would have added, so nothing is counted twice. An extension of AMD's integration, through an SDK patch.
- **No material changes.** Works with URP Lit and Shader Graph Lit as they are.
- **Additive composite.** Nothing is subtracted from the lit image, so results are the same with HDR on or off.

**Requirements**

- Unity 6000.3 or later with URP 17.3
- Windows x64 with Direct3D 12, in the editor and in builds
- GPU with shader model 6.2
- With the **Cubemap** fallback: Deferred or Deferred+ rendering path, no reflection probes in the scene, and **Environment Reflections** intensity set to 0 (**Window > Rendering > Lighting > Environment**)
- With the **Reflection Probes** fallback: Deferred+ rendering path, with Reflection Probe Blending enabled in the URP asset

<img src="Documentation~/images/sssr-inspector.png" alt="SSSR's inspector: settings, GPU time and the requirements checklist" width="420">

## Install

1. In Unity, open **Window > Package Manager**, choose **+ > Install package from git URL** and enter:

   ```
   https://github.com/alleluso/FidelityFX-for-Unity.git
   ```

2. In **Project Settings > Player > Windows > Other Settings**, move **Direct3D 12** to the top of **Graphics APIs for Windows**, then restart the editor.
3. On your URP renderer, choose **Add Renderer Feature** and add **Brixelizer GI**, **FidelityFX SSSR**, or both.
4. Resolve anything the requirements checklist at the bottom of each feature's inspector reports; it checks the requirements listed for each effect above.

## Cameras

The effects render on base game cameras that draw to the screen; the Scene view, overlay cameras and cameras rendering into a texture are skipped. Each effect drives **one camera at a time**, a limit of the plugin's descriptor budget: with several such cameras active, the one that has the effect keeps it. On a camera cut, such as a timeline switching cameras, the effect moves to the new camera on its first frame and keeps its world-space caches; only its screen-space history restarts.

## Building the native plugin

The package includes a prebuilt `Runtime/Plugins/x86_64/fidelityfx_unity_dx12.dll`. Rebuild it only to change the plugin or the SDK. The source is in `Native~`, which Unity doesn't import.

**Prerequisites:** Visual Studio 2022 or its Build Tools with the **Desktop development with C++** workload, CMake 3.23 or later, and Git.

**1. Clone this repository** (a package installed from a git URL lives in a read-only cache):

```
git clone https://github.com/alleluso/FidelityFX-for-Unity.git
```

**2. Get the FidelityFX SDK 1.1.4 and apply this package's patches.** The SDK isn't included. The patches change it as follows:

| Patch | Change |
| --- | --- |
| `brixelizer-vertex-stride.patch` | Brixelizer packs the vertex stride into 6 bits, so strides of 64 bytes or more (meshes with tangents, colours and extra UV sets) wrapped and voxelized to nothing. The patch stores it in dwords. |
| `sssr-pixel-fallback.patch` | SSSR can read a per-pixel fallback instead of its environment cubemap, for the Reflection Probes fallback. |

From the folder where you keep the SDK:

```
git clone --branch v1.1.4 --depth 1 https://github.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK.git FidelityFX-SDK-v1.1.4
cd FidelityFX-SDK-v1.1.4
git apply <path to FidelityFX-for-Unity>/Native~/patches/brixelizer-vertex-stride.patch
git apply <path to FidelityFX-for-Unity>/Native~/patches/sssr-pixel-fallback.patch
```

**3. Build.** Close every Unity editor that uses the package (Unity locks a loaded plugin), then run:

```
<path to FidelityFX-for-Unity>\Native~\build.bat -DFFX_SDK_ROOT=<path to FidelityFX-SDK-v1.1.4>
```

`FFX_SDK_ROOT` is the folder that contains the SDK's `sdk` folder. Without it, the build looks for `FidelityFX-SDK-v1.1.4` inside the Unity project that embeds the package. The first build compiles every shader permutation and takes a few minutes. The DLL is copied to `Runtime/Plugins/x86_64`; if an editor still holds the old one, the copy fails and the new DLL stays in `Native~/build/Release`.

## License

MIT, see [LICENSE.md](LICENSE.md). The DLL contains compiled code from AMD's FidelityFX SDK, also MIT; see [Third Party Notices.md](Third%20Party%20Notices.md).
