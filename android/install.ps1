<#
.SYNOPSIS
    Build & install BeamPixel onto a connected Android device via ADB (Windows).
#>
$ErrorActionPreference = "Stop"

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

$gradle = Get-Command gradle -ErrorAction SilentlyContinue
if ($gradle) {
    $gradleExe = $gradle.Source
} elseif (Test-Path (Join-Path $ProjectDir "gradlew.bat")) {
    $gradleExe = Join-Path $ProjectDir "gradlew.bat"
} else {
    throw "gradle not found. Install Gradle or Android Studio."
}
Write-Host "==> Building BeamPixel APK ($GradleTask)..."
if ($GradleTask -eq "assembleDebug") {
    Write-Host "    Debug build: set BEAMPIXEL_KEYSTORE to build a signed release APK instead (see README)."
}
& $gradleExe -p $ProjectDir $GradleTask

$adbCmd = Get-Command adb -ErrorAction SilentlyContinue
$adb = if ($adbCmd) { $adbCmd.Source } else { $null }
if (-not $adb) {
    $wingetAdb = Get-ChildItem "$env:LOCALAPPDATA\Microsoft\WinGet\Packages\Google.PlatformTools*\platform-tools\adb.exe" -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($wingetAdb) { $adb = $wingetAdb.FullName }
}
if (-not $adb) { throw "adb.exe not found." }

$deviceLines = (& $adb devices | Select-Object -Skip 1) | Where-Object { $_ -match "\sdevice$" }
$target = ($deviceLines | Select-Object -First 1) -replace "\s+device$", ""
if (-not $target) {
    throw "No online ADB device found. Connect an Android device via USB or Wireless ADB first."
}

Write-Host "==> Installing BeamPixel onto $target..."
& $adb -s $target install -r $Apk
& $adb -s $target shell monkey -p us.thisness.beampixel -c android.intent.category.LAUNCHER 1 | Out-Null
Write-Host "Done! Tap 'Add Quick Settings Tile' or 'Pin Widget' inside the Beam app on Pixel."
