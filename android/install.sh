#!/usr/bin/env bash
# Build & install BeamPixel onto a connected Android device via ADB (macOS / Linux)
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
PROJECT_DIR="${SCRIPT_DIR}/BeamPixel"

# With BEAMPIXEL_KEYSTORE set (see app/build.gradle.kts) the signed, non-debuggable release APK is
# built; otherwise the debug APK, whose settings any host with adb access can read via run-as.
if [[ -n "${BEAMPIXEL_KEYSTORE:-}" ]]; then
    GRADLE_TASK=assembleRelease
    APK="${PROJECT_DIR}/app/build/outputs/apk/release/app-release.apk"
else
    GRADLE_TASK=assembleDebug
    APK="${PROJECT_DIR}/app/build/outputs/apk/debug/app-debug.apk"
fi

if command -v gradle >/dev/null 2>&1; then
    GRADLE_CMD=(gradle)
elif [[ -x "${PROJECT_DIR}/gradlew" ]]; then
    GRADLE_CMD=("${PROJECT_DIR}/gradlew")
else
    echo "Error: gradle not found. Install via 'brew install gradle' or Android Studio." >&2
    exit 1
fi

echo "==> Building BeamPixel APK (${GRADLE_TASK})..."
if [[ "$GRADLE_TASK" == assembleDebug ]]; then
    echo "    Debug build: set BEAMPIXEL_KEYSTORE to build a signed release APK instead (see README)."
fi
"${GRADLE_CMD[@]}" -p "${PROJECT_DIR}" "$GRADLE_TASK"

ADB_BIN="$(command -v adb || echo /opt/homebrew/bin/adb)"
if [[ ! -x "$ADB_BIN" ]]; then
    echo "Error: adb not found. Install android-platform-tools." >&2
    exit 1
fi

SERIAL="$("$ADB_BIN" devices | awk 'NR>1 && $2=="device"{print $1; exit}')"
if [[ -z "$SERIAL" ]]; then
    echo "Error: No online ADB device found. Connect an Android device via USB or Wireless ADB first." >&2
    exit 1
fi

echo "==> Installing BeamPixel onto ${SERIAL}..."
"$ADB_BIN" -s "$SERIAL" install -r "$APK"
"$ADB_BIN" -s "$SERIAL" shell monkey -p us.thisness.beampixel -c android.intent.category.LAUNCHER 1 >/dev/null 2>&1 || true
echo "Done! Tap 'Add Quick Settings Tile' or 'Pin Widget' inside the Beam app on Pixel."
