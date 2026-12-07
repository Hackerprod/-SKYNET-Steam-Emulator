# Compares the be* host functions declared in runtime-globals.d.ts with the lists registered by the C# host and by
# the VM test harness, and checks that the framework only calls declared functions. Exit code 1 on any drift.
$ErrorActionPreference = "Stop"

$root = Resolve-Path "$PSScriptRoot\.."
$serverRoot = Resolve-Path "$root\.."

# Used only while the C# host has not been written yet.
$contractFallback = @(
    "beReq", "beReqBody", "beReqText", "beRespond", "beFallthrough",
    "beUtf8Decode", "beBase64Encode", "beBase64Decode", "beHexEncode", "beHexDecode",
    "beSha256", "beHmacSha256", "beRandomBytes", "beRsaEncrypt",
    "beDbGet", "beDbPut", "beDbDelete", "beDbList", "beFixtureExists", "beFixtureBytes", "beLog",
    "beWsEvent", "beWsAccept", "beWsSend", "beWsSendBinary", "beWsClose"
)

function Get-Matches([string[]]$files, [string]$pattern) {
    $names = New-Object System.Collections.Generic.HashSet[string]
    foreach ($file in $files) {
        $text = [System.IO.File]::ReadAllText($file)
        foreach ($m in [regex]::Matches($text, $pattern)) {
            [void]$names.Add($m.Groups[1].Value)
        }
    }
    return $names
}

$declared = Get-Matches @("$root\runtime-globals.d.ts") 'function\s+(be[A-Z][A-Za-z0-9]*)\s*\('

# C# host: tuples ("beName", ...) in the host function groups and direct RegisterHostFunction("be", "beName", ...).
# The shared groups (data, crypto, storage) live in Services\HostApi.
$hostDir = Join-Path $serverRoot "Services\Backends"
$sharedDir = Join-Path $serverRoot "Services\HostApi"
if (Test-Path -LiteralPath $hostDir) {
    $csFiles = @(Get-ChildItem -LiteralPath $hostDir, $sharedDir -Recurse -Filter "*.cs" | ForEach-Object { $_.FullName })
    $registered = Get-Matches $csFiles '\(\s*"(be[A-Z][A-Za-z0-9]*)"\s*,'
    $hostSource = "C# host (Services\Backends, Services\HostApi)"
} else {
    $registered = New-Object System.Collections.Generic.HashSet[string] (,[string[]]$contractFallback)
    $hostSource = "contract list (Services\Backends not found)"
}

# VM test harness: the ContractNames array (names beTest* are harness-only).
$harnessFile = "$root\tools\vm-harness\Program.cs"
$harnessText = [System.IO.File]::ReadAllText($harnessFile)
$block = [regex]::Match($harnessText, 'ContractNames\s*=\s*\{(.*?)\};', "Singleline").Groups[1].Value
$harness = New-Object System.Collections.Generic.HashSet[string]
foreach ($m in [regex]::Matches($block, '"(be[A-Z][A-Za-z0-9]*)"')) { [void]$harness.Add($m.Groups[1].Value) }

# Framework calls.
$frameworkFiles = @(Get-ChildItem -LiteralPath "$root\framework" -Recurse -Filter "*.ts" | ForEach-Object { $_.FullName })
$used = Get-Matches $frameworkFiles '\b(be[A-Z][A-Za-z0-9]*)\s*\('

$problems = New-Object System.Collections.Generic.List[string]

function Compare-Sets([string]$leftName, $left, [string]$rightName, $right) {
    foreach ($n in ($left | Sort-Object)) { if (-not $right.Contains($n)) { $problems.Add("$n is in $leftName but missing from $rightName") } }
    foreach ($n in ($right | Sort-Object)) { if (-not $left.Contains($n)) { $problems.Add("$n is in $rightName but missing from $leftName") } }
}

Compare-Sets "runtime-globals.d.ts" $declared $hostSource $registered
Compare-Sets "runtime-globals.d.ts" $declared "tools/vm-harness ContractNames" $harness
foreach ($n in ($used | Sort-Object)) { if (-not $declared.Contains($n)) { $problems.Add("framework calls $n which is not declared in runtime-globals.d.ts") } }

if ($problems.Count -gt 0) {
    $problems | ForEach-Object { Write-Error $_ }
    throw "Host function drift detected."
}

Write-Host "Host function check passed: $($declared.Count) functions match runtime-globals.d.ts, $hostSource and the VM harness."
