<#
.SYNOPSIS
    Build & install BeamPixel onto a connected Android device via ADB (Windows).
.PARAMETER Serial
    adb serial of the target device (as shown by 'adb devices'; defaults to ANDROID_SERIAL).
    Without it the APK goes only to a single USB-attached device; with several devices online, or
    only a network (Wireless ADB) device, name the target with -Serial.
#>
param(
    [Alias("s")]
    [string]$Serial = $env:ANDROID_SERIAL
)
$ErrorActionPreference = "Stop"
# Native commands (gradlew, adb) do not throw on failure; every call below checks $LASTEXITCODE so a
# failed build never installs a stale APK.

$ProjectDir = Join-Path $PSScriptRoot "BeamPixel"
# With BEAMPIXEL_KEYSTORE set (see app\build.gradle.kts) the signed, non-debuggable release APK is
# built; otherwise the debug APK, whose settings any host with adb access can read via run-as.
if ($env:BEAMPIXEL_KEYSTORE) {
    $GradleTask = "assembleRelease"
    $Apk = Join-Path $ProjectDir "app\build\outputs\apk\release\app-release.apk"
} else {
    $GradleTask = "assembleDebug"
    $Apk = Join-Path $ProjectDir "app\build\outputs\apk\debug\app-debug.apk"
}

# Always the committed Gradle wrapper (version and distribution checksum pinned in
# BeamPixel\gradle\wrapper\gradle-wrapper.properties), never whatever gradle is on PATH.
$gradleExe = Join-Path $ProjectDir "gradlew.bat"
if (-not (Test-Path $gradleExe)) { throw "Gradle wrapper not found: $gradleExe" }
Write-Host "==> Building BeamPixel APK ($GradleTask)..."
if ($GradleTask -eq "assembleDebug") {
    Write-Host "    Debug build: set BEAMPIXEL_KEYSTORE to build a signed release APK instead (see README)."
}
if (Test-Path $Apk) { Remove-Item $Apk -Force }
& $gradleExe -p $ProjectDir $GradleTask
if ($LASTEXITCODE -ne 0) { throw "Gradle $GradleTask failed (exit code $LASTEXITCODE); nothing was installed." }
if (-not (Test-Path $Apk)) { throw "Gradle finished but $Apk was not produced." }

$adbCmd = Get-Command adb -ErrorAction SilentlyContinue
$adb = if ($adbCmd) { $adbCmd.Source } else { $null }
if (-not $adb) {
    $wingetAdb = Get-ChildItem "$env:LOCALAPPDATA\Microsoft\WinGet\Packages\Google.PlatformTools*\platform-tools\adb.exe" -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($wingetAdb) { $adb = $wingetAdb.FullName }
}
if (-not $adb) { throw "adb.exe not found." }

$devicesOut = & $adb devices
if ($LASTEXITCODE -ne 0) { throw "'adb devices' failed (exit code $LASTEXITCODE)." }
$online = @(($devicesOut | Select-Object -Skip 1) | Where-Object { $_ -match "\sdevice$" } | ForEach-Object { ($_ -replace "\s+device$", "").Trim() })
if ($Serial) {
    if ($online -notcontains $Serial) {
        throw "Device '$Serial' is not online (see 'adb devices')."
    }
    $target = $Serial
} elseif ($online.Count -eq 0) {
    throw "No online ADB device found. Connect an Android device via USB or Wireless ADB first."
} elseif ($online.Count -gt 1) {
    throw "Several devices are online; choose one with -Serial: $($online -join ', ')"
} elseif ($online[0] -match ":" -or $online[0] -match "\._adb") {
    throw "The only online device, $($online[0]), is a network connection; confirm it with -Serial $($online[0])"
} else {
    $target = $online[0]
}

Write-Host "==> Installing BeamPixel onto $target..."
& $adb -s $target install -r $Apk
if ($LASTEXITCODE -ne 0) { throw "adb install failed (exit code $LASTEXITCODE)." }
# Launching the app is a convenience; a failure here does not undo the install.
& $adb -s $target shell monkey -p us.thisness.beampixel -c android.intent.category.LAUNCHER 1 | Out-Null
if ($LASTEXITCODE -ne 0) { Write-Warning "Installed, but launching BeamPixel failed; open it on the phone." }
Write-Host "Done! Tap 'Add Quick Settings Tile' or 'Pin Widget' inside the Beam app on Pixel."
