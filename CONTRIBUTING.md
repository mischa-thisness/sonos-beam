# Contributing to `sonos-beam`

Thank you for your interest in contributing to **Sonos Beam Control Suite, BeamLink & BeamPixel**!

## Development Setup

### Windows 11 (`windows/BeamWin`)
Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) on Windows 11 (x64). `global.json` pins SDK 10.0.100 or any later 10.0.x SDK, so older SDKs refuse to build:
```powershell
dotnet build windows\BeamWin\BeamWin.csproj -c Release
dotnet build windows\BeamCli\BeamCli.csproj -c Release   # console front end for the CLI
# Optional full single-file publish:
cd windows
.\build.ps1
```
NuGet packages are pinned by `windows/BeamWin/packages.lock.json` (exact versions and content hashes). A local restore updates it when you change a `PackageReference`; commit it in the same change, because CI restores in locked mode and fails on a stale lock file. Release builds are deterministic, embed the PDB in `BeamWin.dll` and map the project directory to `/_/`, so published binaries carry no local paths. `windows/BeamCli` (BeamCli.exe, no packages) is published next to BeamWin.exe by `build.ps1`; the tests in `tests/test_cli_shim.py` run it when `BEAMCLI_EXE` and `BEAMWIN_EXE` are set. CI uploads the win-x64 publish output as the `BeamWin-win-x64` artifact.

### macOS (`macos/BeamApp` & `macos/cli`)
Requires macOS 14+ (Apple Silicon), Xcode Command Line Tools (`swiftc`), and a supported Python 3 (3.11+; CI tests 3.11 and the latest 3.x):
```bash
cd macos/BeamApp
./build.sh
```
**Stable signing identity.** macOS ties the Microphone (BlackHole capture for Secondary), Accessibility (volume keys) and Local Network grants to the app's code signature. Without a certificate `build.sh` signs ad-hoc, the signature changes with every build, and macOS may ask again (or keep a stale denial) after each rebuild. To keep grants across rebuilds, create a self-signed certificate once: Keychain Access → Certificate Assistant → Create a Certificate…, name `Beam Local Signing`, identity type Self Signed Root, certificate type Code Signing. `build.sh` picks it up automatically; set `BEAM_SIGN_IDENTITY` to use another identity (for example a Developer ID). If Secondary shows `Microphone access is off for Beam`, allow Beam in System Settings → Privacy & Security → Microphone and choose Secondary again.

Older toolchains (macOS 14, or macOS 15 with pre-26 Command Line Tools) build the panel with the `NSVisualEffectView` vibrancy background; the macOS 26 Liquid Glass panel (`NSGlassEffectView`) is compiled in only with Xcode 26 / Swift 6.2 or newer. Wrap any other macOS 26-only API in `#if compiler(>=6.2)` as well as `#available`, since `#available` alone does not hide a symbol the SDK lacks.

### Android (`android/BeamPixel`)
Requires Android SDK (API 35), JDK 17+ and `adb`. Gradle comes from the committed wrapper (`android/BeamPixel/gradlew`, version and distribution SHA-256 pinned in `gradle/wrapper/gradle-wrapper.properties`), so no system Gradle is needed; update it with `./gradlew wrapper --gradle-version <v> --gradle-distribution-sha256-sum <sha256 from gradle.org/release-checksums>`, run twice so the new wrapper regenerates itself:
```bash
./android/install.sh
```

### Universal Python MCP Server (`mcp/sonos_beam_mcp.py`)
Requires a supported Python 3 (3.11+; CI tests 3.11 and the latest 3.x), with zero third-party `pip` packages:
```bash
python3 -m py_compile mcp/sonos_beam_mcp.py macos/cli/sonos-beam
python3 mcp/sonos_beam_mcp.py --self-test
```

## Feature Parity & Engineering Standards

- **macOS ↔ Windows ↔ Python Parity:** Keep config keys (`config/config.schema.json` is the single source of names, types and defaults; `config/config.example.json` mirrors it; every writer must preserve keys it does not know), the `BLNK` wire protocol (`docs/ARCHITECTURE.md`), MCP tool/resource/prompt schemas (10 tools, 4 resources, 4 prompts), REST endpoints (`/api/v1/*`), and safety guardrails aligned across `BeamAgentServer.swift`, `BeamAgentServer.cs`, and `mcp/sonos_beam_mcp.py`.
- **Zero-Cloud Architecture:** All Sonos UPnP, BeamLink UDP, Android audio, and AI agent traffic must remain strictly local or over your private network.
- **Zero-PII Hygiene:** Never commit personal hostnames, private Tailscale domains, LAN/Tailscale IPs, Sonos UDNs, device serial numbers, tokens, emails, or hardcoded user home directories. Use RFC 5737 / RFC 6598 documentation placeholders (`192.168.1.20`, `100.64.0.20`, `Studio-Mac`, `Desk-PC`) in examples and docs.

## Versioning & Releases

`VERSION` at the repository root is the only place to change the version (`MAJOR.MINOR.PATCH`). BeamWin and BeamCli read it in `windows/Directory.Build.props`, `macos/BeamApp/build.sh` stamps it into the installed `Info.plist`, and BeamPixel's Gradle build derives `versionName` and `versionCode` (`MAJOR * 10000 + MINOR * 100 + PATCH`) from it. The copies that cannot read the file at run time (`SERVER_VERSION` in `mcp/sonos_beam_mcp.py`, `VERSION` in `macos/cli/sonos-beam`, `CFBundleShortVersionString` in `macos/BeamApp/Info.plist` and the `(vX.Y.Z)` document headers) are checked by `tests/test_version_sync.py`, so update them in the same commit. Record user-visible changes under the top section of `CHANGELOG.md`; at release time give that section its date and tag the commit `vX.Y.Z`.

## Pull Request Checklist

1. Confirm `dotnet build windows/BeamWin/BeamWin.csproj -c Release` succeeds with 0 errors (when editing C#).
2. Confirm `macos/BeamApp/build.sh` succeeds on macOS 14+ (when editing Swift).
   `./build.sh --no-install` compiles without touching `/Applications` (set `BEAM_OUT` to choose the output path). CI compiles the Swift app, `measure_latency.swift` and `spdif_keepalive.c` on macOS 14, 15 and 26 runners, and runs the Android unit tests plus `assembleDebug` and the R8-minified `assembleRelease`; for Android changes run `android/BeamPixel/gradlew -p android/BeamPixel testDebugUnitTest assembleDebug` (`android\BeamPixel\gradlew.bat` on Windows) locally too.
3. Run `python3 -m py_compile mcp/sonos_beam_mcp.py macos/cli/sonos-beam`, `python3 mcp/sonos_beam_mcp.py --self-test` and `python3 -m unittest discover -s tests` (config tests; they use temporary paths via `SONOS_BEAM_CONFIG`, set `BEAMWIN_EXE` to include the built `BeamWin.exe`) and verify exit code `0`.
4. Confirm no personal hostnames, IPs, serials, UDNs, hardcoded user paths, or tokens appear in `git diff`.
5. Update `README.md`, `mcp/README.md`, `llms.txt`, `config/config.schema.json`, and `config/config.example.json` if adding tools, endpoints, or configuration fields.

The pull request template (`.github/pull_request_template.md`) repeats this checklist, and `.github/CODEOWNERS` routes reviews. When editing workflows under `.github/workflows/`, reference every action by its full commit SHA with the release as a comment (`uses: actions/checkout@<sha> # v4.4.0`), use fixed runner images (`ubuntu-24.04`, `windows-2025`, `macos-15`) rather than `*-latest`, and keep the top-level `permissions: contents: read` unless a job needs more, in which case grant it on that job only.
