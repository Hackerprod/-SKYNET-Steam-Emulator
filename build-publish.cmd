@echo off
setlocal

set "ROOT=%~dp0"
set "OUT=%ROOT%Publish\SKYNET"

if exist "%OUT%" rmdir /s /q "%OUT%"

echo === Building SKYNET Server (self-contained, win-x64) ===
dotnet publish "%ROOT%SKYNET server\SKYNET server.csproj" -c Release -r win-x64 --self-contained true -p:DebugType=None -p:DebugSymbols=false -o "%OUT%\SKYNET Server"
if errorlevel 1 goto :error

echo === Checking the published backends for game data ===
powershell -NoProfile -ExecutionPolicy Bypass -File "%ROOT%SKYNET server\Backends\tools\verify-publish-gamedata.ps1" -PublishDir "%OUT%"
if errorlevel 1 goto :gamedata

echo === Building SKYNET Client ===
dotnet publish "%ROOT%SKYNET Steam Client\SKYNET Steam Client.csproj" -c Release -p:DebugType=None -p:DebugSymbols=false -o "%OUT%\SKYNET Client"
if errorlevel 1 goto :error

if not exist "%OUT%\SKYNET Client\SKYNET.Hook.x86.dll" (
    echo The 32-bit hook SKYNET.Hook.x86.dll is missing from the client publish folder.
    goto :error
)

REM The Aether client needs the AetherUI engine: set AETHER_ENGINE_ROOT to its source folder (no trailing backslash). Optional:
REM AETHER_NATIVE_DLL (default <root>\artifacts\native\win-x64\bin\aether_core.dll), VC_REDIST_CRT_DIR (default: the csproj's). Without the root this step is skipped.
if not defined AETHER_ENGINE_ROOT (
    echo === Skipping SKYNET Aether Client: AETHER_ENGINE_ROOT is not set ===
    goto :aetherdone
)
echo === Building SKYNET Aether Client (framework-dependent, win-x64) ===
for %%I in ("%AETHER_ENGINE_ROOT%\.") do set "AEROOT=%%~fI"
if not defined AETHER_NATIVE_DLL set "AETHER_NATIVE_DLL=%AEROOT%\artifacts\native\win-x64\bin\aether_core.dll"
for %%I in ("%AETHER_NATIVE_DLL%\..") do set "AENATDIR=%%~fI"
set "AEPROJ=%ROOT%SKYNET Aether Client\SKYNET Aether Client.csproj"
if defined VC_REDIST_CRT_DIR (
    set "AEVC=%VC_REDIST_CRT_DIR%"
) else (
    for /f "usebackq delims=" %%I in (`dotnet msbuild "%AEPROJ%" -getProperty:VcRedistCrtDir`) do set "AEVC=%%I"
)
dotnet publish "%AEPROJ%" -c Release -r win-x64 --self-contained false -p:DebugType=None -p:DebugSymbols=false "-p:AetherEngineRoot=%AEROOT%" "-p:AetherNativeLibraryPath=%AETHER_NATIVE_DLL%" "-p:VcRedistCrtDir=%AEVC%" -o "%OUT%\SKYNET Aether Client"
if errorlevel 1 goto :error

echo === Checking the Aether client package ===
powershell -NoProfile -ExecutionPolicy Bypass -File "%ROOT%tools\verify-aether-publish.ps1" -PublishDir "%OUT%" -NativeDir "%AENATDIR%" -VcDir "%AEVC%"
if errorlevel 1 goto :error
:aetherdone

echo === Packing SKYNET.zip ===
if exist "%ROOT%Publish\SKYNET.zip" del "%ROOT%Publish\SKYNET.zip"
powershell -NoProfile -Command "Compress-Archive -Path '%OUT%' -DestinationPath '%ROOT%Publish\SKYNET.zip' -CompressionLevel Optimal"
if errorlevel 1 goto :error

echo === Checking SKYNET.zip entries for game data ===
powershell -NoProfile -ExecutionPolicy Bypass -File "%ROOT%SKYNET server\Backends\tools\verify-publish-gamedata.ps1" -Zip "%ROOT%Publish\SKYNET.zip"
if errorlevel 1 goto :gamedata

echo.
echo Done. Output in "%OUT%" and "%ROOT%Publish\SKYNET.zip"
goto :eof

:gamedata
if exist "%ROOT%Publish\SKYNET.zip" del "%ROOT%Publish\SKYNET.zip"
echo.
echo Game data would ship in the package. The zip was removed.
exit /b 1

:error
echo.
echo Build failed.
exit /b 1
