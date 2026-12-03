#!/usr/bin/env bash
# Usage: ./build.sh               compile, install to /Applications/Beam.app and sign (stable identity
#                                 from $BEAM_SIGN_IDENTITY or "Beam Local Signing", else ad-hoc)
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
# Single version source for every component (see CHANGELOG.md).
BEAM_VERSION="$(tr -d '[:space:]' < "${DIR}/../../VERSION")"
if [[ ! "$BEAM_VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
  echo "VERSION must be MAJOR.MINOR.PATCH, got '${BEAM_VERSION}'" >&2
  exit 1
fi

echo "==> 1. Compiling native arm64 Beam.app ${BEAM_VERSION}..."
swiftc -O -whole-module-optimization \
  -target arm64-apple-macosx14.0 \
  -sdk "$SDK_PATH" \
  -framework AppKit -framework SwiftUI -framework Combine -framework Foundation \
  -framework CoreAudio -framework AudioToolbox -framework UniformTypeIdentifiers -framework Network \
  -framework UserNotifications -framework ServiceManagement -framework AVFoundation \
  "${DIR}/BeamConfigStore.swift" \
  "${DIR}/SonosDiscovery.swift" \
  "${DIR}/DeviceRoles.swift" \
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
# SIGTERM is a graceful quit: Beam.app turns it into NSApp.terminate, which restores the output it
# switched to BlackHole while Secondary. Wait for that before replacing the binary; force only on a hang.
if pkill -TERM -x Beam 2>/dev/null; then
  for _ in $(seq 1 50); do
    pgrep -x Beam >/dev/null || break
    sleep 0.1
  done
  pkill -KILL -x Beam 2>/dev/null || true
fi
sleep 0.3
mkdir -p "${APP_BUNDLE}/Contents/MacOS"
cp "$OUT_BIN" "${APP_BUNDLE}/Contents/MacOS/Beam"
cp "${DIR}/Info.plist" "${APP_BUNDLE}/Contents/Info.plist"
plutil -replace CFBundleShortVersionString -string "$BEAM_VERSION" "${APP_BUNDLE}/Contents/Info.plist"
chmod +x "${APP_BUNDLE}/Contents/MacOS/Beam"
# The stdio MCP server travels with the app, so "Copy MCP Config" (stdio) can name an absolute path
# that does not depend on where the repository was cloned. Copied before signing.
mkdir -p "${APP_BUNDLE}/Contents/Resources/mcp"
cp "${DIR}/../../mcp/sonos_beam_mcp.py" "${APP_BUNDLE}/Contents/Resources/mcp/sonos_beam_mcp.py"
rm -f "$OUT_BIN"

# macOS keys Microphone, Accessibility and Local Network grants to the code signature. An ad-hoc
# signature changes with every build, so those grants are lost (or silently stop applying) after a
# rebuild. Sign with a stable identity when one is available: $BEAM_SIGN_IDENTITY (a Developer ID or
# any code-signing certificate name / SHA-1), else a keychain certificate named "Beam Local Signing".
SIGN_IDENTITY="${BEAM_SIGN_IDENTITY:-}"
if [[ -z "$SIGN_IDENTITY" ]]; then
  # No -v: a self-signed certificate is not "valid" (untrusted root) but codesign can still use it.
  IDENTITIES="$(security find-identity -p codesigning 2>/dev/null || true)"
  if [[ "$IDENTITIES" == *'"Beam Local Signing"'* ]]; then
    SIGN_IDENTITY="Beam Local Signing"
  fi
fi
if [[ -n "$SIGN_IDENTITY" ]]; then
  echo "==> Signing with \"${SIGN_IDENTITY}\" (permission grants survive rebuilds)"
  codesign --force --deep --sign "$SIGN_IDENTITY" --identifier "us.thisness.beam" "$APP_BUNDLE"
else
  echo "==> Ad-hoc signing. macOS may ask again for Microphone / Accessibility / Local Network access"
  echo "    after each rebuild; see CONTRIBUTING.md (stable signing identity) to avoid that."
  codesign --force --deep --sign - --identifier "us.thisness.beam" "$APP_BUNDLE"
fi
ls -lh "${APP_BUNDLE}/Contents/MacOS/Beam"
