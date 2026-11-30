#!/usr/bin/env bash
# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title Beam EQ Preset
# @raycast.mode compact

# Optional parameters:
# @raycast.icon 🎛️
# @raycast.packageName Sonos Beam
# @raycast.argument1 { "type": "dropdown", "placeholder": "Preset", "data": [{ "title": "Flat", "value": "flat" }, { "title": "Music", "value": "music" }, { "title": "Cinema", "value": "cinema" }, { "title": "Night", "value": "night" }, { "title": "Voice", "value": "voice" }] }

set -euo pipefail
BIN="${HOME}/.local/bin/sonos-beam"
[[ -x "$BIN" ]] || BIN="$(cd "$(dirname "$0")/../cli" && pwd)/sonos-beam"
"$BIN" preset "$1"
