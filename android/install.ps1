<#
.SYNOPSIS
    Build & install BeamPixel onto a connected Android device via ADB (Windows).
#>
$ErrorActionPreference = "Stop"

$ProjectDir = Join-Path $PSScriptRoot "BeamPixel"
$Apk = Join-Path $ProjectDir "app\build\outputs\apk\debug\app-debug.apk"

$gradle = Get-Command gradle -ErrorAction SilentlyContinue
if ($gradle) {
    Write-Host "==> Building BeamPixel APK..."
    & $gradle.Source -p $ProjectDir assembleDebug
} elseif (Test-Path (Join-Path $ProjectDir "gradlew.bat")) {
    Write-Host "==> Building BeamPixel APK..."
    & (Join-Path $ProjectDir "gradlew.bat") -p $ProjectDir assembleDebug
} else {
    throw "gradle not found. Install Gradle or Android Studio."
}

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
