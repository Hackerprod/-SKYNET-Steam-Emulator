# Game data must never be committed. Checks the tracked files under Backends/battlerite: no file over 64 KiB (the
# generated schema may be up to 96 KiB), no *.def.json, *.sjson or *.bin, no gamedata folder, and that the folder
# fixtures/gamedata is not present in the source tree. Uses git ls-files, so it needs a git checkout.
# Also covers the Battlerite test folders (tests/vm/battlerite*) with the same rules, and scans the replay fixtures for
# values: they may hold structure only (type words), never a long number, hex or base64 text.
param([string]$ReplayFixtures = "", [string]$SourceDir = "")
$ErrorActionPreference = "Stop"
$backends = (Resolve-Path "$PSScriptRoot\..").Path
$fails = 0
function Fail([string]$message) { Write-Host "FAIL $message"; $script:fails++ }

Push-Location $backends
try {
    $files = @(& git ls-files -- battlerite "tests/vm/battlerite*")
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

# Sources and suites: no real-looking ids or secrets. A run of 7 or more digits, a hex text of 32 or more characters or a
# base64-like text of 40 or more characters fails unless it is listed in battlerite-hygiene-allow.txt (protocol limits, wire
# test vectors) or is a zero-led digit string (the suites build test Steam ids at run time from a prefix and such a suffix).
# -SourceDir scans another folder (the self-test). A failure names the file and the length, never the value.
$allow = @{}
foreach ($line in @(Get-Content -LiteralPath (Join-Path $PSScriptRoot "battlerite-hygiene-allow.txt"))) { if ($line -ne "" -and -not $line.StartsWith("#")) { $allow[$line.Trim()] = $true } }
function ScanSource([string]$path, [string]$name) {
    $text = [System.IO.File]::ReadAllText($path)
    foreach ($rule in @(@("[0-9]{7,}", "digits"), @("[0-9A-Fa-f]{32,}", "hex"), @("[A-Za-z0-9+/=]{40,}", "base64-like"))) {
        foreach ($m in [regex]::Matches($text, $rule[0])) {
            if ($allow.ContainsKey($m.Value) -or $m.Value -match "^0[0-9]+$") { continue }
            Fail "$name has a $($rule[1]) text of $($m.Value.Length) characters that is not allowed"
        }
    }
}
if ($SourceDir -ne "") {
    foreach ($file in @(Get-ChildItem -LiteralPath $SourceDir -File -Recurse -Force -Include *.ts)) { ScanSource $file.FullName $file.Name }
} else {
    foreach ($f in $files) {
        if ($f.EndsWith(".ts") -and ($f.StartsWith("battlerite/") -or $f.StartsWith("tests/vm/battlerite"))) {
            $full = Join-Path $backends $f
            if (Test-Path -LiteralPath $full) { ScanSource $full $f }
        }
    }
}

# Replay fixtures: structure only.
if ($ReplayFixtures -eq "") { $ReplayFixtures = Join-Path $backends "tests\vm\battlerite-replay\fixtures" }
$typeWord = '^(string|number|boolean|null|any|binary|unparsed)(\|(string|number|boolean|null|any))*$'
function Leaves($node, [string]$where) {
    if ($node -is [string]) { if ($node -notmatch $typeWord) { Fail "$where holds a value that is not a type word" } }
    elseif ($node -is [System.Collections.IEnumerable]) { foreach ($item in $node) { Leaves $item $where } }
    elseif ($node -is [pscustomobject]) { foreach ($p in $node.PSObject.Properties) { Leaves $p.Value $where } }
}
foreach ($file in @(Get-ChildItem -LiteralPath $ReplayFixtures -File -Recurse -Force -ErrorAction SilentlyContinue)) {
    $text = [System.IO.File]::ReadAllText($file.FullName)
    if ($text -match "[0-9]{7,}") { Fail "$($file.Name) has a run of 7 or more digits" }
    if ($text -match "[0-9A-Fa-f]{32,}") { Fail "$($file.Name) has a hex text of 32 or more characters" }
    if ($text -match "[A-Za-z0-9+/=]{40,}") { Fail "$($file.Name) has a base64-like text of 40 or more characters" }
    if ($file.Extension -eq ".json") {
        $doc = $text | ConvertFrom-Json
        foreach ($e in @($doc.endpoints)) {
            Leaves $e.request "$($file.Name) request of $($e.path)"
            Leaves $e.response "$($file.Name) response of $($e.path)"
        }
    }
}

if ($fails -gt 0) { Write-Host "battlerite hygiene: $fails problem(s)"; exit 1 }
Write-Host "battlerite hygiene ok"
