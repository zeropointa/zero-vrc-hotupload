# 合成 fixture 端到端测试：不需要真实 VRCA/VRCW 样本。
# 依赖 tools\ 下的 AssetsTools.NET.dll / netstandard.dll / HotswapTool.exe / xz.exe。
param(
    [string]$ToolsDir = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($ToolsDir)) { $ToolsDir = Join-Path $root 'tools' }
$ToolsDir = (Resolve-Path $ToolsDir).Path

$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$outDir = Join-Path $root '.tests-seg'
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

$assets = Join-Path $ToolsDir 'AssetsTools.NET.dll'
$netstandard = Join-Path $ToolsDir 'netstandard.dll'
foreach ($required in @($assets, $netstandard, (Join-Path $ToolsDir 'HotswapTool.exe'))) {
    if (-not (Test-Path $required)) {
        throw "缺少 $required。先跑 build.ps1 -ManagedOnly，或用 -ToolsDir 指向包含这些文件的目录。"
    }
}

$source = Join-Path $root 'tests\SegmentedPackTests.cs'
$exe = Join-Path $outDir 'SegmentedPackTests.exe'

& $csc -nologo -codepage:65001 -target:exe -platform:x64 -optimize+ -out:$exe `
    -reference:$assets -reference:$netstandard $source
if ($LASTEXITCODE -ne 0) { throw "编译测试失败 (exit $LASTEXITCODE)" }

Copy-Item $assets (Join-Path $outDir 'AssetsTools.NET.dll') -Force
Copy-Item $netstandard (Join-Path $outDir 'netstandard.dll') -Force

Push-Location $root
try {
    & $exe $ToolsDir
    $code = $LASTEXITCODE
} finally {
    Pop-Location
}
exit $code
