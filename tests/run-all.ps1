param(
    [string]$ToolsDir = ""
)

# Runs every test suite in tests/, in name order. A suite is any *.ps1 in this
# directory that is not this file; each one exits non-zero on failure.
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$self = $MyInvocation.MyCommand.Name

$suites = Get-ChildItem -Path $PSScriptRoot -Filter "*.ps1" -File |
    Where-Object { $_.Name -ne $self -and $_.Name -like "run-*" } |
    Sort-Object Name

if (-not $suites) {
    Write-Host "No test suites found in $PSScriptRoot."
    exit 0
}

$failed = @()
foreach ($suite in $suites) {
    Write-Host ""
    Write-Host "=== $($suite.Name) ==="
    $arguments = @("-NoProfile", "-ExecutionPolicy", "Bypass", "-File", $suite.FullName)
    if ($ToolsDir) { $arguments += @("-ToolsDir", $ToolsDir) }
    & powershell.exe @arguments
    if ($LASTEXITCODE -ne 0) {
        Write-Host "--- $($suite.Name) FAILED (exit $LASTEXITCODE)"
        $failed += $suite.Name
    }
}

Write-Host ""
if ($failed.Count -gt 0) {
    Write-Host ("Suites failed: " + ($failed -join ", "))
    exit 1
}
Write-Host ("All suites passed (" + $suites.Count + ").")
exit 0
