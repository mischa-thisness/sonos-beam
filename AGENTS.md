# Sonos Beam Control Suite & BeamLink — Workspace Context

Read `README.md` and `docs/ARCHITECTURE.md` for architecture, protocol, and setup details.

## Quick Orientation
- **Public Repo (MIT):** `https://github.com/mischa-thisness/sonos-beam`
- **Components:**
  - **Windows (`windows/BeamWin/`):** `.NET 8` WPF + WASAPI tray app & CLI (`windows/build.ps1`, Raycast scripts in `windows/raycast/`).
  - **macOS (`macos/BeamApp/`, `macos/cli/`):** SwiftUI + CoreAudio menu bar app (`macos/BeamApp/build.sh`), Python CLI `macos/cli/sonos-beam`, optical keep-alive `macos/cli/spdif_keepalive.c`, optional Hammerspoon volume-key script (`macos/hammerspoon/sonos-beam-ctrl.lua`), LaunchAgent template (`macos/launchagents/us.thisness.beam.plist`), and Raycast scripts (`macos/raycast/`).
  - **Android (`android/BeamPixel/`):** Kotlin companion app (`us.thisness.beampixel`, Quick Settings Tile + 2×1 & 4×2 Home Screen Widgets; build/install via `android/install.sh` or `android/install.ps1`).
- **Configuration:** All user-specific IPs, Sonos UDN (`beam_rincon`), peer routes (`link_peer_ip` / `link_peer_ips`), and Android endpoints live strictly outside the repo in `~/.config/sonos-beam/config.json` (schema in `config/config.example.json`). Never commit personal IPs, serial numbers, Wi-Fi SSIDs, or tokens.
- **BeamLink v1 Protocol:** `UDP :18422` (192-frame 4 ms 48 kHz stereo `int16 LE` PCM, magic `BLNK`, `flags=0` peer PC / `flags=1` Android Direct UDP), `UDP :18423` (1 Hz JSON heartbeat/pong RTT multi-route probe + `set_mode` sync, peer-IP allowlisted), `HTTP :18420` (`/beamlink` telemetry + loopback/authorized `/pixel-audio/*` control).
