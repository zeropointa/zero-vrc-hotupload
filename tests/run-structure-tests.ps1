param(
    [string]$ToolsDir = "",
    [string]$OutDir = ".tests-structure"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
if (-not $ToolsDir) {
    $ToolsDir = Join-Path $root "tools"
}
$assetsTools = Join-Path $ToolsDir "AssetsTools.NET.dll"
$netstandard = Join-Path $ToolsDir "netstandard.dll"
if (-not (Test-Path $assetsTools)) {
    throw "AssetsTools.NET.dll not found in '$ToolsDir'. Build the project first (build.ps1) or pass -ToolsDir."
}

$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { throw "csc.exe not found at $csc" }

$out = Join-Path $root $OutDir
if (Test-Path $out) { Remove-Item -Recurse -Force $out }
New-Item -ItemType Directory -Force -Path $out | Out-Null

$testExe = Join-Path $out "StructureSnapshotTests.exe"
& $csc -nologo -codepage:65001 -target:exe -platform:x64 -optimize+ `
    "-out:$testExe" `
    "-reference:$assetsTools" `
    "-reference:$netstandard" `
    (Join-Path $root "src\StructureSnapshot.cs") `
    (Join-Path $PSScriptRoot "StructureSnapshotTests.cs")
if ($LASTEXITCODE -ne 0) { throw "Compilation failed (exit $LASTEXITCODE)." }

& $testExe
$code = $LASTEXITCODE
if ($code -ne 0) { throw "Tests failed (exit $code)." }
