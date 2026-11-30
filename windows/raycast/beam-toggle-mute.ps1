# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title Beam Toggle Mute
# @raycast.mode compact

# Optional parameters:
# @raycast.icon 🔇
# @raycast.packageName Sonos Beam

& "$env:USERPROFILE\Projects\sonos-beam\windows\BeamWin\publish\BeamWin.exe" --mute toggle
