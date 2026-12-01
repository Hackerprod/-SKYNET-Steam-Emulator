# Only framework/ may call the be* host functions; module code (<id>/main.ts and <id>/modules/**) uses the framework API.
$ErrorActionPreference = "Stop"

$root = Resolve-Path "$PSScriptRoot\.."
$skip = @("framework", "tests", "tools", "node_modules")
$pattern = '\bbe[A-Z][A-Za-z0-9]*\s*\('
$violations = New-Object System.Collections.Generic.List[string]

foreach ($dir in Get-ChildItem -LiteralPath $root -Directory) {
    if ($skip -contains $dir.Name) { continue }
    foreach ($file in Get-ChildItem -LiteralPath $dir.FullName -Recurse -Filter "*.ts") {
        foreach ($match in Select-String -LiteralPath $file.FullName -Pattern $pattern -AllMatches) {
            $violations.Add("$($file.FullName):$($match.LineNumber): $($match.Line.Trim())")
        }
    }
}

if ($violations.Count -gt 0) {
    $violations | ForEach-Object { Write-Error $_ }
    throw "Backend TS boundary check failed: modules must use the framework instead of be* host functions."
}

Write-Host "Backend TS boundary check passed."
