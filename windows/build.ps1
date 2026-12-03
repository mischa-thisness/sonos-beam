#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Build and publish BeamWin (.NET 10 WPF + WASAPI) in-place into windows/BeamWin/publish.
    Supports live hot-redeploy via publish_stage when -RestartTray is passed.
    Needs the .NET 10 SDK (pinned by global.json at the repo root).
.PARAMETER SelfContained
    Bundle the .NET runtime into the publish folder (about 150 MB larger) so the machine needs no
    separately installed .NET Desktop Runtime; the bundled runtime is only patched when you
    republish. Default: framework-dependent, which needs the .NET 10 Desktop Runtime (x64).
.NOTES
    -RestartTray stops the running tray app and starts the new build as a normal process at
    the caller's integrity level; run it from a regular (non-administrator) shell.
    BeamWin no longer uses the elevated "\BeamWin-Tray" scheduled task. If an older build
    registered one, delete it once from an administrator prompt:
        schtasks /Delete /TN "\BeamWin-Tray" /F
#>
param(
    [switch]$RestartTray,
    [switch]$SingleFile,
    [switch]$SelfContained
)

$ErrorActionPreference = 'Stop'
$projectDir = Join-Path $PSScriptRoot 'BeamWin'
$publishDir = Join-Path $projectDir 'publish'
$stageDir   = Join-Path $projectDir 'publish_stage'

$commonArgs = @('-c', 'Release', '-r', 'win-x64', '--self-contained', $(if ($SelfContained) { 'true' } else { 'false' }))
if ($SingleFile) {
    $commonArgs += @('-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true')
}
$commonArgs += @('-o', $stageDir)

Write-Host "==> Publishing BeamWin to $stageDir ..."
& dotnet publish (Join-Path $projectDir 'BeamWin.csproj') @commonArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

# BeamCli.exe: console front end next to BeamWin.exe, so shells wait for CLI commands and see their exit codes.
Write-Host "==> Publishing BeamCli to $stageDir ..."
& dotnet publish (Join-Path $PSScriptRoot 'BeamCli\BeamCli.csproj') @commonArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish (BeamCli) failed with exit code $LASTEXITCODE" }

if ($RestartTray) {
    Write-Host "==> Stopping BeamWin ..."
    Get-Process BeamWin -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 400
    if (Get-Process BeamWin -ErrorAction SilentlyContinue) {
        Remove-Item -Recurse -Force $stageDir -ErrorAction SilentlyContinue
        throw ('BeamWin is still running and could not be stopped from this shell. It was probably started ' +
               'elevated by the legacy \BeamWin-Tray task of an older build. From an administrator prompt run ' +
               '[schtasks /End /TN "\BeamWin-Tray"] and [schtasks /Delete /TN "\BeamWin-Tray" /F], then run this script again.')
    }
}

New-Item -ItemType Directory -Force -Path $publishDir | Out-Null
Copy-Item -Path (Join-Path $stageDir '*') -Destination $publishDir -Recurse -Force
Remove-Item -Recurse -Force $stageDir -ErrorAction SilentlyContinue

Write-Host "==> Published: $(Join-Path $publishDir 'BeamWin.exe') (console CLI: $(Join-Path $publishDir 'BeamCli.exe'))"

if ($RestartTray) {
    Write-Host "==> Restarting BeamWin (--tray) ..."
    Start-Process -FilePath (Join-Path $publishDir 'BeamWin.exe') -ArgumentList '--tray' -WorkingDirectory $publishDir
    Start-Sleep -Milliseconds 900
    Get-Process BeamWin -ErrorAction SilentlyContinue | Select-Object Name, Id, Path
}
