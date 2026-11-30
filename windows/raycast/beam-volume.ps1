# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title Beam Volume
# @raycast.mode compact

# Optional parameters:
# @raycast.icon 🎚️
# @raycast.packageName Sonos Beam
# @raycast.argument1 { "type": "text", "placeholder": "0-100, +5, or -5" }

param([string]$Level)
& "$env:USERPROFILE\Projects\sonos-beam\windows\BeamWin\publish\BeamWin.exe" --vol $Level
