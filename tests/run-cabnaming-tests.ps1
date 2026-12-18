param(
    [string]$ToolsDir = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrEmpty($ToolsDir)) { $ToolsDir = Join-Path $root 'tools' }

$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (!(Test-Path -LiteralPath $csc)) { throw "csc.exe not found: $csc" }

$outDir = Join-Path $root '.tests-cabnaming'
if (Test-Path -LiteralPath $outDir) { Remove-Item -LiteralPath $outDir -Recurse -Force }
New-Item -ItemType Directory -Path $outDir | Out-Null

$exe = Join-Path $outDir 'CabNamingTests.exe'
$arguments = @('-nologo', '-codepage:65001', '-target:exe', '-platform:x64', '-optimize+', "-out:$exe",
               (Join-Path $root 'src\CabNaming.cs'),
               (Join-Path $root 'tests\CabNamingTests.cs'))
& $csc @arguments
if ($LASTEXITCODE -ne 0) { throw 'Test compilation failed.' }

Push-Location -LiteralPath $outDir
try {
    & $exe
    $code = $LASTEXITCODE
} finally {
    Pop-Location
}
exit $code
