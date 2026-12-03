#!/usr/bin/env bash
# Usage: ./build.sh               compile, install to /Applications/Beam.app and ad-hoc sign
#        ./build.sh --no-install  compile only (CI); output path from $BEAM_OUT (default ./Beam)
set -euo pipefail

INSTALL=1
case "${1:-}" in
  "") ;;
  --no-install) INSTALL=0 ;;
  *) echo "Usage: $0 [--no-install]" >&2; exit 2 ;;
esac

DIR="$(cd "$(dirname "$0")" && pwd)"
APP_BUNDLE="/Applications/Beam.app"
SDK_PATH="$(xcrun --show-sdk-path)"
OUT_BIN="${BEAM_OUT:-${DIR}/Beam}"

echo "==> 1. Compiling native arm64 Beam.app..."
swiftc -O -whole-module-optimization \
  -target arm64-apple-macosx14.0 \
  -sdk "$SDK_PATH" \
  -framework AppKit -framework SwiftUI -framework Combine -framework Foundation \
  -framework CoreAudio -framework AudioToolbox -framework UniformTypeIdentifiers -framework Network \
  -framework UserNotifications -framework ServiceManagement \
  "${DIR}/BeamConfigStore.swift" \
  "${DIR}/SonosDiscovery.swift" \
  "${DIR}/OpticalKeepAlive.swift" \
  "${DIR}/BeamLinkEngine.swift" \
  "${DIR}/BeamPixelAudioEngine.swift" \
  "${DIR}/BeamAgentServer.swift" \
  "${DIR}/BeamTrayIconRenderer.swift" \
  "${DIR}/VolumeKeyTap.swift" \
  "${DIR}/BeamApp.swift" \
  -o "$OUT_BIN"

if [[ "$INSTALL" -eq 0 ]]; then
  echo "==> Compiled ${OUT_BIN} (install skipped)."
  exit 0
fi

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
