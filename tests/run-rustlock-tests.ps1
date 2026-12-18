param(
    [string]$ToolsDir = '',
    [string]$SamplesDir = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrEmpty($ToolsDir)) { $ToolsDir = Join-Path $root 'tools' }

$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (!(Test-Path -LiteralPath $csc)) { throw "csc.exe not found: $csc" }

$outDir = Join-Path $root '.tests-rustlock'
if (Test-Path -LiteralPath $outDir) { Remove-Item -LiteralPath $outDir -Recurse -Force }
New-Item -ItemType Directory -Path $outDir | Out-Null
$workDir = Join-Path $outDir 'tmp'
New-Item -ItemType Directory -Path $workDir | Out-Null

$exe = Join-Path $outDir 'RustLockEngineTests.exe'
$arguments = @('-nologo', '-codepage:65001', '-target:exe', '-platform:x64', '-optimize+', "-out:$exe",
               (Join-Path $root 'src\RustLockEngine.cs'),
               (Join-Path $root 'tests\RustLockEngineTests.cs'))
& $csc @arguments
if ($LASTEXITCODE -ne 0) { throw 'Test compilation failed.' }

try {
    if ([string]::IsNullOrEmpty($SamplesDir)) { $SamplesDir = $env:ZEROX_LOCK_SAMPLES }
    if ([string]::IsNullOrEmpty($SamplesDir)) { & $exe $ToolsDir $workDir }
    else { & $exe $ToolsDir $workDir $SamplesDir }
    $code = $LASTEXITCODE
} finally {
    if (Test-Path -LiteralPath $outDir) { Remove-Item -LiteralPath $outDir -Recurse -Force -ErrorAction SilentlyContinue }
}
exit $code
