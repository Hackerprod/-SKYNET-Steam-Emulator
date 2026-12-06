# Self-test of the Battlerite hygiene guard: decoy sources with a real-looking id, a hex text and a base64 text must each be
# refused, and a clean source with the allowed idioms must pass.
$ErrorActionPreference = "Stop"
$guard = Join-Path $PSScriptRoot "verify-battlerite-hygiene.ps1"
$dir = Join-Path ([System.IO.Path]::GetTempPath()) ("hygiene-decoy-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $dir | Out-Null
$failed = 0
function Run([string]$name, [string]$content, [bool]$expectOk) {
    $sub = Join-Path $dir $name
    New-Item -ItemType Directory -Path $sub | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $sub "decoy.ts"), $content)
    & powershell -NoProfile -ExecutionPolicy Bypass -File $guard -SourceDir $sub | Out-Null
    $ok = ($LASTEXITCODE -eq 0)
    if ($ok -ne $expectOk) { Write-Host "FAIL hygiene self-test: $name (guard ok=$ok, expected $expectOk)"; $script:failed++ }
}
try {
    Run "digits" ('const id = ' + ('7' * 17) + ';') $false
    Run "hex" ('const h = "' + ('a1' * 16) + '";') $false
    Run "base64" ('const t = "' + ('QUJD' * 12) + '";') $false
    Run "clean" 'const cap = 1000000; const max = 2147483647; const id = ["76561198", "000000201"].join(""); const x = "0".repeat(32);' $true
}
finally { Remove-Item -LiteralPath $dir -Recurse -Force -ErrorAction SilentlyContinue }
if ($failed -gt 0) { exit 1 }
Write-Host "battlerite hygiene self-test ok"
