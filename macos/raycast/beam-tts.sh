#!/usr/bin/env bash
# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title Beam Speak (TTS)
# @raycast.mode compact

# Optional parameters:
# @raycast.icon 🗣️
# @raycast.packageName Sonos Beam
# @raycast.argument1 { "type": "text", "placeholder": "Announcement text" }

set -euo pipefail
BIN="${HOME}/.local/bin/sonos-beam"
[[ -x "$BIN" ]] || BIN="$(cd "$(dirname "$0")/../cli" && pwd)/sonos-beam"
"$BIN" tts "$1"
