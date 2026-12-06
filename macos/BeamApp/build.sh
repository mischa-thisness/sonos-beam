#!/usr/bin/env bash
set -euo pipefail

DIR="$(cd "$(dirname "$0")" && pwd)"
APP_BUNDLE="/Applications/Beam.app"
SDK_PATH="$(xcrun --show-sdk-path)"
OUT_BIN="${DIR}/Beam"

echo "==> 1. Compiling native arm64 Beam.app..."
swiftc -O -whole-module-optimization \
  -target arm64-apple-macosx14.0 \
  -sdk "$SDK_PATH" \
  -framework AppKit -framework SwiftUI -framework Combine -framework Foundation \
  -framework CoreAudio -framework AudioToolbox -framework UniformTypeIdentifiers \
  "${DIR}/BeamLinkEngine.swift" \
  "${DIR}/BeamPixelAudioEngine.swift" \
  "${DIR}/BeamAgentServer.swift" \
  "${DIR}/BeamTrayIconRenderer.swift" \
  "${DIR}/BeamApp.swift" \
  -o "$OUT_BIN"

echo "==> 2. Installing & signing ${APP_BUNDLE}..."
mkdir -p "${APP_BUNDLE}/Contents/MacOS"
chmod +x "$OUT_BIN"
mv -f "$OUT_BIN" "${APP_BUNDLE}/Contents/MacOS/Beam"
cp "${DIR}/Info.plist" "${APP_BUNDLE}/Contents/Info.plist"

SIGN_ID="${BEAM_SIGN_IDENTITY:-${CODESIGN_IDENTITY:-${SIGN_IDENTITY:-}}}"
if [ -z "$SIGN_ID" ]; then
  SIGN_ID="$(security find-identity -v -p codesigning 2>/dev/null | sed -n 's/^[[:space:]]*[0-9]*)[[:space:]]*\([0-9A-Fa-f]\{40\}\)[[:space:]]*"Apple Development:.*".*/\1/p' | head -n1 || true)"
fi
if [ -n "$SIGN_ID" ] && security find-identity -v -p codesigning 2>/dev/null | grep -qi "$SIGN_ID"; then
  codesign --force --deep --sign "$SIGN_ID" --identifier "us.thisness.beam" "$APP_BUNDLE"
else
  codesign --force --deep --sign - --identifier "us.thisness.beam" "$APP_BUNDLE"
fi
codesign --verify --deep --strict "$APP_BUNDLE"

# Restart cleanly AFTER signing so launchd KeepAlive never respawns a pre-copy/unsigned binary
if launchctl print "gui/$(id -u)/us.thisness.beam" >/dev/null 2>&1; then
  launchctl kickstart -k "gui/$(id -u)/us.thisness.beam"
else
  pkill -x Beam 2>/dev/null || true
fi
ls -lh "${APP_BUNDLE}/Contents/MacOS/Beam"
