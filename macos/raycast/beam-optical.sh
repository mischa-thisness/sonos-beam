#!/usr/bin/env bash
# Required parameters:
# @raycast.schemaVersion 1
# @raycast.title Beam Optical TV Input
# @raycast.mode compact

# Optional parameters:
# @raycast.icon 📺
# @raycast.packageName Sonos Beam

set -euo pipefail
BIN="${HOME}/.local/bin/sonos-beam"
[[ -x "$BIN" ]] || BIN="$(cd "$(dirname "$0")/../cli" && pwd)/sonos-beam"
"$BIN" tv
