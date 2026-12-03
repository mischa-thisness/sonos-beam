# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title Beam Volume
# @raycast.mode compact

# Optional parameters:
# @raycast.icon 🎚️
# @raycast.packageName Sonos Beam
# @raycast.argument1 { "type": "text", "placeholder": "0-100, +5, or -5" }

param([string]$Level)
# BeamWin.exe: $env:BEAMWIN_EXE, else PATH, else this repo's publish folder, else a per-user install.
$exe = @($env:BEAMWIN_EXE, (Get-Command BeamWin.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source,
    "$PSScriptRoot\..\BeamWin\publish\BeamWin.exe", "$env:LOCALAPPDATA\Programs\BeamWin\BeamWin.exe") |
    Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Leaf) } | Select-Object -First 1
if (-not $exe) { 'BeamWin.exe not found: set BEAMWIN_EXE to its full path or add its folder to PATH.'; exit 1 }
# Piping makes PowerShell wait for BeamWin (a GUI-subsystem exe) and set its exit code; 2>&1 keeps errors visible.
& $exe --vol $Level 2>&1 | ForEach-Object { "$_" }
exit $LASTEXITCODE
