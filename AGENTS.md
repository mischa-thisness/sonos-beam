# Sonos Beam Control Suite & BeamLink — Workspace Context

Read `README.md` and `docs/ARCHITECTURE.md` for architecture, protocol, and setup details.

## Quick Orientation
- **Public Repo (MIT):** `https://github.com/mischa-thisness/sonos-beam`
- **Components:**
  - **Windows (`windows/BeamWin/`):** `.NET 10` WPF + WASAPI tray app, CLI, and embedded MCP/REST/SSE server (`windows/build.ps1`, Raycast scripts in `windows/raycast/`).
  - **macOS (`macos/BeamApp/`, `macos/cli/`):** SwiftUI + CoreAudio menu bar app with embedded MCP/REST/SSE (`macos/BeamApp/build.sh`), Python CLI `macos/cli/sonos-beam`, optical keep-alive `macos/cli/spdif_keepalive.c`, optional Hammerspoon volume-key script (`macos/hammerspoon/sonos-beam-ctrl.lua`), LaunchAgent template (`macos/launchagents/us.thisness.beam.plist`), and Raycast scripts (`macos/raycast/`).
  - **Android (`android/BeamPixel/`):** Kotlin companion app (`us.thisness.beampixel`, Quick Settings Tile + 2×1 & 4×2 Home Screen Widgets; build/install via `android/install.sh` or `android/install.ps1`).
  - **AI / MCP (`mcp/`, `skills/`, `llms.txt`):** Universal zero-dependency stdio MCP server (`mcp/sonos_beam_mcp.py`), portable skill (`skills/sonos-beam/SKILL.md`), and embedded Streamable HTTP MCP (`http://127.0.0.1:18420/mcp`), OpenAPI 3.1 (`/openapi.json`), and live SSE (`/api/v1/events`) in both desktop apps.
- **Configuration:** All user-specific IPs, Sonos UDN (`beam_rincon`), peer routes (`link_peer_ip` / `link_peer_ips`), Android endpoints, and agent guardrails (`agent_mcp_enabled`, `agent_max_volume`, `agent_max_local_volume`, `agent_remote_token`) live strictly outside the repo in `~/.config/sonos-beam/config.json` (schema in `config/config.schema.json`, defaults also in `config/config.example.json`; add a key to the schema, the example and every platform together, and run `python -m unittest discover -s tests`). Never commit personal IPs, serial numbers, Wi-Fi SSIDs, or tokens.
- **BeamLink v2 & Agent Protocol:** every BeamLink datagram is AES-256-GCM sealed under the shared `link_key` (24-byte header, version `2`; layout in `docs/ARCHITECTURE.md`, change C#, Swift and Kotlin together), `UDP :18422` (192-frame 4 ms 48 kHz stereo `int16 LE` PCM, magic `BLNK`, `flags=0` peer PC / `flags=1` Android Direct UDP), `UDP :18423` (magic `BLNC`, 1 Hz JSON heartbeat/pong RTT multi-route probe + `set_mode` sync, peer-IP allowlisted), `HTTP :18420` (`/mcp` Streamable HTTP MCP, `/api/v1/*` REST + SSE, `/openapi.json`, `/.well-known/agent.json`, `/beamlink`, `/pixel-audio/*`).
