# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title Beam Speak (TTS)
# @raycast.mode compact

# Optional parameters:
# @raycast.icon 🗣️
# @raycast.packageName Sonos Beam
# @raycast.argument1 { "type": "text", "placeholder": "Announcement text" }

param([string]$Message)
& "$env:USERPROFILE\Projects\sonos-beam\windows\BeamWin\publish\BeamWin.exe" --tts $Message
