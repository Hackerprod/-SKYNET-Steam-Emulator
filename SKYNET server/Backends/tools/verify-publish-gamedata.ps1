# Fails when game data of an online service would ship: a gamedata folder, *.def.json or *.sjson anywhere under the
# Backends folder of a published tree or zip, and *.bin under the battlerite module. Used by build-publish.cmd after
# dotnet publish (-PublishDir) and after Compress-Archive (-Zip, entry list only). Nothing is extracted or executed.
param(
    [string]$PublishDir = "",
    [string]$Zip = ""
)
$ErrorActionPreference = "Stop"
$hits = New-Object System.Collections.Generic.List[string]

function Test-Entry([string]$relative, [bool]$isDirectory) {
    $path = ($relative -replace "\\", "/").Trim("/")
    $parts = $path.Split("/")
    $at = [array]::IndexOf(@($parts | ForEach-Object { $_.ToLowerInvariant() }), "backends")
    if ($at -lt 0 -or $at + 1 -ge $parts.Length) { return }
    $below = $parts[($at + 1)..($parts.Length - 1)]
    $name = $below[$below.Length - 1].ToLowerInvariant()
    $folders = if ($isDirectory) { $below } else { @($below | Select-Object -First ($below.Length - 1)) }
    if (@($folders | Where-Object { $_.ToLowerInvariant() -eq "gamedata" }).Count -gt 0) { $hits.Add("gamedata: $path"); return }
    if (-not $isDirectory) {
        if ($name.EndsWith(".def.json") -or $name.EndsWith(".sjson")) { $hits.Add("game document: $path"); return }
        if ($name.EndsWith(".bin") -and $below[0].ToLowerInvariant() -eq "battlerite") { $hits.Add("binary: $path"); return }
    }
}

if ($PublishDir -ne "") {
    $base = (Resolve-Path -LiteralPath $PublishDir).Path.TrimEnd("\")
    foreach ($item in Get-ChildItem -LiteralPath $base -Recurse -Force) {
        Test-Entry ($item.FullName.Substring($base.Length)) $item.PSIsContainer
    }
}
if ($Zip -ne "") {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $Zip).Path)
    try {
        foreach ($entry in $archive.Entries) {
            $isDirectory = $entry.FullName.EndsWith("/") -or $entry.FullName.EndsWith("\")
            Test-Entry $entry.FullName $isDirectory
        }
    }
    finally { $archive.Dispose() }
}
if ($PublishDir -eq "" -and $Zip -eq "") { throw "Give -PublishDir and/or -Zip." }

if ($hits.Count -gt 0) {
    $hits | Select-Object -First 20 | ForEach-Object { Write-Host "GAME DATA IN PACKAGE $_" }
    exit 1
}
Write-Host "No game data in the package."
