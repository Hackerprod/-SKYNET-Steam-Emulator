# Runs the TypeScript test suites under tests/vm and compiles every module in the embedded runtime the server uses,
# against the in-memory fake host in tools/vm-harness. Needs the .NET SDK; build output goes to the temp folder.
$ErrorActionPreference = "Stop"

$root = Resolve-Path "$PSScriptRoot\.."
$project = "$root\tools\vm-harness\VmHarness.csproj"

& dotnet build $project -c Release --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "VmHarness build failed." }

$exe = Join-Path ([System.IO.Path]::GetTempPath()) "skynet-vm-harness\bin\Release\net8.0\VmHarness.exe"
& $exe test "$root"
$testExit = $LASTEXITCODE
& $exe compile "$root"
$compileExit = $LASTEXITCODE

if ($testExit -ne 0 -or $compileExit -ne 0) { throw "VM tests failed." }
Write-Host "VM tests passed."
