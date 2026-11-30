#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Build and publish BeamWin (.NET 8 WPF + WASAPI) in-place into windows/BeamWin/publish.
    Supports live hot-redeploy via publish_stage when -RestartTray is passed.
#>
param(
    [switch]$RestartTray,
    [switch]$SingleFile
)

$ErrorActionPreference = 'Stop'
$projectDir = Join-Path $PSScriptRoot 'BeamWin'
$publishDir = Join-Path $projectDir 'publish'
$stageDir   = Join-Path $projectDir 'publish_stage'

$pubArgs = @('publish', (Join-Path $projectDir 'BeamWin.csproj'), '-c', 'Release', '-r', 'win-x64', '--self-contained', 'false')
if ($SingleFile) {
    $pubArgs += @('-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true')
}
$pubArgs += @('-o', $stageDir)

Write-Host "==> Publishing BeamWin to $stageDir ..."
& dotnet @pubArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

if ($RestartTray) {
    Write-Host "==> Stopping \BeamWin-Tray ..."
    schtasks /End /TN "\BeamWin-Tray" 2>$null | Out-Null
    Get-Process BeamWin -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 400
}

New-Item -ItemType Directory -Force -Path $publishDir | Out-Null
Copy-Item -Path (Join-Path $stageDir '*') -Destination $publishDir -Recurse -Force
Remove-Item -Recurse -Force $stageDir -ErrorAction SilentlyContinue

Write-Host "==> Published: $(Join-Path $publishDir 'BeamWin.exe')"

if ($RestartTray) {
    Write-Host "==> Restarting \BeamWin-Tray ..."
    schtasks /Run /TN "\BeamWin-Tray" | Out-Null
    Start-Sleep -Milliseconds 900
    Get-Process BeamWin -ErrorAction SilentlyContinue | Select-Object Name, Id, Path
}
