# Generates the web-protocol schema (request and response classes of the installed game) by reflection-only loading.
# Nothing of the game is executed. Output: names and types only, closure of types reachable from the request classes.
# Output is deterministic: UTF-8 without BOM, LF line endings, one line per endpoint and per type, sorted.
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File gen-schema.ps1 -GameManaged <...\Battlerite_Data\Managed> -Out <schema.json>
param(
    [Parameter(Mandatory = $true)][string]$GameManaged,
    [Parameter(Mandatory = $true)][string]$Out
)
$ErrorActionPreference = 'Stop'
$dir = (Resolve-Path -LiteralPath $GameManaged).Path
$h = [System.ResolveEventHandler] {
    param($s, $e)
    $n = New-Object System.Reflection.AssemblyName($e.Name)
    if ($n.Name -eq 'mscorlib') { return [System.Reflection.Assembly]::ReflectionOnlyLoad('mscorlib, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089') }
    $p = Join-Path $dir ($n.Name + '.dll')
    if (Test-Path -LiteralPath $p) { return [System.Reflection.Assembly]::ReflectionOnlyLoadFrom($p) }
    try { return [System.Reflection.Assembly]::ReflectionOnlyLoad($e.Name) } catch { return $null }
}
[AppDomain]::CurrentDomain.add_ReflectionOnlyAssemblyResolve($h)

$all = @()
foreach ($dll in 'MergedShared.dll', 'MergedUnity.dll') {
    $a = [System.Reflection.Assembly]::ReflectionOnlyLoadFrom((Join-Path $dir $dll))
    $ts = try { $a.GetTypes() } catch [System.Reflection.ReflectionTypeLoadException] { $_.Exception.Types | Where-Object { $_ } }
    $all += $ts
}
$byFull = @{}
foreach ($t in $all) { $byFull[$t.FullName] = $t }

$scalar = @{
    'System.String' = 'String'; 'System.Boolean' = 'Boolean'; 'System.Int32' = 'Int32'; 'System.UInt32' = 'UInt32'
    'System.Int64' = 'Int64'; 'System.UInt64' = 'UInt64'; 'System.Single' = 'Single'; 'System.Double' = 'Double'
    'System.Int16' = 'Int16'; 'System.UInt16' = 'UInt16'; 'System.Byte' = 'Byte'; 'System.SByte' = 'SByte'
    'System.Decimal' = 'Decimal'; 'System.Object' = 'Object'; 'System.DateTime' = 'DateTime'
}
$types = @{}        # short name -> ordered record
$queue = New-Object System.Collections.Generic.Queue[object]
$shortOf = @{}      # full name -> short name

function ShortName([Type]$t) {
    if ($shortOf.ContainsKey($t.FullName)) { return $shortOf[$t.FullName] }
    $n = $t.Name -replace '`.*$', ''
    if ($t.IsNested) { $n = ($t.DeclaringType.Name + '.' + $n) }
    $taken = $shortOf.Values -contains $n
    if ($taken) { $n = $t.FullName }
    $shortOf[$t.FullName] = $n
    return $n
}

function TypeRef([Type]$t) {
    if ($t.IsArray) { return 'Array<' + (TypeRef $t.GetElementType()) + '>' }
    if ($t.IsGenericType) {
        $d = $t.GetGenericTypeDefinition().Name -replace '`.*$', ''
        $args = @($t.GetGenericArguments() | ForEach-Object { TypeRef $_ })
        return $d + '<' + ($args -join ',') + '>'
    }
    if ($scalar.ContainsKey($t.FullName)) { return $scalar[$t.FullName] }
    if ($t.IsEnum) { Enqueue $t; return 'enum:' + (ShortName $t) }
    if ($byFull.ContainsKey($t.FullName)) { Enqueue $t; return (ShortName $t) }
    return 'External:' + $t.Name
}

function Enqueue([Type]$t) {
    $n = ShortName $t
    if (-not $types.ContainsKey($n)) { $types[$n] = $null; $queue.Enqueue($t) }
}

function AttrArg($ca) { try { return $ca.ToString() } catch { return '' } }

function Describe([Type]$t) {
    $rec = [ordered]@{}
    if ($t.IsEnum) {
        $stringEnum = $false
        foreach ($ca in [System.Reflection.CustomAttributeData]::GetCustomAttributes($t)) { if ((AttrArg $ca) -match 'StringEnumConverter') { $stringEnum = $true } }
        $rec['kind'] = 'enum'
        $rec['wire'] = $(if ($stringEnum) { 'string' } else { 'number' })
        if ($stringEnum) { $rec['members'] = @($t.GetFields([Reflection.BindingFlags]'Public,Static') | ForEach-Object { $_.Name }) }
        return $rec
    }
    $base = $null
    if ($t.BaseType -and $byFull.ContainsKey($t.BaseType.FullName)) { Enqueue $t.BaseType; $base = ShortName $t.BaseType }
    if ($base) { $rec['base'] = $base }
    foreach ($ca in [System.Reflection.CustomAttributeData]::GetCustomAttributes($t)) {
        $s = AttrArg $ca
        if ($s -match 'JsonObjectAttribute') { $rec['serialization'] = $(if ($s -match 'MemberSerialization\)2') { 'fields' } elseif ($s -match 'MemberSerialization\)1') { 'optIn' } else { 'optOut' }) }
    }
    $fields = [ordered]@{}
    foreach ($f in $t.GetFields([Reflection.BindingFlags]'Public,NonPublic,Instance,DeclaredOnly')) {
        if ($f.Name -like '*k__BackingField' -or $f.IsStatic) { continue }
        $attrs = @()
        foreach ($ca in [System.Reflection.CustomAttributeData]::GetCustomAttributes($f)) {
            $s = AttrArg $ca
            if ($s -match 'JsonIgnore') { $attrs += 'ignore' }
            if ($s -match 'JsonProperty.*PropertyName = "([^"]+)"') { $attrs += ('name=' + $Matches[1]) }
            if ($s -match 'StringEnumConverter') { $attrs += 'stringEnum' }
        }
        $entry = TypeRef $f.FieldType
        if ($attrs.Count -gt 0) { $entry = $entry + ' [' + ($attrs -join ',') + ']' }
        $fields[$f.Name] = $entry
    }
    $rec['fields'] = $fields
    return $rec
}

$endpoints = [ordered]@{}
$rows = @()
foreach ($t in $all) {
    foreach ($ca in [System.Reflection.CustomAttributeData]::GetCustomAttributes($t)) {
        if ($ca.Constructor.DeclaringType.Name -ne 'RequestAttribute') { continue }
        $args = $ca.ConstructorArguments
        $respT = $args[3].Value
        $rows += [pscustomobject]@{
            Path = [string]$args[2].Value; Method = [int]$args[0].Value; Kind = [int]$args[1].Value
            Req = $t; Res = $respT
        }
    }
}
# `auth` = a bearer session is required. Measured on real traffic: only the Steam login is called without one (the
# attribute flag of the game classes does not say this: it is true for the login and for unrelated endpoints).
$anonymous = @('/auth/steam-async/v1#2')
foreach ($r in ($rows | Sort-Object Path, Method)) {
    $key = $r.Path + '#' + $r.Method
    $endpoints[$key] = [ordered]@{ kind = $r.Kind; auth = (-not ($anonymous -contains $key)); request = (TypeRef $r.Req); response = (TypeRef $r.Res) }
}
while ($queue.Count -gt 0) {
    $t = $queue.Dequeue()
    $types[(ShortName $t)] = Describe $t
}
$sorted = [ordered]@{}
foreach ($k in ($types.Keys | Sort-Object)) { $sorted[$k] = $types[$k] }
$doc = [ordered]@{
    note = 'Names and types only. Generated by gen-schema.ps1 from the installed game assemblies (reflection-only).'
    methods = [ordered]@{ '1' = 'GET'; '2' = 'POST'; '3' = 'PUT'; '4' = 'DELETE' }
    endpoints = $endpoints
    types = $sorted
}
# One line per endpoint and per type (stable, reviewable diffs, small).
$sb = New-Object System.Text.StringBuilder
[void]$sb.Append("{`n")
[void]$sb.Append('"note":' + ($doc['note'] | ConvertTo-Json -Compress) + ",`n")
[void]$sb.Append('"methods":' + ($doc['methods'] | ConvertTo-Json -Compress) + ",`n")
[void]$sb.Append("`"endpoints`":{`n")
$i = 0
foreach ($k in $endpoints.Keys) {
    $i++
    [void]$sb.Append(('  ' + ($k | ConvertTo-Json -Compress) + ':' + ($endpoints[$k] | ConvertTo-Json -Compress -Depth 4)) + $(if ($i -lt $endpoints.Count) { ",`n" } else { "`n" }))
}
[void]$sb.Append("},`n`"types`":{`n")
$i = 0
foreach ($k in $sorted.Keys) {
    $i++
    [void]$sb.Append(('  ' + ($k | ConvertTo-Json -Compress) + ':' + ($sorted[$k] | ConvertTo-Json -Compress -Depth 4)) + $(if ($i -lt $sorted.Count) { ",`n" } else { "`n" }))
}
[void]$sb.Append("}`n}`n")
$json = $sb.ToString()
$Out = [System.IO.Path]::GetFullPath($Out)
[System.IO.File]::WriteAllText($Out, $json, (New-Object System.Text.UTF8Encoding($false)))
"endpoints=$($endpoints.Count) types=$($sorted.Count) bytes=$((Get-Item -LiteralPath $Out).Length)"
