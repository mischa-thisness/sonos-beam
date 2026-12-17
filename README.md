<!-- oled-neon:hero:start -->
<p align="center">
  <img src="docs/assets/hero-banner.png" alt="Sonos Beam — 24-Bit Audio DSP & UPnP Suite" width="100%" />
</p>
<!-- oled-neon:hero:end -->

# Sonos Beam Control Suite, BeamLink & BeamPixel

[![Release](https://img.shields.io/github/v/release/mischa-thisness/sonos-beam?style=flat-square)](https://github.com/mischa-thisness/sonos-beam/releases)
[![CI](https://github.com/mischa-thisness/sonos-beam/actions/workflows/ci.yml/badge.svg)](https://github.com/mischa-thisness/sonos-beam/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg?style=flat-square)](LICENSE)
[![Platforms](https://img.shields.io/badge/Platforms-macOS%20%7C%20Windows%2011%20%7C%20Android-222222?style=flat-square)](#quick-start)
[![MCP](https://img.shields.io/badge/MCP-Streamable%20HTTP%20%26%20Stdio-6E56CF?style=flat-square)](#ai-agent--mcp-integration)
[![Audio DSP](https://img.shields.io/badge/BeamLink-4ms_24--Bit_Cubic_Hermite_DSP-FF7A00?style=flat-square)](#highlights)

Native Swift/WPF/Kotlin Sonos Beam Gen 2 control center, 4ms 24-bit symmetrical dual-PC live audio bridge (**BeamLink**), native Android Quick Settings / Widget controller (**BeamPixel**), and **native embedded MCP / REST / OpenAPI / SSE AI-agent server** for **Sonos Beam (Gen 2)** (and compatible Sonos soundbars) across **macOS**, **Windows 11**, and **Android**.

[Highlights](#highlights) · [AI Agent & MCP](#ai-agent--mcp-integration) · [Quick Start](#quick-start) · [Configuration](#configuration-configsonos-beamconfigjson) · [Security Model](#security-model) · [Repository Layout](#repository-layout) · [Documentation](#documentation) · [Changelog](CHANGELOG.md)

> **Standalone or Unified:** Use this repository for the dedicated `Beam.app` / `BeamWin.exe` audio suite, or use [**WARP v1.0.0**](https://github.com/mischa-thisness/warp) (`Sound` pillar: Sonos UPnP `:1400`, 4 ms `BLNK` `:18422`, PipeWire virtual sink, and CoreAudio `AudioGuard`) alongside the consolidated Android `BeamPixel` source in [**`mischa-thisness/pixel`**](https://github.com/mischa-thisness/pixel/tree/main/android/BeamPixel).

Licensed under the [MIT License](LICENSE).

---

<!-- oled-neon:showcase:start -->
## Visual Showcase

<p align="center">
  <img src="docs/assets/showcase-desktop.png" alt="Sonos Beam Visual Showcase" width="100%" />
</p>
<!-- oled-neon:showcase:end -->

---

## Highlights

- **AI-Native / Full MCP Controllability (Zero Dependencies):**
  - **Embedded Streamable HTTP MCP (`http://127.0.0.1:18420/mcp`):** Built directly into both `Beam.app` (Swift) and `BeamWin.exe` (C#) — connect Claude Code, Cursor, Antigravity, Codex, VS Code, Windsurf, or OpenAI Agents with zero Python/Node install.
  - **Universal Stdio MCP:** Zero-dependency Python 3 stdlib server (`mcp/sonos_beam_mcp.py`, macOS/Windows/Linux, with standalone Sonos UPnP fallback when the GUI app is closed) + native zero-Python `BeamWin.exe --mcp` on Windows.
  - **10 Intent-Shaped Tools + 4 Live Resources + 4 Prompts:** Full control over Sonos Beam, OS audio routing, BeamLink dual-PC mixing, Android audio, non-destructive Chime/TTS announcements, and 1-call macros (`cinema`, `music`, `late_night`, `focus_headphones`, `meeting_mute`, `stealth_hardware`, `tv_reset`).
  - **Local REST API v1 + OpenAPI 3.1 + Live SSE Events:** `/api/v1/*`, `/openapi.json`, `/.well-known/agent.json`, and `/api/v1/events` real-time SSE stream, plus repo-root [llms.txt](llms.txt) and portable [skills/sonos-beam/SKILL.md](skills/sonos-beam/SKILL.md).
  - **Built-In Safety Guardrails:** Configurable **Max Agent Volume** ceiling (`agent_max_volume`, default `50%`), loopback-only default with browser `Origin:` CSRF blocking and `BeamWin` `Host:` header DNS-rebinding allowlist enforcement, optional remote Bearer token, and 1-click **AI Agent / MCP** toggle + **Copy MCP Config** right in the **Hardware** tab.

- **Direct LAN UPnP/SOAP Control (macOS `Beam.app` + Windows `BeamWin`):**
  - Direct local LAN UPnP/SOAP on port `1400` with automatic SSDP + subnet auto-discovery on first launch — no Sonos cloud account or official app required.
  - 1:1 4-tab dark Control Center (`DSP & EQ`, `Link`, `Push`, `Hardware`) and synchronized dynamic menu bar / system tray icons across macOS and Windows.
  - Context-aware volume slider & global volume-key / rotary-knob hook (controls Sonos Beam when USB SPDIF / BeamLink is active, and yields natively when Headphones or PC Speakers are selected).
  - Full DSP/EQ control: 5 presets (`Flat`, `Music`, `Cinema`, `Night`, `Voice`), `Bass` / `Treble` / `Height` (`-10..+10`), `Dialog Sync` (`0..5`), `Loudness`, `Night Sound`, `Speech Enhancement`, hardware toggles (Status LED, Touch Button Lock, IR Repeater, IR LED Feedback, TV Autoplay, Sleep Timer), **auto-optical recovery & persistent self-healing keep-alive**, null-safe SOAP polling + WASAPI fault recovery, and opt-in host-only suspend mute (`auto_mute_on_sleep: false` default — never auto-mutes on display timeout or from a BeamLink client).
  - Built-in `:18420` lossless HTTP `206` stream pusher (FLAC/WAV/ALAC/AIFF/MP3/OGG drag-and-drop), harmonic **Chime**, native **TTS**, and automatic return to Optical TV when playback finishes.
- **Symmetrical Dual-PC Audio Bridge (`BeamLink`):**
  - Stream live lossless **`48 kHz / 24-bit` stereo PCM** (`flags = 2`, `1168 B` UDP packets — auto-negotiated with backwards-compatible TPDF-dithered 16-bit fallback) in `4 ms` packets (`UDP :18422` audio + `UDP :18423` control/RTT) between a Mac and a Windows PC so audio from **both computers + Android plays concurrently** through Sonos Beam — or follows your active **Headphones** (`Follow Selected` vs `Pin Beam`).
  - **Studio-Grade DSP & Real-Time Scheduling:** Post-pull headroom drift servo (`avail - pullQuantum`), 4-point **Cubic Hermite (Catmull-Rom)** fractional crystal-drift resampling (±600 ppm), bit-transparent `-0.17 dBFS` (`0.98`) soft-clip knee, Windows **MMCSS `"Pro Audio"`** + `AboveNormal` priority scheduling, zero-leak macOS `autoreleasepool` loops with low-churn AUHAL standby, and live `packets_lost` / `wire_bits` telemetry on `/beamlink`.
  - **Auto + Manual Primary/Secondary Roles:** Automatically designates whichever computer holds the USB SPDIF optical adapter as **Primary (Host)** and the peer as **Secondary (Client)**, with 1-click **Swap Roles** synced over UDP and lazy 0%-CPU idle standby on both OSes.
  - **Multi-Route Lowest-RTT Selection & Peer Allowlist:** Probes all configured peer IPs (`Direct Ethernet` > `2.5GbE / LAN Wi-Fi` including `10.42.x` Roomlab subnets > `Tailscale`) at 1 Hz and picks the lowest-RTT route automatically (~5–8 ms RTT over Wi-Fi; ~0.2 ms over Direct Ethernet), rejecting packets from non-allowlisted IPs.
  - **Silent Secondary Capture:** Uses `BlackHole 2ch` (with active 192-frame enforcement) on macOS and `VB-Cable` (`CABLE Input`) on Windows with unity-volume enforcement and a custom 4 ms `LowLatencyLoopbackCapture` (`timeBeginPeriod(1)`).
- **Native Android Companion (`android/BeamPixel`) & Desktop Raw-PCM Mixer:**
  - **1-Tap Quick Settings Tile** + **2×1 Toggle Pill Widget** + **4×2 Full Control Widget** + dark companion app.
  - **Host Bridge Mode (All Apps, Zero Popups):** Triggers desktop `Beam.app` / `BeamWin` over `:18420` to pull raw `48 kHz` stereo PCM via `scrcpy-server` over USB or Wireless ADB.
  - **Direct BeamLink UDP Mode (No ADB Required):** Captures audio on-device via `MediaProjection` + `AudioPlaybackCapture` and streams `4 ms` `BLNK` (`flags=1`) packets directly to `UDP :18422`.
  - **Direct Sonos LAN Control:** Control Sonos volume, mute, Optical TV, EQ presets, Night Sound, Speech, and Loudness directly from Android even when both computers are asleep.
- **Full CLI & Raycast Parity:** Identical CLI capabilities (`sonos-beam` on macOS, `BeamWin.exe` on Windows) and matching 11-script Raycast packs (`macos/raycast/` and `windows/raycast/`).

---

## AI Agent & MCP Integration

Whenever `Beam.app` or `BeamWin.exe` is running, your Sonos Beam, desktop audio routing, BeamLink bridge, and Android audio mixer are immediately controllable by any AI agent over **Streamable HTTP MCP**, **stdio MCP**, or **REST + SSE**.

### 1-Step MCP Connection

**Option A — Embedded Streamable HTTP MCP (Recommended · Zero Dependencies):**
Works with Antigravity, Cursor, Claude Code, Codex, Windsurf, and OpenAI Agents (or click **Copy MCP Config** in the **Hardware** tab):
```json
{
  "mcpServers": {
    "sonos-beam": {
      "url": "http://127.0.0.1:18420/mcp"
    }
  }
}
```
For **VS Code** (`.vscode/mcp.json`), use `"servers": { "sonos-beam": { "type": "http", "url": "http://127.0.0.1:18420/mcp" } }`.

**Option B — Stdio MCP (Claude Desktop / Offline Fallback / Zero-Python Windows):**
- **Cross-platform Python 3 stdlib** (proxies live `:18420/mcp`, falls back to direct Sonos UPnP if the desktop app is closed):
  ```json
  { "mcpServers": { "sonos-beam": { "command": "python3", "args": ["/path/to/sonos-beam/mcp/sonos_beam_mcp.py"] } } }
  ```
- **Windows native (zero Python):**
  ```json
  { "mcpServers": { "sonos-beam": { "command": "C:\\path\\to\\BeamWin.exe", "args": ["--mcp"] } } }
  ```
- **CLI Config Generators:** Run `sonos-beam mcp-config [http|claude|cursor|antigravity|codex|vscode|stdio]` (macOS) or `BeamWin.exe --mcp-config [http|claude|stdio|vscode|python]` (Windows).

### MCP Tools, Resources & Prompts

| Tool | Read-Only | Controls |
|---|---|---|
| `beam_status` | Yes | Unified live snapshot: Sonos + OS outputs + BeamLink + Android + safety caps |
| `beam_discover` | No | SSDP + LAN Sonos speaker discovery or manual `set_ip` pin |
| `beam_volume` | No | Context-aware (`active` / `beam` / `local`) get/set/step/ramp/mute (enforces `agent_max_volume`) |
| `beam_eq_and_dsp` | No | Presets (`flat`, `music`, `cinema`, `night`, `voice`) or batch Bass/Treble/Height/Dialog/Loudness/Night/Speech |
| `beam_audio_route` | No | Switch desktop output (`beam` / `headphones` / `speakers` / name), Optical TV, keep-alive, ungroup |
| `beam_link` | No | Dual-PC BeamLink roles (`auto` / `host` / `client` / `off`), `swap`, `follow` / `spdif`, `pull_to_headphones`, gain/buffer |
| `beam_android_audio` | No | Android/Pixel 48 kHz raw-PCM mixer (`start` / `beam` / `stop` / `toggle` / gain / mute / buffer / dup) |
| `beam_announce` | No | Harmonic `chime`, native `tts` speech announcements, or lossless `push_file` (auto-returns to Optical TV) |
| `beam_hardware` | No | Status LED, touch button lock, IR repeater/LED, TV autoplay, sleep timer, room rename, sleep auto-mute, volume keys |
| `beam_scene` | No | 1-call macros: `cinema`, `music`, `late_night`, `focus_headphones`, `meeting_mute`, `stealth_hardware`, `tv_reset` |

- **4 Live Resources (`resources/read`):** `beam://status`, `beam://devices`, `beam://link`, `beam://config` *(secret tokens automatically redacted)*.
- **4 Built-In Prompts (`prompts/get`):** `movie-night`, `late-night-listening`, `diagnose-audio`, `announce`.

### What Your AI Agent Can Do (Example Prompts)

- **Diagnose live audio & dual-PC latency (Read):** *"Check why Beam sounds quiet right now — inspect Sonos volume, Optical TV signal, BeamLink RTT, and which desktop audio output is active."* → calls `beam_status` and `beam://link`.
- **Switch scenes in one call (Write):** *"Switch to late-night listening: turn on Night Sound and Speech Enhancement, lower bass, dim the status LED, and ramp volume to 18%."* → calls `beam_scene(scene="late_night")` and `beam_volume(action="ramp", ...)` while enforcing `agent_max_volume`.
- **Re-route dual-PC + phone audio (Write):** *"Swap BeamLink so the Mac is Primary, route both computers + my Android phone through my headphones, and mute the speaker."* → calls `beam_link(action="swap")`, `beam_audio_route(target="headphones")`, and `beam_android_audio(action="start")`.
- **Non-destructive spoken alert (Write):** *"Play a gentle chime on Sonos Beam and announce that the build finished, then return to Optical TV automatically."* → calls `beam_announce(action="chime")` + `beam_announce(action="tts", ...)`.
- **Safety-bounded volume check (Guardrail):** *"Turn Sonos Beam up to 80%."* → automatically clamped/blocked by `agent_max_volume` (default `50%`) unless explicitly overridden with `force: true`.

### Local REST API v1, OpenAPI 3.1 & Real-Time SSE

All tools are also exposed as standard JSON HTTP endpoints on `http://127.0.0.1:18420`:
- **Discovery & Live Stream:** `GET /.well-known/agent.json`, `GET /openapi.json` (OpenAPI 3.1.0), `GET /api/v1/status`, `GET /api/v1/devices`, `GET /api/v1/config`, `GET /api/v1/events` (`text/event-stream` SSE).
- **Control (`POST`):** `/api/v1/sonos/volume`, `/api/v1/sonos/dsp`, `/api/v1/sonos/discover`, `/api/v1/sonos/hardware`, `/api/v1/audio/route`, `/api/v1/link`, `/api/v1/android`, `/api/v1/announce`, `/api/v1/scene`.

```bash
# Inspect unified state
curl -s http://127.0.0.1:18420/api/v1/status

# Trigger a 1-call late-night scene
curl -s -X POST http://127.0.0.1:18420/api/v1/scene \
  -H "Content-Type: application/json" \
  -d '{"scene":"late_night"}'

# Subscribe to real-time state updates (SSE)
curl -N http://127.0.0.1:18420/api/v1/events
```

See [mcp/README.md](mcp/README.md) for full schemas, remote Bearer token auth, and self-test instructions (`python3 mcp/sonos_beam_mcp.py --self-test`).

---

<!-- oled-neon:arch:start -->
## Architecture & Signal Flow

<p align="center">
  <img src="docs/assets/architecture.png" alt="Sonos Beam Architecture & Signal Flow" width="100%" />
</p>
<!-- oled-neon:arch:end -->

---

## Repository Layout

```text
sonos-beam/
├── macos/
│   ├── BeamApp/                  # Beam.app (SwiftUI + CoreAudio + BeamLink + Android Audio + MCP)
│   ├── cli/                      # sonos-beam CLI, spdif_keepalive.c, measure_latency.swift
│   ├── hammerspoon/              # Optional rotary-knob & volume-key controller (Lua)
│   ├── raycast/                  # macOS Raycast Script Commands (beam-*.sh)
│   └── launchagents/             # us.thisness.beam.plist LaunchAgent template
├── windows/
│   ├── BeamWin/                  # .NET 8 WPF + WASAPI tray app, CLI & embedded MCP
│   ├── raycast/                  # Windows Raycast Script Commands (beam-*.ps1)
│   └── build.ps1                 # Single-command publish & optional tray restart
├── android/
│   ├── BeamPixel/                # Native Kotlin Android app (QS Tile, 2x1 & 4x2 Widgets, Direct UDP + UPnP)
│   ├── install.sh                # macOS/Linux ADB build & install helper
│   └── install.ps1               # Windows ADB build & install helper
├── mcp/
│   ├── sonos_beam_mcp.py         # Universal zero-dependency Python 3 stdlib stdio MCP server
│   └── README.md                 # MCP client configs (Claude, Cursor, Antigravity, Codex, VS Code)
├── skills/
│   └── sonos-beam/SKILL.md       # Portable cross-agent skill definition
├── config/
│   └── config.example.json       # Shared ~/.config/sonos-beam/config.json schema
├── docs/
│   └── ARCHITECTURE.md           # Wire protocol v1, MCP/REST/SSE spec & benchmarks
├── .github/workflows/ci.yml      # CI: Python MCP self-test, Zero-PII audit & Windows .NET 8 build
├── llms.txt                      # Machine-readable AI discovery index
├── AGENTS.md                     # Developer / coding-agent quick context
├── SECURITY.md                   # Security architecture & vulnerability disclosure policy
├── CONTRIBUTING.md               # Contribution & parity checklist
└── LICENSE                       # MIT License
```

---

## Quick Start

### 1. Prerequisites

| Platform | Required | Optional (for extra features) |
|---|---|---|
| **macOS** | macOS 14+ (Apple Silicon), Xcode Command Line Tools (`swiftc`), Python 3 | `BlackHole 2ch` (silent BeamLink Client send), `SwitchAudioSource` (`brew install switchaudio-osx`), `Hammerspoon` (global volume-key hook), `adb` + `scrcpy` (Android Host Bridge), Raycast |
| **Windows 11** | Windows 11 (x64), [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) (or .NET 8 SDK to build from source) | [VB-Cable](https://vb-audio.com/Cable/) (silent BeamLink Client send), Android Platform-Tools (`adb`) + `scrcpy` (Android Host Bridge), Raycast |
| **Android** | Android 10+ (API 29+), Gradle + Android SDK (API 35) + `adb` | Wireless Debugging enabled for zero-cable Host Bridge |

*(For ultra-low-latency desktop optical audio into Sonos Beam Gen 2, connect a `48 kHz / 24-bit` USB-to-TOSLINK optical adapter — e.g. USB SPDIF Adapter — into Sonos Beam's included Optical-to-HDMI adapter.)*

### 2. Build & Run (or Download Prebuilt Releases)

#### macOS
Download the latest macOS arm64 zip (`Beam-*-macos-arm64.zip`) from [GitHub Releases](https://github.com/mischa-thisness/sonos-beam/releases) (drag `Beam.app` to `/Applications`), or build from source:
```bash
git clone https://github.com/mischa-thisness/sonos-beam.git
cd sonos-beam

# Install CLI helper (used for SSDP discovery and terminal/Raycast control)
mkdir -p ~/.local/bin
cp macos/cli/sonos-beam ~/.local/bin/sonos-beam
chmod +x ~/.local/bin/sonos-beam

# Optional: compile native optical keep-alive helper
cc -O2 macos/cli/spdif_keepalive.c -framework CoreAudio -framework AudioToolbox -framework CoreFoundation -o ~/.local/bin/sonos-spdif-keepalive

# Build & install /Applications/Beam.app
cd macos/BeamApp
./build.sh
open /Applications/Beam.app
```
To launch automatically at login, copy `macos/launchagents/us.thisness.beam.plist` to `~/Library/LaunchAgents/` and run:
```bash
launchctl bootstrap gui/$(id -u) ~/Library/LaunchAgents/us.thisness.beam.plist
```

#### Windows 11
Download the latest Windows x64 zip (`BeamWin-*-win-x64.zip`) from [GitHub Releases](https://github.com/mischa-thisness/sonos-beam/releases), extract it, and run `BeamWin.exe --tray` — or build from source:
```powershell
git clone https://github.com/mischa-thisness/sonos-beam.git
cd sonos-beam\windows
.\build.ps1
.\BeamWin\publish\BeamWin.exe --tray
```
Toggle **Start with Windows** in the **Hardware** tab to install an automatic startup entry (or elevated `\BeamWin-Tray` task when run as Administrator).

*(If using BeamLink or Android Direct UDP across machines on Windows, allow `UDP 18422`, `UDP 18423`, and `TCP 18420` inbound for `BeamWin.exe` in Windows Defender Firewall on your Private network.)*

#### Android (`BeamPixel`)
```bash
# macOS / Linux (with Android device connected via USB or Wireless ADB)
./android/install.sh
```
```powershell
# Windows (with Android device connected via USB or Wireless ADB)
.\android\install.ps1
```
Open **Beam** on your phone, tap **⚙ Settings** to enter your Sonos Beam IP and desktop host IP(s), then tap **Add Quick Settings Tile**, **Pin 2×1 Toggle**, or **Pin 4×2 Controls**.

---

## Configuration (`~/.config/sonos-beam/config.json`)

Both `Beam.app` and `BeamWin` share the exact same config schema at `~/.config/sonos-beam/config.json` (see [config/config.example.json](config/config.example.json)).

1. **Single-PC Sonos Control (Zero Config):** On first launch with an empty `beam_ip`, both apps automatically discover your Sonos Beam on the local LAN via SSDP + TCP `:1400` scan and save `beam_ip`, `beam_rincon`, `beam_room`, and `beam_model`. You can also click the IP subtitle in the header (or run `--set-ip <ip>`) to pin an IP manually.
2. **Dual-PC BeamLink Setup:** Add the other computer's IP address(es) on both machines:
   ```json
   {
     "link_local_name": "Studio-Mac",
     "link_peer_name": "Desk-PC",
     "link_peer_ips": [
       "192.168.1.20",
       "100.64.0.20"
     ]
   }
   ```
   BeamLink probes all IPs in `link_peer_ips` (plus `link_peer_ip` if set), automatically selects the lowest-RTT route, and restricts inbound `UDP :18422` / `:18423` strictly to those allowlisted peer IPs.
3. **Android / Pixel Bridge Setup:**
   - **USB ADB:** Plug in your Android device with USB Debugging enabled; `Beam.app` / `BeamWin` automatically picks the first online USB device (or set `"pixel_usb_serial"` to pin a specific device).
   - **Wireless ADB / Direct UDP / BeamPixel App Control:** Add your phone's LAN and/or Tailscale IPs to `"pixel_allowed_ips"` (and optionally set `"pixel_lan_ip"` / `"pixel_tailscale_ip"` for Wireless ADB auto-reconnect). For extra authentication on `:18420`, set `"pixel_control_token"` to a shared secret and paste the same token in the Android app's Settings dialog.
4. **AI Agent & MCP Guardrails:**
   - `"agent_mcp_enabled"` (default `true`): Master kill switch for `/mcp` and `/api/v1/*` (also togglable in the **Hardware** tab).
   - `"agent_max_volume"` (default `50`): Hard volume ceiling enforced on AI agent volume mutations unless `"force": true` is passed (adjustable via the **Max Agent Vol** slider in the **Hardware** tab).
   - `"agent_remote_token"` (default `""`): Leave blank for loopback-only (`127.0.0.1`), or set a strong secret to allow remote LAN/Tailscale agents via `Authorization: Bearer <token>`.

---

## Security Model

- **Direct LAN & Loopback Boundary:** All Sonos UPnP/SOAP (`:1400`), BeamLink UDP (`:18422`), Android audio bridge, and MCP/REST/SSE (`127.0.0.1:18420`) traffic runs directly over LAN or private Tailscale links without external relays.
- **Strict IP Allowlists:** `UDP :18422` (audio) and `UDP :18423` (control) drop packets from any IP not in your configured `link_peer_ips` / `pixel_allowed_ips`.
- **Browser CSRF / DNS-Rebinding Defense:** All control endpoints on `TCP :18420` reject any request carrying a browser `Origin:` header (`403 browser_origin_forbidden`) and return `Cache-Control: no-store`. `BeamWin` (`windows/BeamWin/Services/LocalLosslessStreamServer.cs`) additionally enforces a strict `Host:` header allowlist (`127.0.0.1`, `localhost`, `::1` on loopback; IP literals / `*.ts.net` on authenticated remote peers) and rejects duplicate or untrusted `Host:` headers (`403 invalid_host_header`) across embedded Agent/MCP, `/beamlink`, and `/pixel-audio` control routes. BeamLink role-control routes are loopback-only (`127.0.0.1`), MCP/REST routes require loopback or a constant-time `Authorization: Bearer <agent_remote_token>`, and Android remote control requires either an allowlisted IP or a constant-time `X-Beam-Token` match.
- **Secret Redaction & Agent Volume Cap:** `beam://config` and `GET /api/v1/config` automatically redact `agent_remote_token` and `pixel_control_token`, and `agent_max_volume` protects against runaway volume commands.

---

## AI Authorship & Provenance

This project — including its native platform implementations, embedded & stdio MCP/REST/OpenAPI/SSE server, CLI tooling, test suites, CI workflows, and documentation — was generated and built by **Gemini 4 Neon (Extra High / XHigh reasoning effort)** in **Google Antigravity**, under the direction, testing, and architectural review of Mischa.

---

## Documentation

- [mcp/README.md](mcp/README.md) — MCP Streamable HTTP & stdio setup, 10 tools, 4 resources, 4 prompts, REST/SSE API, and safety guardrails.
- [llms.txt](llms.txt) — Concise machine-readable index for LLMs and autonomous coding agents.
- [AGENTS.md](AGENTS.md) — Developer & coding-agent quick workspace context.
- [skills/sonos-beam/SKILL.md](skills/sonos-beam/SKILL.md) — Drop-in portable AI agent skill.
- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) — Wire protocol v1 specification, measured acoustic latency benchmarks, and platform engineering notes.
- [windows/BeamWin/README.md](windows/BeamWin/README.md) — Windows tray applet features and full CLI reference.
- [config/config.example.json](config/config.example.json) — Shared `~/.config/sonos-beam/config.json` schema.
- [CHANGELOG.md](CHANGELOG.md) — Release history and notable changes.
- [SECURITY.md](SECURITY.md) — Network threat model, max-volume & CSRF guardrails, and vulnerability reporting.
- [CONTRIBUTING.md](CONTRIBUTING.md) — Build instructions, parity standards, and PR checklist.
- [LICENSE](LICENSE) — MIT License.
