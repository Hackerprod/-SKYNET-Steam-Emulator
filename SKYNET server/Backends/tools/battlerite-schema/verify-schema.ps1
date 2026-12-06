# Checks the committed web-protocol schema: it parses, has the expected endpoint count, every referenced type exists
# and the file obeys the size, string-length, digit-run, BOM and line-ending rules. Reads nothing from the game.
param([string]$Schema = (Join-Path $PSScriptRoot "..\..\battlerite\schema\web-protocol.json"))
$ErrorActionPreference = "Stop"
$fails = 0
function Check([string]$name, [bool]$ok, [string]$detail = "") {
    if ($ok) { Write-Host "PASS $name" } else { Write-Host "FAIL $name $detail"; $script:fails++ }
}

$path = (Resolve-Path -LiteralPath $Schema).Path
$bytes = [System.IO.File]::ReadAllBytes($path)
$text = [System.Text.Encoding]::UTF8.GetString($bytes)
Check "size at most 96 KiB" ($bytes.Length -le 96 * 1024) "$($bytes.Length) bytes"
Check "no BOM" (-not ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF))
Check "LF line endings only" (-not $text.Contains("`r"))
Check "no digit run of six or more" (-not ($text -match "[0-9]{6,}"))
$longest = 0
foreach ($m in [regex]::Matches($text, '"((?:[^"\\]|\\.)*)"')) { if ($m.Groups[1].Length -gt $longest) { $longest = $m.Groups[1].Length } }
Check "strings at most 128 characters" ($longest -le 128) "longest $longest"

$doc = $text | ConvertFrom-Json
$endpoints = @($doc.endpoints.PSObject.Properties)
$types = @{}
foreach ($p in $doc.types.PSObject.Properties) { $types[$p.Name] = $p.Value }
Check "142 endpoints" ($endpoints.Count -eq 142) "$($endpoints.Count)"
$anon = @($endpoints | Where-Object { -not $_.Value.auth } | ForEach-Object { $_.Name })
Check "only the Steam login is without a bearer" ($anon.Count -eq 1 -and $anon[0] -eq "/auth/steam-async/v1#2") ($anon -join ",")
Check "types present" ($types.Count -gt 0) "$($types.Count)"

$known = @("String", "Boolean", "Int32", "UInt32", "Int64", "UInt64", "Single", "Double", "Int16", "UInt16", "Byte", "SByte",
    "Decimal", "Object", "DateTime")
$generics = @("List", "Nullable", "Dictionary", "Array", "HashSet", "IList", "IDictionary", "IEnumerable")
$missing = New-Object System.Collections.Generic.List[string]
function CheckRef([string]$ref, [string]$where) {
    $r = ($ref -replace " \[[^\]]*\]$", "") -replace "^enum:", ""
    foreach ($tok in ($r -split "[<>,]")) {
        $t = ($tok -replace "^enum:", "").Trim()
        if ($t -eq "") { continue }
        if ($known -contains $t -or $generics -contains $t -or $types.ContainsKey($t)) { continue }
        $missing.Add("$where -> $t")
    }
}
foreach ($e in $endpoints) {
    CheckRef $e.Value.request $e.Name
    CheckRef $e.Value.response $e.Name
}
foreach ($k in $types.Keys) {
    $t = $types[$k]
    if ($t.PSObject.Properties.Name -contains "base") { CheckRef $t.base $k }
    if ($t.PSObject.Properties.Name -contains "fields") {
        foreach ($f in $t.fields.PSObject.Properties) { CheckRef ([string]$f.Value) "$k.$($f.Name)" }
    }
}
Check "every referenced type exists" ($missing.Count -eq 0) (($missing | Select-Object -First 5) -join "; ")
Check "no unresolved external type" (-not $text.Contains("External:"))
$stringEnums = @($types.Values | Where-Object { $_.kind -eq "enum" -and $_.wire -eq "string" })
Check "string enums list members" (@($stringEnums | Where-Object { -not $_.members }).Count -eq 0)

if ($fails -gt 0) { Write-Host "battlerite schema: $fails failed"; exit 1 }
Write-Host "battlerite schema ok"
