param(
    [string]$NativeDll = '',
    [string]$Configuration = 'Release'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc = Join-Path $framework 'csc.exe'
if (!(Test-Path -LiteralPath $csc)) { throw '.NET Framework 4.x compiler was not found.' }

function Resolve-NativeDll([string]$explicit) {
    if ($explicit) {
        if (!(Test-Path -LiteralPath $explicit)) { throw "Native library not found: $explicit" }
        return (Resolve-Path -LiteralPath $explicit).Path
    }
    $candidates = @(
        (Join-Path $root 'tools\HotUploadNative.dll'),
        (Join-Path $root 'HotUploadNative.dll')
    )
    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate) { return (Resolve-Path -LiteralPath $candidate).Path }
    }
    throw 'HotUploadNative.dll was not found; build it first (build.ps1 without -ManagedOnly) or pass -NativeDll.'
}

$outDir = Join-Path $root '.tests'
if (Test-Path -LiteralPath $outDir) { Remove-Item -LiteralPath $outDir -Recurse -Force }
New-Item -ItemType Directory -Path $outDir | Out-Null

$nativeDll = Resolve-NativeDll $NativeDll
Copy-Item -LiteralPath $nativeDll -Destination (Join-Path $outDir 'HotUploadNative.dll') -Force

$exe = Join-Path $outDir 'CabAssociationTests.exe'
$arguments = @('-nologo', '-codepage:65001', '-target:exe', '-platform:x64', '-optimize+', "-out:$exe",
               (Join-Path $root 'src\NativeHotswapBridge.cs'),
               (Join-Path $root 'src\CabNaming.cs'),
               (Join-Path $root 'tests\CabAssociationTests.cs'))
& $csc @arguments
if ($LASTEXITCODE -ne 0) { throw 'Test compilation failed.' }

Push-Location -LiteralPath $outDir
try {
    & $exe
    $code = $LASTEXITCODE
} finally {
    Pop-Location
}
if ($code -ne 0) { throw "Tests failed (exit $code)." }
Write-Host 'All tests passed.'
