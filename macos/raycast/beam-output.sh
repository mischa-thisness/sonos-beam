#!/usr/bin/env bash
# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title Beam Switch Output
# @raycast.mode compact

# Optional parameters:
# @raycast.icon 🎧
# @raycast.packageName Sonos Beam
# @raycast.argument1 { "type": "dropdown", "placeholder": "Output", "data": [{ "title": "Sonos Beam", "value": "beam" }, { "title": "Mac Speakers", "value": "speakers" }, { "title": "Headphones", "value": "headphones" }] }

set -euo pipefail
BIN="${HOME}/.local/bin/sonos-beam"
[[ -x "$BIN" ]] || BIN="$(cd "$(dirname "$0")/../cli" && pwd)/sonos-beam"
"$BIN" output "$1"
