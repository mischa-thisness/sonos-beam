# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title Beam EQ Preset
# @raycast.mode compact

# Optional parameters:
# @raycast.icon 🎛️
# @raycast.packageName Sonos Beam
# @raycast.argument1 { "type": "dropdown", "placeholder": "Preset", "data": [{ "title": "Flat", "value": "flat" }, { "title": "Music", "value": "music" }, { "title": "Cinema", "value": "cinema" }, { "title": "Night", "value": "night" }, { "title": "Voice", "value": "voice" }] }

param([string]$Preset)
# BeamWin.exe: $env:BEAMWIN_EXE, else PATH, else this repo's publish folder, else a per-user install.
$exe = @($env:BEAMWIN_EXE, (Get-Command BeamWin.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source,
    "$PSScriptRoot\..\BeamWin\publish\BeamWin.exe", "$env:LOCALAPPDATA\Programs\BeamWin\BeamWin.exe") |
    Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Leaf) } | Select-Object -First 1
if (-not $exe) { 'BeamWin.exe not found: set BEAMWIN_EXE to its full path or add its folder to PATH.'; exit 1 }
# Piping makes PowerShell wait for BeamWin (a GUI-subsystem exe) and set its exit code; 2>&1 keeps errors visible.
& $exe --preset $Preset 2>&1 | ForEach-Object { "$_" }
exit $LASTEXITCODE
