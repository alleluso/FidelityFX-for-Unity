# Builds fidelityfx_unity_dx12.dll, the package's Unity native plugin around AMD FidelityFX effects (DX12):
# Brixelizer and Brixelizer GI, and Stochastic Screen Space Reflections (SSSR, with its reflections denoiser).
# The FidelityFX SDK is built from source as static libraries: the prebuilt amd_fidelityfx_dx12.dll (ffx-api) only
# exposes FSR upscaling and frame generation. Its shaders are compiled by the SDK's own FidelityFX_SC.exe.
# The SDK copy must carry patches/brixelizer-vertex-stride.patch (strides of 64 bytes or more voxelized to
# nothing): apply it to a fresh SDK with `git apply` from the SDK root.
cmake_minimum_required(VERSION 3.23)
project(FidelityFXUnity LANGUAGES CXX)

set(FFX_SDK_ROOT "${CMAKE_CURRENT_SOURCE_DIR}/../../../FidelityFX-SDK-v1.1.4" CACHE PATH "FidelityFX SDK root")
# Default: next to the project that embeds the package (Packages/<package>/Native~ -> the project folder).

# Only the effects we use, with the DX12 backend.
set(FFX_API_BACKEND DX12_X64)
set(FFX_BRIXELIZER ON)
set(FFX_BRIXELIZER_GI ON)
set(FFX_SSSR ON)
set(FFX_DENOISER ON)
set(FFX_AUTO_COMPILE_SHADERS ON CACHE BOOL "" FORCE)
add_subdirectory("${FFX_SDK_ROOT}/sdk" ffx_sdk)

add_library(fidelityfx_unity_dx12 SHARED src/ffxu_core.cpp src/brixelizer_gi.cpp src/sssr.cpp)
target_compile_features(fidelityfx_unity_dx12 PRIVATE cxx_std_17)
target_compile_definitions(fidelityfx_unity_dx12 PRIVATE NOMINMAX WIN32_LEAN_AND_MEAN UNICODE _UNICODE)
target_include_directories(fidelityfx_unity_dx12 PRIVATE "${CMAKE_CURRENT_SOURCE_DIR}/unity" "${FFX_SDK_ROOT}/sdk/include")
target_link_libraries(fidelityfx_unity_dx12 PRIVATE ffx_brixelizergi_x64 ffx_brixelizer_x64 ffx_sssr_x64 ffx_denoiser_x64 ffx_backend_dx12_x64 d3d12 dxgi)
# toolchain.cmake gives Debug builds a "d" suffix; the C# side imports "fidelityfx_unity_dx12".
set_target_properties(fidelityfx_unity_dx12 PROPERTIES DEBUG_POSTFIX "" RELWITHDEBINFO_POSTFIX "" OUTPUT_NAME fidelityfx_unity_dx12)

# Install into the package. (The SDK's DX12 backend links pixlib, but a Release build imports nothing from
# WinPixEventRuntime.dll: the plugin's only imports are dxgi and the C runtime, so it isn't shipped.)
set(BGI_PLUGIN_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../Runtime/Plugins/x86_64")
add_custom_command(TARGET fidelityfx_unity_dx12 POST_BUILD
    COMMAND ${CMAKE_COMMAND} -E make_directory "${BGI_PLUGIN_DIR}"
    COMMAND ${CMAKE_COMMAND} -E copy_if_different "$<TARGET_FILE:fidelityfx_unity_dx12>" "${BGI_PLUGIN_DIR}"
    COMMENT "Copying fidelityfx_unity_dx12.dll to ${BGI_PLUGIN_DIR}")
