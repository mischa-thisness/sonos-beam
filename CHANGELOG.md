# Changelog

All notable changes to **Sonos Beam** (`Beam.app` / `BeamWin` / `BeamLink` / `BeamPixel`) are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Fixed
- **BeamLink `autoreleasepool` Memory Leak (`BeamLinkEngine.swift`):** Wrapped `audioRecvLoop()`, `ctrlRecvLoop()`, and `heartbeatLoop()` iterations in `autoreleasepool { ... }` so `JSONSerialization` `NSConcreteData` / `_NSJSONWriter.tempBuffer` objects drain immediately instead of accumulating ~`55 MB/hr` (`+1.3 GB/day`) in undrained background-thread autorelease pools.
- **BeamLink Client AUHAL Churn (`BeamLinkEngine.swift`):** Paused existing `inAU` (`AudioOutputUnitStop`) with a `150 ms` CoreAudio settle window before probing `DeviceIsRunningSomewhere`, reusing the existing AudioUnit in 512-frame standby with exponential probe backoff (`30s → 60s → 120s`) instead of disposing and reallocating `AUHAL` every 15 seconds (eliminates ~`24 min/day` `coreaudiod`/`BlackHole2ch` churn).
- **Stable macOS Code Signing (`macos/BeamApp/build.sh`):** Auto-detect the active non-revoked Apple Development signing identity (`TeamIdentifier=Z56T4XGCNY`) and honor `CODESIGN_IDENTITY` / `SIGN_IDENTITY` / `BEAM_SIGN_IDENTITY` with `--verify --deep --strict` so local rebuilds preserve macOS TCC grants.

## [v1.5.1] — 2026-12-04

### Highlights
- **CI & Repo Hygiene:** Upgraded CI to Node 24-compatible Actions (`@v7`/`@v6`) with concurrency/timeouts, and added Dependabot & Issue/PR templates.

### Fixed & Hardened
- **Display-Timeout & BeamLink Client Sleep Guard (`239b5a4`):** Prevented Sonos Beam from being auto-muted on display timeout or from a connected BeamLink client.
- **Auto-Optical, Keep-Alive, SOAP & WASAPI Recovery (`67e7eeb`):** Added automatic optical SPDIF input recovery, persistent self-healing audio keep-alive, null-safe UPnP/SOAP polling, and Windows WASAPI fault recovery.
- **2.5GbE LAN Route Labeling (`81ca2fc`):** Labeled dedicated local 2.5GbE subnet routes accurately in `BeamLinkEngine`.

### Changed
- **Documentation & Showcase Refresh (`8f0c1a9`, `a3ef424`, `9a9126c`):** Updated `README.md` for optical/WASAPI recovery and sleep guards, recaptured the `BeamWin` showcase screenshot, and added Sovereign Studio hero art, schematics, and an evergreen hero banner.

## [v1.5.0] — 2026-11-29

### Added
- **Embedded AI-Native MCP, REST, OpenAPI 3.1 & SSE Server (`7e2f907`, `919f9b0`, `fb61120`, `6c61de4`):** Added native Streamable HTTP MCP, REST API v1, OpenAPI 3.1, SSE events, 10 tools / 4 resources / 4 prompts, `agent_max_volume` safety ceiling, browser CSRF defense, `SECURITY.md`, `CONTRIBUTING.md`, GitHub Actions CI, and AI agent skill (`skills/sonos-beam/SKILL.md`).
- **Headphone Auto-Routing & Pixel Audio Guard (`e02a343`):** Added automatic headphone routing, `/pixel-audio/beam` route guard, and clean BeamLink client-exit handling.

## [v1.4.0] — 2026-11-29

### Added
- **Initial MIT Public Release (`62d6ba3`):** Local-only UPnP/SOAP (`:1400`) Sonos Beam Gen 2 control suite spanning macOS (`Beam.app`), Windows 11 (`BeamWin`), ultra-low-latency UDP audio bridge (`BeamLink`), and Android companion (`BeamPixel`).
