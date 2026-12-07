param(
    [uint32]$AppId = 570,
    [string]$Configuration = "Release"
)

# One command for a new game build, after DeveloperTools/DotaSchemaGen has rewritten Services/GameCoordinator/Generated:
#   1. builds the contracts DLL alone (seconds, no server build) into GC/<AppId>/contracts/DotaContracts.dll
#      with a unique assembly name (the default load context cannot unload, so every build needs its own name);
#   2. regenerates GC/<AppId>/generated/*.ts from that same DLL (written last).
# A running server picks the DLL up on its next message when gc.json lists it after "server" (see GC/README.md).

$ErrorActionPreference = "Stop"

$serverRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "..\.."))
$generatedDir = Join-Path $serverRoot "Services\GameCoordinator\Generated"
$project = Join-Path $PSScriptRoot "DotaContracts\DotaContracts.csproj"
$contractsDir = Join-Path $serverRoot "GC\$AppId\contracts"
$target = Join-Path $contractsDir "DotaContracts.dll"

$schema = Get-Content -LiteralPath (Join-Path $generatedDir "_schema.json") -Raw | ConvertFrom-Json
$sources = @(Get-ChildItem -LiteralPath $generatedDir -Recurse -Filter *.cs | Sort-Object FullName) +
    @(Get-Item (Join-Path $serverRoot "Services\GameCoordinator\LegacyDotaGcContracts.cs"), (Join-Path $serverRoot "Certificate\NetworkingCertMessages.cs"))
$sha = [System.Security.Cryptography.SHA256]::Create()
$bytes = [System.Text.Encoding]::UTF8.GetBytes(($sources | ForEach-Object { (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }) -join "")
$sourceHash = ([System.BitConverter]::ToString($sha.ComputeHash($bytes)) -replace "-", "").Substring(0, 8).ToLowerInvariant()
$assemblyName = "DotaContracts_$($schema.steamBuildId)_$sourceHash"

$work = Join-Path ([System.IO.Path]::GetTempPath()) "skynet-dota-contracts-$([guid]::NewGuid().ToString('N'))"
try {
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    dotnet build $project -c $Configuration -o $work "-p:ContractsAssemblyName=$assemblyName" /nodeReuse:false -v:q -nologo
    if ($LASTEXITCODE -ne 0) { throw "contracts DLL build failed" }
    Write-Host "contracts DLL $assemblyName built in $([math]::Round($watch.Elapsed.TotalSeconds, 1)) s"

    $built = Join-Path $work "$assemblyName.dll"
    New-Item -ItemType Directory -Force -Path $contractsDir | Out-Null
    $unchanged = (Test-Path -LiteralPath $target) -and
        ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -eq (Get-FileHash -LiteralPath $built -Algorithm SHA256).Hash)
    if ($unchanged) {
        Write-Host "DLL unchanged, keeping $target"
    } else {
        # Written under a temporary name and moved, so a running server never reads a half-written DLL.
        $staging = "$target.tmp"
        Copy-Item -LiteralPath $built -Destination $staging -Force
        Move-Item -LiteralPath $staging -Destination $target -Force
        Write-Host "wrote $target"
    }
}
finally {
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}

# The TypeScript contracts come from the DLL just written, never from a server build that may be stale.
& (Join-Path $PSScriptRoot "generate-contracts.ps1") -AppId $AppId -AssemblyPath $target
if ($LASTEXITCODE -ne 0) { throw "contract generation failed" }
