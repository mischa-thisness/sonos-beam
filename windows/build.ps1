#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Build and publish BeamWin (.NET 8 WPF + WASAPI) in-place into windows/BeamWin/publish.
    Supports race-free, rollback-safe live hot-redeploy via publish_stage when -RestartTray is passed.
#>
param(
    [switch]$RestartTray,
    [switch]$SingleFile
)

$ErrorActionPreference = 'Stop'
$projectDir = Join-Path $PSScriptRoot 'BeamWin'
$publishDir = Join-Path $projectDir 'publish'
$stageDir   = Join-Path $projectDir 'publish_stage'
$backupDir  = Join-Path $projectDir 'publish_bak'
$taskName   = '\BeamWin-Tray'
$procName   = 'BeamWin'

function Invoke-SchtasksSafe {
    param([string[]]$Arguments)
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $out = & schtasks.exe @Arguments 2>&1
        $rc = $LASTEXITCODE
        return [PSCustomObject]@{ ExitCode = $rc; Output = (($out | Out-String).Trim()) }
    }
    finally {
        $ErrorActionPreference = $prevEap
    }
}

# Clean any leftover staging directory so removed build artifacts never linger
if (Test-Path $stageDir) {
    Remove-Item -Recurse -Force $stageDir -ErrorAction SilentlyContinue
}

$pubArgs = @('publish', (Join-Path $projectDir 'BeamWin.csproj'), '-c', 'Release', '-r', 'win-x64', '--self-contained', 'false')
if ($SingleFile) {
    $pubArgs += @('-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true')
}
$pubArgs += @('-o', $stageDir)

Write-Host "==> Publishing BeamWin to $stageDir ..."
& dotnet @pubArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

$stagedExe = Join-Path $stageDir 'BeamWin.exe'
if (-not (Test-Path $stagedExe)) {
    throw "Staged executable missing: $stagedExe"
}

$stoppedForSwap = $false
try {
    if ($RestartTray) {
        $stoppedForSwap = $true
        Write-Host "==> Stopping $taskName ..."
        # schtasks /End works even from a non-elevated token against an elevated user task,
        # but terminates asynchronously (~1s WM_CLOSE grace period), so we must poll until exited.
        $null = Invoke-SchtasksSafe -Arguments @('/End', '/TN', $taskName)
        Get-Process -Name $procName -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

        $deadline = [DateTime]::UtcNow.AddSeconds(10)
        $retriedEnd = $false
        while (Get-Process -Name $procName -ErrorAction SilentlyContinue) {
            if (-not $retriedEnd -and ([DateTime]::UtcNow.AddSeconds(6) -gt $deadline)) {
                $null = Invoke-SchtasksSafe -Arguments @('/End', '/TN', $taskName)
                Get-Process -Name $procName -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
                $retriedEnd = $true
            }
            if ([DateTime]::UtcNow -ge $deadline) {
                throw "$procName did not exit within 10s; aborting swap to preserve live binary."
            }
            Start-Sleep -Milliseconds 100
        }
        # Give Windows kernel section/file handles a brief settle window after process exit
        Start-Sleep -Milliseconds 200
    }

    New-Item -ItemType Directory -Force -Path $publishDir | Out-Null

    $hasBackup = $false
    if (Test-Path (Join-Path $publishDir 'BeamWin.exe')) {
        if (Test-Path $backupDir) {
            Remove-Item -Recurse -Force $backupDir -ErrorAction SilentlyContinue
        }
        Copy-Item -Path $publishDir -Destination $backupDir -Recurse -Force -ErrorAction SilentlyContinue
        $hasBackup = Test-Path (Join-Path $backupDir 'BeamWin.exe')
    }

    $copied = $false
    $lastErr = $null
    for ($attempt = 1; $attempt -le 10; $attempt++) {
        try {
            Copy-Item -Path (Join-Path $stageDir '*') -Destination $publishDir -Recurse -Force
            $copied = $true
            break
        }
        catch {
            $lastErr = $_
            if ($attempt -lt 10) {
                Start-Sleep -Milliseconds 250
            }
        }
    }

    if (-not $copied) {
        if ($hasBackup) {
            Write-Warning "Swap failed ($($lastErr.Exception.Message)) - rolling back previous publish/ build."
            try {
                Copy-Item -Path (Join-Path $backupDir '*') -Destination $publishDir -Recurse -Force -ErrorAction Stop
            }
            catch {
                Write-Warning "Rollback warning: $($_.Exception.Message)"
            }
        }
        throw $lastErr
    }

    Write-Host "==> Published: $(Join-Path $publishDir 'BeamWin.exe')"
}
finally {
    if (Test-Path $stageDir) {
        Remove-Item -Recurse -Force $stageDir -ErrorAction SilentlyContinue
    }
    if (Test-Path $backupDir) {
        Remove-Item -Recurse -Force $backupDir -ErrorAction SilentlyContinue
    }

    if ($RestartTray -and $stoppedForSwap) {
        $liveExe = Join-Path $publishDir 'BeamWin.exe'
        Write-Host "==> Restarting $taskName ..."
        $runRes = Invoke-SchtasksSafe -Arguments @('/Run', '/TN', $taskName)
        if ($runRes.ExitCode -ne 0 -and (Test-Path $liveExe)) {
            Write-Warning "schtasks /Run $taskName failed ($($runRes.Output)) - launching $liveExe directly."
            Start-Process -FilePath $liveExe -ArgumentList '--tray' -WindowStyle Hidden
        }
        $upDeadline = [DateTime]::UtcNow.AddSeconds(5)
        while (-not (Get-Process -Name $procName -ErrorAction SilentlyContinue)) {
            if ([DateTime]::UtcNow -ge $upDeadline) { break }
            Start-Sleep -Milliseconds 150
        }
        Get-Process -Name $procName -ErrorAction SilentlyContinue | Select-Object Name, Id, Path
    }
}
