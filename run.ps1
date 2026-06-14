#requires -Version 5.1
<#
.SYNOPSIS
    Build and launch the Liquid Glass Spotlight overlay.

.DESCRIPTION
    Stops any running instance, builds Spotlight.Shell (x64), finds the freshest
    LiquidSpotlight.exe (robust to TargetFramework path changes), and runs it.

.EXAMPLE
    ./run.ps1              # Debug build, then run
    ./run.ps1 -Release     # Release build, then run
    ./run.ps1 -NoBuild     # skip the build, just run the last binary
#>
[CmdletBinding()]
param(
    [switch]$Release,
    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

$config = if ($Release) { 'Release' } else { 'Debug' }
$proj   = Join-Path $root 'src\Spotlight.Shell\Spotlight.Shell.csproj'

# Stop any running instance so the build can overwrite the locked exe.
$running = Get-Process LiquidSpotlight -ErrorAction SilentlyContinue
if ($running) {
    Write-Host 'Stopping running LiquidSpotlight instance...' -ForegroundColor Yellow
    $running | Stop-Process -Force
    Start-Sleep -Milliseconds 300
}

if (-not $NoBuild) {
    Write-Host "Building Spotlight.Shell ($config, x64)..." -ForegroundColor Cyan
    dotnet build $proj -c $config -p:Platform=x64
    if ($LASTEXITCODE -ne 0) { throw "Build failed (exit $LASTEXITCODE)." }
}

# Locate the freshest exe under the chosen config (TFM folder may change, e.g. 22621).
$binRoot = Join-Path $root "src\Spotlight.Shell\bin\x64\$config"
$exe = Get-ChildItem $binRoot -Recurse -Filter 'LiquidSpotlight.exe' -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $exe) { throw "LiquidSpotlight.exe not found under '$binRoot'. Build first (drop -NoBuild)." }

Write-Host "Launching $($exe.FullName)" -ForegroundColor Green
& $exe.FullName
