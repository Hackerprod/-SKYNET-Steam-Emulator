<#
  Checks a published SKYNET Aether Client folder (or the package that holds it). Every check prints one line,
  PASS or FAIL; the exit code is 1 when any check failed.

    -PublishDir  the package root (the folder that holds "SKYNET Aether Client" and "SKYNET Client"); also checks that the launcher the client
                 looks up (SKYNET Client\SKYNET Steam Client.exe) is there.
    -ClientDir   the Aether client folder itself (CI, where there is no launcher beside it).
    -NativeDir   folder with the aether_core.dll the build was given; the shipped one must be byte-identical (not compared when omitted).
    -VcDir       folder with the VC runtime dlls the build was given; the shipped ones must be byte-identical (not compared when omitted).

  The checks read headers and bytes only; nothing is run and no tool such as dumpbin is needed.
#>
param(
    [string]$PublishDir,
    [string]$ClientDir,
    [string]$NativeDir,
    [string]$VcDir
)

$ErrorActionPreference = "Stop"
if (-not $ClientDir -and $PublishDir) { $ClientDir = Join-Path $PublishDir "SKYNET Aether Client" }
if (-not $ClientDir) { Write-Host "usage: verify-aether-publish.ps1 -PublishDir <package root> | -ClientDir <folder> [-NativeDir <folder>] [-VcDir <folder>]"; exit 2 }
if (-not (Test-Path -LiteralPath $ClientDir -PathType Container)) { Write-Host "FAIL client folder: '$ClientDir' does not exist"; exit 1 }
$ClientDir = (Resolve-Path -LiteralPath $ClientDir).Path

$script:failed = 0
function Pass($name, $detail) { if ($detail) { Write-Host "PASS $name ($detail)" } else { Write-Host "PASS $name" } }
function Fail($name, $detail) { $script:failed++; Write-Host "FAIL ${name}: $detail" }
function Note($text) { Write-Host "NOTE $text" }

Add-Type -TypeDefinition @"
using System;
public static class ByteSearch {
    public static bool Contains(byte[] hay, byte[] needle) {
        int last = hay.Length - needle.Length;
        int i = 0;
        while (i <= last) {
            i = Array.IndexOf<byte>(hay, needle[0], i, last - i + 1);
            if (i < 0) return false;
            int k = 1;
            while (k < needle.Length && hay[i + k] == needle[k]) k++;
            if (k == needle.Length) return true;
            i++;
        }
        return false;
    }
}
"@

$vcNames = @("msvcp140.dll", "msvcp140_1.dll", "vcruntime140.dll", "vcruntime140_1.dll")

# ---- PE header reading (machine and import names) ----
function Read-PeInfo([string]$path) {
    $b = [IO.File]::ReadAllBytes($path)
    if ($b.Length -lt 0x100 -or $b[0] -ne 0x4D -or $b[1] -ne 0x5A) { throw "not an MZ file" }
    $pe = [BitConverter]::ToInt32($b, 0x3C)
    if ($pe -lt 0 -or $pe + 24 -gt $b.Length -or [BitConverter]::ToUInt32($b, $pe) -ne 0x00004550) { throw "no PE signature" }
    $machine = [BitConverter]::ToUInt16($b, $pe + 4)
    $nsec = [BitConverter]::ToUInt16($b, $pe + 6)
    $optSize = [BitConverter]::ToUInt16($b, $pe + 20)
    $opt = $pe + 24
    $magic = [BitConverter]::ToUInt16($b, $opt)
    $ddOff = if ($magic -eq 0x20B) { $opt + 112 } elseif ($magic -eq 0x10B) { $opt + 96 } else { throw "unknown optional header magic" }
    $secs = @()
    $s = $opt + $optSize
    for ($i = 0; $i -lt $nsec; $i++) {
        $o = $s + 40 * $i
        $secs += [pscustomobject]@{
            VSize = [BitConverter]::ToUInt32($b, $o + 8); VA = [BitConverter]::ToUInt32($b, $o + 12)
            RawSize = [BitConverter]::ToUInt32($b, $o + 16); Raw = [BitConverter]::ToUInt32($b, $o + 20)
        }
    }
    $toOff = {
        param([uint32]$rva)
        foreach ($x in $secs) {
            $len = [Math]::Max($x.VSize, $x.RawSize)
            if ($rva -ge $x.VA -and $rva -lt $x.VA + $len) { return [int]($rva - $x.VA + $x.Raw) }
        }
        return -1
    }
    $readName = {
        param([int]$off)
        $e = $off
        while ($e -lt $b.Length -and $b[$e] -ne 0) { $e++ }
        return [Text.Encoding]::ASCII.GetString($b, $off, $e - $off)
    }
    $imports = New-Object System.Collections.Generic.List[string]
    # directory 1: import table (20-byte descriptors, name RVA at +12); directory 13: delay-load (32-byte descriptors, name RVA at +4)
    foreach ($d in @(@{ Idx = 1; Size = 20; NameAt = 12 }, @{ Idx = 13; Size = 32; NameAt = 4 })) {
        $rva = [BitConverter]::ToUInt32($b, $ddOff + 8 * $d.Idx)
        if ($rva -eq 0) { continue }
        $off = & $toOff $rva
        if ($off -lt 0) { throw "import directory outside the sections" }
        while ($off + $d.Size -le $b.Length) {
            $nameRva = [BitConverter]::ToUInt32($b, $off + $d.NameAt)
            $anyField = $false
            for ($k = 0; $k -lt $d.Size; $k += 4) { if ([BitConverter]::ToUInt32($b, $off + $k) -ne 0) { $anyField = $true; break } }
            if (-not $anyField) { break }
            $no = & $toOff $nameRva
            if ($no -lt 0) { throw "import name outside the sections" }
            $imports.Add((& $readName $no))
            $off += $d.Size
        }
    }
    return [pscustomobject]@{ Machine = $machine; Imports = $imports.ToArray() }
}

# ---- 1. required files ----
$req = @(
    "SKYNET.Aether.Client.exe", "SKYNET.Aether.Client.dll", "aether_core.dll",
    "msvcp140.dll", "msvcp140_1.dll", "vcruntime140.dll", "vcruntime140_1.dll",
    "css\base.css", "css\library.css", "css\fa-ttf.css",
    "fonts\fa-solid-900.ttf", "fonts\inter-latin-400-normal.ttf",
    "img\skynet-logo.png", "THIRD-PARTY\AetherUI-LICENSE.txt",
    "GET .NET 10 DESKTOP RUNTIME.url"
)
foreach ($r in $req) {
    $p = Join-Path $ClientDir $r
    if (Test-Path -LiteralPath $p -PathType Leaf) {
        if ((Get-Item -LiteralPath $p).Length -gt 0) { Pass "file $r" } else { Fail "file $r" "is empty" }
    } else { Fail "file $r" "missing" }
}
$licPath = Join-Path $ClientDir "THIRD-PARTY\AetherUI-LICENSE.txt"
if (Test-Path -LiteralPath $licPath) {
    if ((Get-Content -LiteralPath $licPath -Raw) -match "AetherUI contributors") { Pass "licence text names AetherUI contributors" }
    else { Fail "licence text" "THIRD-PARTY\AetherUI-LICENSE.txt does not contain 'AetherUI contributors'" }
}
$urlPath = Join-Path $ClientDir "GET .NET 10 DESKTOP RUNTIME.url"
if (Test-Path -LiteralPath $urlPath) {
    if ((Get-Content -LiteralPath $urlPath -Raw) -match "dotnet\.microsoft\.com") { Pass "runtime shortcut points at dotnet.microsoft.com" }
    else { Fail "runtime shortcut" "'GET .NET 10 DESKTOP RUNTIME.url' does not contain 'dotnet.microsoft.com'" }
}

# ---- 2. framework-dependent criterion (the published client needs the .NET 10 Desktop Runtime on the user's PC;
#          it ships no bundled CLR/shared framework of its own) ----
$rc = Join-Path $ClientDir "SKYNET.Aether.Client.runtimeconfig.json"
if (Test-Path -LiteralPath $rc) {
    try {
        $o = (Get-Content -LiteralPath $rc -Raw | ConvertFrom-Json).runtimeOptions
        $frameworks = @()
        if ($o.framework) { $frameworks += $o.framework.name }
        if ($o.frameworks) { $frameworks += $o.frameworks.name }
        if (@($o.PSObject.Properties.Name) -contains "includedFrameworks") {
            Fail "framework-dependent" "runtimeconfig.json has includedFrameworks (still a self-contained publish)"
        } elseif ($frameworks -notcontains "Microsoft.WindowsDesktop.App") {
            Fail "framework-dependent" "runtimeconfig.json does not require Microsoft.WindowsDesktop.App (frameworks: $($frameworks -join ', '))"
        } else { Pass "framework-dependent runtimeconfig (requires Microsoft.WindowsDesktop.App)" ($frameworks -join ", ") }
    } catch { Fail "framework-dependent" "runtimeconfig.json unreadable: $($_.Exception.Message)" }
} else { Fail "framework-dependent" "SKYNET.Aether.Client.runtimeconfig.json missing" }
$deps = Join-Path $ClientDir "SKYNET.Aether.Client.deps.json"
if (Test-Path -LiteralPath $deps) {
    try {
        $rt = (Get-Content -LiteralPath $deps -Raw | ConvertFrom-Json).runtimeTarget.name
        if ($rt -match "/win-x64$") { Pass "deps.json runtime target" $rt } else { Fail "deps.json runtime target" "'$rt' is not a /win-x64 target" }
    } catch { Fail "deps.json runtime target" "deps.json unreadable: $($_.Exception.Message)" }
} else { Fail "deps.json runtime target" "SKYNET.Aether.Client.deps.json missing" }

# ---- 3. aether_core.dll: machine and imports ----
$core = Join-Path $ClientDir "aether_core.dll"
if (Test-Path -LiteralPath $core) {
    try {
        $info = Read-PeInfo $core
        if ($info.Machine -eq 0x8664) { Pass "aether_core.dll machine x64" } else { Fail "aether_core.dll machine" ("0x{0:X4} is not x64 (0x8664)" -f $info.Machine) }
        $bad = @()
        foreach ($imp in ($info.Imports | Sort-Object -Unique)) {
            $l = $imp.ToLowerInvariant()
            if ($vcNames -contains $l) {
                if (-not (Test-Path -LiteralPath (Join-Path $ClientDir $l))) { $bad += "$imp (not in the folder)" }
            } elseif ($l -eq "kernel32.dll" -or $l -like "api-ms-win-crt-*") {
                continue
            } elseif ($l -match "^(d2d1|dwrite|d3d|dxgi|dcomp|shcore|gdi32|user32)") {
                Note "aether_core.dll now imports ${imp}: the Direct2D/DirectWrite floor statement needs revisiting"
            } else { $bad += "$imp (not an allowed import)" }
        }
        if ($bad.Count -eq 0) { Pass "aether_core.dll imports" ((($info.Imports | Sort-Object -Unique).Count).ToString() + " dlls: VC runtime present, UCRT, KERNEL32") }
        else { Fail "aether_core.dll imports" ($bad -join "; ") }
    } catch { Fail "aether_core.dll PE" $_.Exception.Message }
}
foreach ($v in $vcNames) {
    $p = Join-Path $ClientDir $v
    if (Test-Path -LiteralPath $p) {
        try { $m = (Read-PeInfo $p).Machine; if ($m -ne 0x8664) { Fail "$v machine" ("0x{0:X4} is not x64" -f $m) } }
        catch { Fail "$v PE" $_.Exception.Message }
    }
}

# ---- 4. shipped files are the build inputs ----
function Compare-Input([string]$dir, [string[]]$names, [string]$label) {
    foreach ($n in $names) {
        $src = Join-Path $dir $n; $dst = Join-Path $ClientDir $n
        if (-not (Test-Path -LiteralPath $src)) { Fail "$label $n" "source '$src' not found"; continue }
        if (-not (Test-Path -LiteralPath $dst)) { continue }   # reported by check 1
        if ((Get-FileHash -LiteralPath $src -Algorithm SHA256).Hash -eq (Get-FileHash -LiteralPath $dst -Algorithm SHA256).Hash) { Pass "$label $n identical to its build input" }
        else { Fail "$label $n" "differs (sha256) from the build input in '$dir'" }
    }
}
if ($NativeDir) { Compare-Input $NativeDir @("aether_core.dll") "native" } else { Note "native dll not compared with a build input (no -NativeDir)" }
if ($VcDir) { Compare-Input $VcDir $vcNames "vc runtime" } else { Note "VC runtime dlls not compared with a build input (no -VcDir)" }

# ---- 5. no scratch path in any file, in UTF-8 and UTF-16LE ----
$needles = @([Text.Encoding]::UTF8.GetBytes("SkynetScratch"), [Text.Encoding]::Unicode.GetBytes("SkynetScratch"))
$hits = @()
$count = 0
foreach ($f in Get-ChildItem -LiteralPath $ClientDir -Recurse -File) {
    $count++
    $bytes = [IO.File]::ReadAllBytes($f.FullName)
    if ($bytes.Length -lt 26) { continue }
    if ([ByteSearch]::Contains($bytes, $needles[0])) { $hits += "$($f.FullName.Substring($ClientDir.Length + 1)) (UTF-8)" }
    if ([ByteSearch]::Contains($bytes, $needles[1])) { $hits += "$($f.FullName.Substring($ClientDir.Length + 1)) (UTF-16)" }
}
if ($hits.Count -eq 0) { Pass "no scratch path in any file" "$count files, UTF-8 and UTF-16LE" } else { Fail "scratch path" ($hits -join "; ") }

# ---- 6. the launcher the client looks up ----
if ($PublishDir) {
    $l = Join-Path $PublishDir "SKYNET Client\SKYNET Steam Client.exe"
    if (Test-Path -LiteralPath $l -PathType Leaf) { Pass "launcher beside the client" } else { Fail "launcher beside the client" "SKYNET Client\SKYNET Steam Client.exe missing in '$PublishDir'" }
}

if ($script:failed -gt 0) { Write-Host "verify-aether-publish: $($script:failed) check(s) failed"; exit 1 }
Write-Host "verify-aether-publish: all checks passed"
exit 0
