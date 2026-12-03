#!/usr/bin/env bash
# Build & install BeamPixel onto a connected Android device via ADB (macOS / Linux)
#
#   ./android/install.sh [-s SERIAL]
#
# Without -s (or ANDROID_SERIAL) the APK goes only to a single USB-attached device; with several
# devices online, or only a network (Wireless ADB) device, name the target with -s.
set -euo pipefail

usage() {
    echo "Usage: $0 [-s SERIAL]   (SERIAL as shown by 'adb devices'; ANDROID_SERIAL works too)"
}

SERIAL="${ANDROID_SERIAL:-}"
while [[ $# -gt 0 ]]; do
    case "$1" in
        -s|--serial)
            if [[ $# -lt 2 || -z "$2" ]]; then usage >&2; exit 2; fi
            SERIAL="$2"
            shift 2
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            echo "Error: unknown argument: $1" >&2
            usage >&2
            exit 2
            ;;
    esac
done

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

# Always the committed Gradle wrapper (version and distribution checksum pinned in
# BeamPixel/gradle/wrapper/gradle-wrapper.properties), never whatever gradle is on PATH.
GRADLE_WRAPPER="${PROJECT_DIR}/gradlew"
if [[ ! -f "$GRADLE_WRAPPER" ]]; then
    echo "Error: Gradle wrapper not found: ${GRADLE_WRAPPER}" >&2
    exit 1
fi

echo "==> Building BeamPixel APK (${GRADLE_TASK})..."
if [[ "$GRADLE_TASK" == assembleDebug ]]; then
    echo "    Debug build: set BEAMPIXEL_KEYSTORE to build a signed release APK instead (see README)."
fi
rm -f "$APK"
sh "$GRADLE_WRAPPER" -p "${PROJECT_DIR}" "$GRADLE_TASK"
if [[ ! -f "$APK" ]]; then
    echo "Error: Gradle finished but ${APK} was not produced." >&2
    exit 1
fi

ADB_BIN="$(command -v adb || echo /opt/homebrew/bin/adb)"
if [[ ! -x "$ADB_BIN" ]]; then
    echo "Error: adb not found. Install android-platform-tools." >&2
    exit 1
fi

ONLINE=()
while IFS= read -r dev; do
    [[ -n "$dev" ]] && ONLINE+=("$dev")
done < <("$ADB_BIN" devices | awk 'NR>1 && $2=="device"{print $1}')

if [[ -n "$SERIAL" ]]; then
    FOUND=0
    for dev in ${ONLINE[@]+"${ONLINE[@]}"}; do
        if [[ "$dev" == "$SERIAL" ]]; then FOUND=1; fi
    done
    if [[ "$FOUND" -ne 1 ]]; then
        echo "Error: device '${SERIAL}' is not online (see 'adb devices')." >&2
        exit 1
    fi
elif [[ ${#ONLINE[@]} -eq 0 ]]; then
    echo "Error: No online ADB device found. Connect an Android device via USB or Wireless ADB first." >&2
    exit 1
elif [[ ${#ONLINE[@]} -gt 1 ]]; then
    echo "Error: several devices are online; choose one with -s SERIAL:" >&2
    printf '    %s\n' "${ONLINE[@]}" >&2
    exit 1
elif [[ "${ONLINE[0]}" == *:* || "${ONLINE[0]}" == *._adb* ]]; then
    echo "Error: the only online device, ${ONLINE[0]}, is a network connection; confirm it with -s ${ONLINE[0]}" >&2
    exit 1
else
    SERIAL="${ONLINE[0]}"
fi

echo "==> Installing BeamPixel onto ${SERIAL}..."
"$ADB_BIN" -s "$SERIAL" install -r "$APK"
"$ADB_BIN" -s "$SERIAL" shell monkey -p us.thisness.beampixel -c android.intent.category.LAUNCHER 1 >/dev/null 2>&1 || true
echo "Done! Tap 'Add Quick Settings Tile' or 'Pin Widget' inside the Beam app on Pixel."
