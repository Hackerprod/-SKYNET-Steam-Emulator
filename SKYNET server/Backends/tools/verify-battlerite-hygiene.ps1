# Game data must never be committed. Checks the tracked files under Backends/battlerite: no file over 64 KiB (the
# generated schema may be up to 96 KiB), no *.def.json, *.sjson or *.bin, no gamedata folder, and that the folder
# fixtures/gamedata is not present in the source tree. Uses git ls-files, so it needs a git checkout.
$ErrorActionPreference = "Stop"
$backends = (Resolve-Path "$PSScriptRoot\..").Path
$fails = 0
function Fail([string]$message) { Write-Host "FAIL $message"; $script:fails++ }

Push-Location $backends
try {
    $files = @(& git ls-files -- battlerite)
    if ($LASTEXITCODE -ne 0) { throw "git ls-files failed" }
}
finally { Pop-Location }

foreach ($f in $files) {
    $full = Join-Path $backends $f
    if (-not (Test-Path -LiteralPath $full)) { continue }
    $size = (Get-Item -LiteralPath $full).Length
    $cap = if ($f -eq "battlerite/schema/web-protocol.json") { 96 * 1024 } else { 64 * 1024 }
    if ($size -gt $cap) { Fail "$f is $size bytes, over the $cap cap" }
    $lower = $f.ToLowerInvariant()
    if ($lower.EndsWith(".def.json") -or $lower.EndsWith(".sjson") -or $lower.EndsWith(".bin")) { Fail "$f is a game data file type" }
    if (($lower -split "/") -contains "gamedata") { Fail "$f is inside a gamedata folder" }
}
$onDisk = @(Get-ChildItem -LiteralPath (Join-Path $backends "battlerite") -Directory -Recurse -Force -ErrorAction SilentlyContinue | Where-Object { $_.Name -eq "gamedata" })
if ($onDisk.Count -gt 0) { Fail "a gamedata folder exists in the source tree: $($onDisk[0].FullName)" }
foreach ($other in @(Get-ChildItem -LiteralPath $backends -Directory | Where-Object { $_.Name -notin @("node_modules", "tools", "tests", "framework") })) {
    $stray = @(Get-ChildItem -LiteralPath $other.FullName -Recurse -File -Force -ErrorAction SilentlyContinue | Where-Object { $_.Name.EndsWith(".def.json") -or $_.Name.EndsWith(".sjson") })
    if ($stray.Count -gt 0) { Fail "game document in the source tree: $($stray[0].FullName)" }
}

if ($fails -gt 0) { Write-Host "battlerite hygiene: $fails problem(s)"; exit 1 }
Write-Host "battlerite hygiene ok"
