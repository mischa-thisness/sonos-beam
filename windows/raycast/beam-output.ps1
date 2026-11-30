# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title Beam Switch Output
# @raycast.mode compact

# Optional parameters:
# @raycast.icon 🎧
# @raycast.packageName Sonos Beam
# @raycast.argument1 { "type": "dropdown", "placeholder": "Output", "data": [{ "title": "Sonos Beam", "value": "beam" }, { "title": "PC Speakers", "value": "speakers" }, { "title": "Headphones", "value": "headphones" }] }

param([string]$Target)
& "$env:USERPROFILE\Projects\sonos-beam\windows\BeamWin\publish\BeamWin.exe" --output $Target
