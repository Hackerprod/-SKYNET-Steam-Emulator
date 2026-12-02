@echo off
setlocal

set "ROOT=%~dp0"
set "OUT=%ROOT%Publish\SKYNET"

if exist "%OUT%" rmdir /s /q "%OUT%"

echo === Building SKYNET Server (self-contained, win-x64) ===
dotnet publish "%ROOT%SKYNET server\SKYNET server.csproj" -c Release -r win-x64 --self-contained true -p:DebugType=None -p:DebugSymbols=false -o "%OUT%\SKYNET Server"
if errorlevel 1 goto :error

echo === Building SKYNET Client ===
dotnet publish "%ROOT%SKYNET Steam Client\SKYNET Steam Client.csproj" -c Release -p:DebugType=None -p:DebugSymbols=false -o "%OUT%\SKYNET Client"
if errorlevel 1 goto :error

echo === Packing SKYNET.zip ===
if exist "%ROOT%Publish\SKYNET.zip" del "%ROOT%Publish\SKYNET.zip"
powershell -NoProfile -Command "Compress-Archive -Path '%OUT%' -DestinationPath '%ROOT%Publish\SKYNET.zip' -CompressionLevel Optimal"
if errorlevel 1 goto :error

echo.
echo Done. Output in "%OUT%" and "%ROOT%Publish\SKYNET.zip"
goto :eof

:error
echo.
echo Build failed.
exit /b 1
