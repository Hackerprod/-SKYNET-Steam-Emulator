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
