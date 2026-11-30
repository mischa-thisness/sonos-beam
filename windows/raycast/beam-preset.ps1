# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title Beam EQ Preset
# @raycast.mode compact

# Optional parameters:
# @raycast.icon 🎛️
# @raycast.packageName Sonos Beam
# @raycast.argument1 { "type": "dropdown", "placeholder": "Preset", "data": [{ "title": "Flat", "value": "flat" }, { "title": "Music", "value": "music" }, { "title": "Cinema", "value": "cinema" }, { "title": "Night", "value": "night" }, { "title": "Voice", "value": "voice" }] }

param([string]$Preset)
& "$env:USERPROFILE\Projects\sonos-beam\windows\BeamWin\publish\BeamWin.exe" --preset $Preset
