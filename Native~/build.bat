@echo off
rem Builds fidelityfx_unity_dx12.dll (Release) and copies it to the package's Runtime\Plugins\x86_64.
rem The FidelityFX SDK 1.1.4 (with patches\*.patch applied) is expected at ..\..\..\FidelityFX-SDK-v1.1.4; override with build.bat -DFFX_SDK_ROOT=C:/path/to/FidelityFX-SDK
rem Needs CMake 3.23+ and Visual Studio 2022 or its Build Tools with "Desktop development with C++".
rem The first build compiles every Brixelizer shader permutation and takes a few minutes.
rem Unity locks a loaded plugin: close the editor before rebuilding once the DLL has been used.
setlocal
cd /d "%~dp0"
cmake -S . -B build -G "Visual Studio 17 2022" -A x64 %* || goto :failed
cmake --build build --config Release --target fidelityfx_unity_dx12 --parallel || goto :failed
echo.
echo fidelityfx_unity_dx12.dll is in Runtime\Plugins\x86_64.
exit /b 0
:failed
echo.
echo Build failed.
exit /b 1
