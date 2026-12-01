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
  -framework CoreAudio -framework AudioToolbox -framework UniformTypeIdentifiers -framework Network \
  "${DIR}/BeamConfigStore.swift" \
  "${DIR}/BeamLinkEngine.swift" \
  "${DIR}/BeamPixelAudioEngine.swift" \
  "${DIR}/BeamAgentServer.swift" \
  "${DIR}/BeamTrayIconRenderer.swift" \
  "${DIR}/BeamApp.swift" \
  -o "$OUT_BIN"

echo "==> 2. Installing & signing ${APP_BUNDLE}..."
pkill -x Beam 2>/dev/null || true
sleep 0.3
mkdir -p "${APP_BUNDLE}/Contents/MacOS"
cp "$OUT_BIN" "${APP_BUNDLE}/Contents/MacOS/Beam"
cp "${DIR}/Info.plist" "${APP_BUNDLE}/Contents/Info.plist"
chmod +x "${APP_BUNDLE}/Contents/MacOS/Beam"
rm -f "$OUT_BIN"

codesign --force --deep --sign - --identifier "us.thisness.beam" "$APP_BUNDLE"
ls -lh "${APP_BUNDLE}/Contents/MacOS/Beam"
