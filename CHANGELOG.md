# Changelog

All notable changes to **Sonos Beam** (`Beam.app` / `BeamWin` / `BeamLink` / `BeamPixel`) are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Changed
- **Unified WARP v1.0.0 Sound Pillar & Pixel BeamPixel Cross-Links (`README.md`, `2026-12-16`):** Documented unified audio integration in [**WARP v1.0.0**](https://github.com/mischa-thisness/warp) (`Sound` pillar: UPnP `:1400`, `4 ms` `BLNK :18422`, PipeWire sink, CoreAudio `AudioGuard`) alongside the consolidated Android `BeamPixel` module in [**`mischa-thisness/pixel`**](https://github.com/mischa-thisness/pixel/tree/main/android/BeamPixel) `v2.0.0`.

## [v1.5.3] — 2026-12-16

### Security
- **Localhost DNS-Rebinding Guard (`467636e`, `windows/BeamWin/Services/LocalLosslessStreamServer.cs`):** Enforced strict `Host` header allowlist validation (`127.0.0.1`, `localhost`, `::1` on loopback; IP literals / `*.ts.net` on authenticated remote peers) and duplicate-`Host` header rejection (`403 invalid_host_header`) across all embedded Agent/MCP, `/beamlink`, and `/pixel-audio` control routes while preserving LAN Sonos audio streaming.

### Changed
- **OLED × Google Neon Visual Rebrand & Technical Copy Polish (`README.md`, `docs/assets/`, `llms.txt`, `SECURITY.md`, `mcp/README.md`, `skills/`):** Regenerated hero banner, GitHub social preview, luminous vector icon, architecture blueprint, and showcase frames in true `#000000` OLED Neon styling, and refined repo descriptions, badges, and docs to focus on concrete engineering specifications and technical differentiators.
- **Documentation & MCP Metadata Parity (`README.md`, `SECURITY.md`, `mcp/README.md`, `llms.txt`, `AGENTS.md`, `mcp/sonos_beam_mcp.py`):** Documented the `BeamWin` `Host` header DNS-rebinding allowlist alongside `Origin:` CSRF rejection, updated `AGENTS.md` with 24-bit Cubic Hermite BeamLink, WASAPI/AUHAL fixes, and stable Apple Dev signing, and synced `llms.txt`, `mcp/README.md`, and `mcp/sonos_beam_mcp.py` to `v1.5.3`.

## [v1.5.2] — 2026-12-05

### Added
- **Lossless 48 kHz / 24-Bit BeamLink Wire Mode (`flags = 2`):** Automatically negotiates true 24-bit `int24 LE` stereo PCM (`1168 B` UDP packets, zero fragmentation over LAN and Tailscale) via `"pcm24": true` in `:18423` heartbeats/pongs, matching USB SPDIF optical bit depth end-to-end with backwards-compatible TPDF-dithered 16-bit fallback (`flags = 0`).
- **Packet-Loss & Wire Telemetry (`packets_lost`, `wire_bits`):** Added monotonic `seq` gap tracking and stale/reordered duplicate rejection on both desktop receivers, exposed in `/beamlink` JSON telemetry.

### Fixed
- **Windows Hot-Redeploy Race & Rollback Safety (`windows/build.ps1`):** Fixed a race condition where non-elevated `-RestartTray` runs (e.g., from background updaters) called asynchronous `schtasks /End /TN "\BeamWin-Tray"` (~1.0s shutdown) and only slept `400 ms`, hitting a `BeamWin.dll` file-lock `IOException` and exiting before restarting `\BeamWin-Tray`. `build.ps1` now polls up to 10s until `BeamWin` exits, retries transient copy locks with automatic rollback from `publish_bak/`, cleans staging artifacts, and guarantees `\BeamWin-Tray` restart in a `finally` block.
- **BeamLink Crackling & Micro-Dropouts on Windows Host (`BeamLinkEngine.cs`, `BeamLinkEngine.swift`):** Fixed `AdaptiveAudioRingBuffer` priming and drift-servo math to regulate **post-pull headroom** (`avail - pullQuantum`) instead of pre-pull fill; previously, a 10 ms (480-frame) Windows WASAPI shared-mode pull immediately drained a 10 ms pre-pull buffer to `0 ms`, causing constant ~2–3 underruns/sec.
- **Audio Fidelity & DSP Transparency (`BeamLinkEngine.cs`, `BeamLinkEngine.swift`):** Upgraded fractional drift resampling from 2-point linear interpolation (which caused treble rolloff and imaging distortion whenever fractional phase persisted) to 4-point Cubic Hermite (Catmull-Rom) interpolation with tighter ±600 ppm crystal tracking and a callback-size-invariant 500 ms EMA; raised the soft-clip knee from `0.90` (`-0.9 dBFS`) to bit-transparent `0.98` (`-0.17 dBFS`).
- **Windows Real-Time Audio Scheduling (`App.xaml.cs`, `BeamLinkEngine.cs`):** Auto-elevated `BeamWin` out of Task Scheduler's `BelowNormal` priority to `AboveNormal`, added MMCSS `"Pro Audio"` registration (`avrt.dll`) on the WASAPI render thread, enabled `timeBeginPeriod(1)` during active Host playback, and moved UDP RX/control loops onto dedicated `Highest`/`AboveNormal` threads with 512 KB socket receive buffers.
- **macOS BlackHole 192-Frame Enforcement & Atomic Rebuild (`BeamLinkEngine.swift`, `macos/BeamApp/build.sh`):** Added active `frameCount > 192` self-healing enforcement on BlackHole 2ch capture, moved control/RTT recv loop from `.utility` to `.userInitiated` QoS, and updated `build.sh` to atomically move, sign, verify, and `launchctl kickstart -k` so `launchd` never respawns a pre-copy binary.
- **BeamLink `autoreleasepool` Memory Leak (`BeamLinkEngine.swift`):** Wrapped `audioRecvLoop()`, `ctrlRecvLoop()`, and `heartbeatLoop()` iterations in `autoreleasepool { ... }` so `JSONSerialization` `NSConcreteData` / `_NSJSONWriter.tempBuffer` objects drain immediately instead of accumulating ~`55 MB/hr` (`+1.3 GB/day`) in undrained background-thread autorelease pools.
- **BeamLink Client AUHAL Churn (`BeamLinkEngine.swift`):** Paused existing `inAU` (`AudioOutputUnitStop`) with a `150 ms` CoreAudio settle window before probing `DeviceIsRunningSomewhere`, reusing the existing AudioUnit in 512-frame standby with exponential probe backoff (`30s → 60s → 120s`) instead of disposing and reallocating `AUHAL` every 15 seconds (eliminates ~`24 min/day` `coreaudiod`/`BlackHole2ch` churn).
- **Stable macOS Code Signing (`macos/BeamApp/build.sh`):** Auto-detect the active non-revoked Apple Development signing identity and honor `CODESIGN_IDENTITY` / `SIGN_IDENTITY` / `BEAM_SIGN_IDENTITY` with `--verify --deep --strict` so local rebuilds preserve macOS TCC grants.

## [v1.5.1] — 2026-12-04

### Highlights
- **CI & Repo Hygiene:** Upgraded CI to Node 24-compatible Actions (`@v7`/`@v6`) with concurrency/timeouts, and added Dependabot & Issue/PR templates.

### Fixed & Hardened
- **Display-Timeout & BeamLink Client Sleep Guard (`239b5a4`):** Prevented Sonos Beam from being auto-muted on display timeout or from a connected BeamLink client.
- **Auto-Optical, Keep-Alive, SOAP & WASAPI Recovery (`67e7eeb`):** Added automatic optical SPDIF input recovery, persistent self-healing audio keep-alive, null-safe UPnP/SOAP polling, and Windows WASAPI fault recovery.
- **2.5GbE LAN Route Labeling (`81ca2fc`):** Labeled dedicated local 2.5GbE subnet routes accurately in `BeamLinkEngine`.

### Changed
- **Documentation & Showcase Refresh (`8f0c1a9`, `a3ef424`, `9a9126c`):** Updated `README.md` for optical/WASAPI recovery and sleep guards, recaptured the `BeamWin` showcase screenshot, and added refreshed hero art, schematics, and an evergreen hero banner.

## [v1.5.0] — 2026-11-29

### Added
- **Embedded AI-Native MCP, REST, OpenAPI 3.1 & SSE Server (`7e2f907`, `919f9b0`, `fb61120`, `6c61de4`):** Added native Streamable HTTP MCP, REST API v1, OpenAPI 3.1, SSE events, 10 tools / 4 resources / 4 prompts, `agent_max_volume` safety ceiling, browser CSRF defense, `SECURITY.md`, `CONTRIBUTING.md`, GitHub Actions CI, and AI agent skill (`skills/sonos-beam/SKILL.md`).
- **Headphone Auto-Routing & Pixel Audio Guard (`e02a343`):** Added automatic headphone routing, `/pixel-audio/beam` route guard, and clean BeamLink client-exit handling.

## [v1.4.0] — 2026-11-29

### Added
- **Initial MIT Public Release (`62d6ba3`):** Local-only UPnP/SOAP (`:1400`) Sonos Beam Gen 2 control suite spanning macOS (`Beam.app`), Windows 11 (`BeamWin`), ultra-low-latency UDP audio bridge (`BeamLink`), and Android companion (`BeamPixel`).
