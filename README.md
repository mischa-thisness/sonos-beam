<!-- sovereign-studio:hero:start -->
<p align="center">
  <img src="docs/assets/hero-banner.png" alt="Sonos Beam — SOVEREIGN AUDIO SUITE" width="100%" />
</p>
<!-- sovereign-studio:hero:end -->

# Sonos Beam Control Suite, BeamLink & BeamPixel (v1.6.0)

[![Release](https://img.shields.io/github/v/release/mischa-thisness/sonos-beam?style=flat-square)](https://github.com/mischa-thisness/sonos-beam/releases)
[![CI](https://github.com/mischa-thisness/sonos-beam/actions/workflows/ci.yml/badge.svg)](https://github.com/mischa-thisness/sonos-beam/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg?style=flat-square)](LICENSE)
[![Platforms](https://img.shields.io/badge/Platforms-macOS%20%7C%20Windows%2011%20%7C%20Android-222222?style=flat-square)](#quick-start)
[![MCP](https://img.shields.io/badge/MCP-Streamable%20HTTP%20%26%20Stdio-6E56CF?style=flat-square)](#ai-agent--mcp-integration)
[![Zero Cloud](https://img.shields.io/badge/Cloud-Zero%20Cloud%20Local%20LAN-16A34A?style=flat-square)](#security-model)

Zero-cloud, ultra-low-latency desktop control center, symmetrical dual-computer live audio bridge (**BeamLink**), native Android Quick Settings / Widget controller (**BeamPixel**), and **native embedded MCP / REST / OpenAPI / SSE AI-agent server** for **Sonos Beam (Gen 2)** (and compatible Sonos soundbars) across **macOS**, **Windows 11**, and **Android**.

[Highlights](#highlights) · [AI Agent & MCP](#ai-agent--mcp-integration) · [Quick Start](#quick-start) · [Configuration](#configuration-configsonos-beamconfigjson) · [Security Model](#security-model) · [Repository Layout](#repository-layout) · [Documentation](#documentation)

Licensed under the [MIT License](LICENSE).

---

<!-- sovereign-studio:showcase:start -->
## Visual Showcase

<p align="center">
  <img src="docs/assets/showcase-desktop.png" alt="Sonos Beam Visual Showcase" width="100%" />
</p>
<!-- sovereign-studio:showcase:end -->

---

## Highlights

- **AI-Native / Full MCP Controllability (Zero Dependencies):**
  - **Embedded Streamable HTTP MCP (`http://127.0.0.1:18420/mcp`):** Built directly into both `Beam.app` (Swift) and `BeamWin.exe` (C#) — connect Claude Code, Cursor, Antigravity, Codex, VS Code, Windsurf, or OpenAI Agents with zero Python/Node install.
  - **Universal Stdio MCP:** Zero-dependency Python 3 stdlib server (`mcp/sonos_beam_mcp.py`, macOS/Windows/Linux, with standalone Sonos UPnP fallback when the GUI app is closed) + native zero-Python `BeamWin.exe --mcp` on Windows.
  - **10 Intent-Shaped Tools + 4 Live Resources + 4 Prompts:** Full control over Sonos Beam, OS audio routing, BeamLink dual-PC mixing, Android audio, non-destructive Chime/TTS announcements, and 1-call macros (`cinema`, `music`, `late_night`, `focus_headphones`, `meeting_mute`, `stealth_hardware`, `tv_reset`).
  - **Local REST API v1 + OpenAPI 3.1 + Live SSE Events:** `/api/v1/*`, `/openapi.json`, `/.well-known/agent.json`, and `/api/v1/events` real-time SSE stream, plus repo-root [llms.txt](llms.txt) and portable [skills/sonos-beam/SKILL.md](skills/sonos-beam/SKILL.md).
  - **Built-In Safety Guardrails:** Configurable **Max Agent Volume** ceiling (`agent_max_volume`, default `50%`), loopback-only default that also requires a per-install local secret (`local-token`), browser `Origin:` CSRF blocking, optional remote Bearer token, and 1-click **AI Agent / MCP** toggle + **Copy MCP Config** right in the **Hardware** tab.

- **Zero-Cloud Local UPnP Control (macOS `Beam.app` + Windows `BeamWin`):**
  - Direct local LAN UPnP/SOAP on port `1400` with automatic SSDP + subnet auto-discovery on first launch — no Sonos cloud account or official app required.
  - 1:1 4-tab dark Control Center (`DSP & EQ`, `Link`, `Push`, `Hardware`) and synchronized dynamic menu bar / system tray icons across macOS and Windows.
  - Context-aware volume slider & global volume-key / rotary-knob hook (controls Sonos Beam when USB SPDIF / BeamLink is active, and yields natively when Headphones or PC Speakers are selected).
  - Full DSP/EQ control: 5 presets (`Flat`, `Music`, `Cinema`, `Night`, `Voice`), `Bass` / `Treble` / `Height` (`-10..+10`), `Dialog Sync` (`0..5`), `Loudness`, `Night Sound`, `Speech Enhancement`, hardware toggles (Status LED, Touch Button Lock, IR Repeater, IR LED Feedback, TV Autoplay, Sleep Timer), and Auto-Mute on Sleep + Auto-Unmute on Wake.
  - Built-in `:18420` lossless HTTP `206` stream pusher (FLAC/WAV/ALAC/AIFF/MP3/OGG drag-and-drop), harmonic **Chime**, native **TTS**, and automatic return to Optical TV when playback finishes.
- **Symmetrical Dual-PC Audio Bridge (`BeamLink`):**
  - Stream live `48 kHz` 16-bit stereo PCM in `4 ms` UDP packets (`UDP :18422` audio + `UDP :18423` control/RTT) between a Mac and a Windows PC so audio from **both computers + Android plays concurrently** through Sonos Beam — or follows your active **Headphones** (`Follow Selected` vs `Pin Beam`).
  - **Auto + Manual Primary/Secondary Roles:** Automatically designates whichever computer holds the USB SPDIF optical adapter as **Primary (Host)** and the peer as **Secondary (Client)**, with 1-click **Swap Roles** synced over UDP and lazy 0%-CPU idle standby on both OSes.
  - **Multi-Route Lowest-RTT Selection & Peer Allowlist:** Probes all configured peer IPs (`Direct Ethernet` > `LAN Wi-Fi` > `Tailscale`) at 1 Hz and picks the lowest-RTT route automatically (~5–8 ms RTT over Wi-Fi; ~0.2 ms over Direct Ethernet), rejecting packets from non-allowlisted IPs.
  - **Silent Secondary Capture:** Uses `BlackHole 2ch` on macOS and `VB-Cable` (`CABLE Input`) on Windows with unity-volume enforcement and a custom 4 ms `LowLatencyLoopbackCapture` (`timeBeginPeriod(1)`).
- **Native Android Companion (`android/BeamPixel`) & Desktop Raw-PCM Mixer:**
  - **1-Tap Quick Settings Tile** + **2×1 Toggle Pill Widget** + **4×2 Full Control Widget** + dark companion app.
  - **Host Bridge Mode (All Apps, Zero Popups):** Triggers desktop `Beam.app` / `BeamWin` over `:18420` to pull raw `48 kHz` stereo PCM via `scrcpy-server` over USB or Wireless ADB.
  - **Direct BeamLink UDP Mode (No ADB Required):** Captures audio on-device via `MediaProjection` + `AudioPlaybackCapture` and streams `4 ms` `BLNK` (`flags=1`) packets directly to `UDP :18422`.
  - **Direct Sonos LAN Control:** Control Sonos volume, mute, Optical TV, EQ presets, Night Sound, Speech, and Loudness directly from Android even when both computers are asleep.
- **Full CLI & Raycast Parity:** The same CLI commands (`sonos-beam` on macOS, `BeamWin.exe` / `BeamCli.exe` on Windows), including `toggle`, `keepalive`, `scene`, `doctor` and `config`, checked by `tests/test_cli_parity.py`, and matching 11-script Raycast packs (`macos/raycast/` and `windows/raycast/`) that work from any clone location.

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
      "url": "http://127.0.0.1:18420/mcp",
      "headers": { "Authorization": "Bearer <contents of ~/.config/sonos-beam/local-token>" }
    }
  }
}
```
For **VS Code** (`.vscode/mcp.json`), use `"servers": { "sonos-beam": { "type": "http", "url": "http://127.0.0.1:18420/mcp", "headers": { "Authorization": "Bearer <local-token>" } } }`.

The app creates `local-token` next to `config.json` on first start, and every control route on `:18420` requires it, loopback included (see [SECURITY.md](SECURITY.md)). **Copy MCP Config**, `sonos-beam mcp-config` and `BeamWin.exe --mcp-config` fill it in for you; the stdio options below read it by themselves.

**Option B — Stdio MCP (Claude Desktop / Offline Fallback / Zero-Python Windows):**
- **Cross-platform Python 3 stdlib** (proxies live `:18420/mcp`, falls back to direct Sonos UPnP if the desktop app is closed):
  ```json
  { "mcpServers": { "sonos-beam": { "command": "python3", "args": ["/path/to/sonos-beam/mcp/sonos_beam_mcp.py"] } } }
  ```
- **Windows native (zero Python):**
  ```json
  { "mcpServers": { "sonos-beam": { "command": "C:\\path\\to\\BeamWin.exe", "args": ["--mcp"] } } }
  ```
- **CLI Config Generators:** Run `sonos-beam mcp-config [http|claude|cursor|antigravity|codex|vscode|stdio]` (macOS), `BeamWin.exe --mcp-config [http|claude|stdio|vscode|python]` (Windows) or `python3 mcp/sonos_beam_mcp.py --print-config stdio`. The stdio configs name the interpreter and `sonos_beam_mcp.py` by absolute path, so they work wherever the repository was cloned and whatever directory the MCP client starts in: the macOS CLI looks in its own checkout, then in the copy bundled in `Beam.app` (set `SONOS_BEAM_MCP_SCRIPT` to override); `BeamWin.exe --mcp-config python` uses the copy published next to `BeamWin.exe` and the `py` launcher (else `python`), since `python3` is usually not on PATH on Windows.

### MCP Tools, Resources & Prompts

| Tool | Read-Only | Controls |
|---|---|---|
| `beam_status` | Yes | Unified live snapshot: Sonos + OS outputs + BeamLink + Android + safety caps |
| `beam_discover` | No | SSDP + LAN Sonos speaker discovery or manual `set_ip` pin; without `pin` only the configured speaker is re-located, `pin: true` switches to the best match |
| `beam_volume` | No | Context-aware (`active` / `beam` / `local`) get/set/step/ramp/mute (enforces `agent_max_volume`) |
| `beam_eq_and_dsp` | No | Presets (`flat`, `music`, `cinema`, `night`, `voice`) or batch Bass/Treble/Height/Dialog/Loudness/Night/Speech |
| `beam_audio_route` | No | Switch desktop output (`beam` / `headphones` / `speakers` / name), Optical TV, keep-alive, ungroup |
| `beam_link` | No | Dual-PC BeamLink roles (`auto` / `host` / `client` / `off`), `swap`, `follow` / `spdif`, `pull_to_headphones`, gain/buffer |
| `beam_android_audio` | No | Android/Pixel 48 kHz raw-PCM mixer (`start` / `beam` / `stop` / `toggle` / gain / mute / buffer / dup) |
| `beam_announce` | No | Harmonic `chime` or native `tts` speech announcements (auto-returns to Optical TV). Local file push is GUI/CLI only |
| `beam_hardware` | No | Status LED, touch button lock, IR repeater/LED, TV autoplay, sleep timer, room rename, sleep auto-mute, volume keys |
| `beam_scene` | No | 1-call macros: `cinema`, `music`, `late_night`, `focus_headphones`, `meeting_mute`, `stealth_hardware`, `tv_reset` |

- **4 Live Resources (`resources/read`):** `beam://status`, `beam://devices`, `beam://link`, `beam://config` *(secret tokens automatically redacted)*.
- **4 Built-In Prompts (`prompts/get`):** `movie-night`, `late-night-listening`, `diagnose-audio`, `announce`.

### What Your AI Agent Can Do (Example Prompts)

- **Diagnose live audio & dual-PC latency (Read):** *"Check why Beam sounds quiet right now — inspect Sonos volume, Optical TV signal, BeamLink RTT, and which desktop audio output is active."* → calls `beam_status` and `beam://link`.
- **Switch scenes in one call (Write):** *"Switch to late-night listening: turn on Night Sound and Speech Enhancement, lower bass, dim the status LED, and ramp volume to 18%."* → calls `beam_scene(scene="late_night")` and `beam_volume(action="ramp", ...)` while enforcing `agent_max_volume`.
- **Re-route dual-PC + phone audio (Write):** *"Swap BeamLink so the Mac is Primary, route both computers + my Android phone through my headphones, and mute the speaker."* → calls `beam_link(action="swap")`, `beam_audio_route(target="headphones")`, and `beam_android_audio(action="start")`.
- **Non-destructive spoken alert (Write):** *"Play a gentle chime on Sonos Beam and announce that the build finished, then return to Optical TV automatically."* → calls `beam_announce(action="chime")` + `beam_announce(action="tts", ...)`.
- **Safety-bounded volume check (Guardrail):** *"Turn Sonos Beam up to 80%."* → refused by `agent_max_volume` (default `50%`); agents cannot override it, only you can raise **Max Agent Vol**.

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

<!-- sovereign-studio:arch:start -->
## Architecture & Signal Flow

<p align="center">
  <img src="docs/assets/architecture.png" alt="Sonos Beam Architecture & Signal Flow" width="100%" />
</p>
<!-- sovereign-studio:arch:end -->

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
│   ├── BeamWin/                  # .NET 10 WPF + WASAPI tray app, CLI & embedded MCP
│   ├── BeamCli/                  # BeamCli.exe console front end (waits, returns exit codes)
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
│   ├── config.schema.json        # Key names, types & defaults of ~/.config/sonos-beam/config.json
│   └── config.example.json       # The same defaults as a ready-to-copy file
├── tests/                        # Config safety & cross-writer round-trip tests (temp paths only)
├── docs/
│   └── ARCHITECTURE.md           # Wire protocol v1, MCP/REST/SSE spec & benchmarks
├── .github/workflows/ci.yml      # CI: Python MCP self-test, Zero-PII audit, Windows .NET 10 build, macOS & Android builds
├── .github/workflows/codeql.yml  # CodeQL scanning (C#, Swift, Kotlin, Python, Actions)
├── .github/dependabot.yml        # Weekly updates for pinned actions, NuGet & Gradle dependencies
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
| **macOS** | macOS 14+ (Apple Silicon), Xcode Command Line Tools (`swiftc`, only to build from source) | Python 3 (the `sonos-beam` terminal CLI, Raycast/Hammerspoon scripts and the stdio MCP server), `BlackHole 2ch` (silent BeamLink Client send), `SwitchAudioSource` (`brew install switchaudio-osx`), `Hammerspoon` (optional alternative volume-key script; `Beam.app` captures the volume keys itself), `adb` + `scrcpy` (Android Host Bridge), Raycast |
| **Windows 11** | Windows 11 (x64), [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (or the .NET 10 SDK to build from source; `windows\build.ps1 -SelfContained` bundles the runtime instead) | [VB-Cable](https://vb-audio.com/Cable/) (silent BeamLink Client send), Android Platform-Tools (`adb`) + `scrcpy` (Android Host Bridge), Raycast |
| **Android** | Android 10+ (API 29+), JDK 17+ + Android SDK (API 35) + `adb` (Gradle comes from the committed wrapper) | Wireless Debugging enabled for zero-cable Host Bridge |

**External tool versions.** The Android Host Bridge is tested with scrcpy 5.0.1 and Android Platform-Tools 37; Wireless debugging relies on `adb mdns services`, so use a current Platform-Tools release. `scrcpy-server` must be started with the exact version of the scrcpy install it comes from: `Beam.app` and `BeamWin` read it from `scrcpy --version` (BeamWin runs the `scrcpy.exe` next to `scrcpy-server`, then falls back to a `v<version>` install folder name and finally assumes 5.0.1), and a mismatch is reported as `scrcpy version mismatch` in the app status. BlackHole 2ch and VB-Cable need no particular version: the apps look only for the `BlackHole 2ch` and `CABLE Input` devices.

*(For ultra-low-latency desktop optical audio into Sonos Beam Gen 2, connect a `48 kHz / 24-bit` USB-to-TOSLINK optical adapter — e.g. USB SPDIF Adapter — into Sonos Beam's included Optical-to-HDMI adapter.)*

### 2. Build & Run (or Download Prebuilt Releases)

#### macOS
Download the latest `Beam-v<version>-macos-arm64.zip` from [GitHub Releases](https://github.com/mischa-thisness/sonos-beam/releases) (drag `Beam.app` to `/Applications`), or build from source:
```bash
git clone https://github.com/mischa-thisness/sonos-beam.git
cd sonos-beam

# Build & install /Applications/Beam.app
cd macos/BeamApp
./build.sh
open /Applications/Beam.app
```
`Beam.app` is self-contained: speaker discovery (SSDP, then a TCP `:1400` subnet scan), output switching and the optical keep-alive are built in, so the release zip works without anything else installed. The keep-alive runs inside the app (it stops when you quit `Beam.app`); a keep-alive helper started earlier from the CLI still shows as running and can be switched off from the app.
**Capture Volume Keys** and **Auto-Mute on Mac Sleep** (Hardware tab) are built in as well. Volume keys reach the Beam only while it is the active output (1% step, ⌥⇧ 5%); the first time you switch them on macOS asks for Accessibility access (System Settings → Privacy & Security → Accessibility). Auto-Mute mutes the Beam when the Mac sleeps and unmutes it after wake, once the screen is unlocked. The Hammerspoon script is an optional alternative and stands aside while `Beam.app` runs.

Optional terminal CLI (used by the Raycast scripts and the Hammerspoon volume-key script, not by `Beam.app`):
```bash
mkdir -p ~/.local/bin
cp macos/cli/sonos-beam ~/.local/bin/sonos-beam
chmod +x ~/.local/bin/sonos-beam
# Only for `sonos-beam keepalive`: the CLI's native optical keep-alive helper
cc -O2 macos/cli/spdif_keepalive.c -framework CoreAudio -framework AudioToolbox -framework CoreFoundation -o ~/.local/bin/sonos-spdif-keepalive
```
Copy the CLI again after a `git pull` so it matches the app. A copied CLI's `mcp-config claude|stdio` points at the `sonos_beam_mcp.py` bundled in `/Applications/Beam.app` (installed by `build.sh`); set `SONOS_BEAM_MCP_SCRIPT` to use another copy.
To launch automatically at login, switch on **Launch at Login** in the app's Hardware tab. It registers `Beam.app` as a login item (`SMAppService`); if macOS asks, allow Beam in System Settings → General → Login Items (the app shows a shortcut). A LaunchAgent copied earlier from `macos/launchagents/us.thisness.beam.plist` is renamed to `.plist.disabled` when you flip the switch, so Beam never starts twice. The template stays for manual setups (copy it to `~/Library/LaunchAgents/`, then):
```bash
launchctl bootstrap gui/$(id -u) ~/Library/LaunchAgents/us.thisness.beam.plist
```

#### Windows 11
Download the latest `BeamWin-v<version>-win-x64.zip` from [GitHub Releases](https://github.com/mischa-thisness/sonos-beam/releases), extract it, and run `BeamWin.exe --tray` — or build from source:
```powershell
git clone https://github.com/mischa-thisness/sonos-beam.git
cd sonos-beam\windows
.\build.ps1
.\BeamWin\publish\BeamWin.exe --tray
```
Toggle **Start with Windows** in the **Hardware** tab to add a per-user startup entry (`HKCU\Software\Microsoft\Windows\CurrentVersion\Run`, `BeamWin.exe --tray`). Autostart always runs at standard (non-administrator) integrity, so the volume-key hook does not see key presses while an elevated (administrator) window has focus.

> **Upgrading from v1.5.0 or earlier:** older builds registered an elevated `\BeamWin-Tray` logon task when the toggle was switched on from an administrator session. BeamWin no longer creates that task and deletes it on the next start when it has the rights to (your autostart choice is kept as the per-user entry). If the **Start with Windows** row shows a tooltip saying the task is still registered, remove it once from an administrator prompt: `schtasks /Delete /TN "\BeamWin-Tray" /F`.

*(If using BeamLink or Android Direct UDP across machines on Windows, allow `UDP 18422`, `UDP 18423`, and `TCP 18420` inbound for `BeamWin.exe` in Windows Defender Firewall on your **Private** network profile only, never Public. On `TCP 18420` LAN clients other than the speaker, the allowlisted phone and token holders get `403`.)*

#### Android (`BeamPixel`)
```bash
# macOS / Linux (with Android device connected via USB or Wireless ADB)
./android/install.sh
```
```powershell
# Windows (with Android device connected via USB or Wireless ADB)
.\android\install.ps1
```
The scripts install onto a single USB-attached device on their own. With several devices online, or only a Wireless ADB connection, name the target: `./android/install.sh -s <serial>` / `.\android\install.ps1 -Serial <serial>` (the serial `adb devices` shows; `ANDROID_SERIAL` works too).

By default this builds and installs the debug APK. A debug build is debuggable: any computer with adb access to the unlocked phone can read the app's settings, including the control token and pairing key. To install a signed, non-debuggable release build instead, create a keystore once (for example with `keytool -genkeypair -keystore beampixel.jks -alias beampixel -keyalg RSA -validity 10000`), keep it outside the repository, and set `BEAMPIXEL_KEYSTORE` (path), `BEAMPIXEL_KEYSTORE_PASSWORD`, `BEAMPIXEL_KEY_ALIAS` and optionally `BEAMPIXEL_KEY_PASSWORD` before running the script. Android refuses to update an app signed with a different key, so when you switch from the debug to the release build (or back), uninstall BeamPixel first (`adb uninstall us.thisness.beampixel`) and enter its settings again. BeamPixel's settings are not included in Android backups or phone-to-phone transfers, so enter them again on a new phone too.

Open **Beam** on your phone, tap **⚙ Settings** to enter your Sonos Beam IP and desktop host IP(s), then tap **Add Quick Settings Tile**, **Pin 2×1 Toggle**, or **Pin 4×2 Controls**.

---

## Configuration (`~/.config/sonos-beam/config.json`)

Both `Beam.app` and `BeamWin` share the exact same config schema at `~/.config/sonos-beam/config.json`: key names, types and defaults are defined in [config/config.schema.json](config/config.schema.json), and [config/config.example.json](config/config.example.json) is the same set of defaults as a file you can copy.

1. **Single-PC Sonos Control (Zero Config):** On first launch with an empty `beam_ip`, both apps automatically discover your Sonos Beam on the local LAN via SSDP + TCP `:1400` scan and save `beam_ip`, `beam_rincon`, `beam_room`, and `beam_model`. You can also click the IP subtitle in the header (or run `--set-ip <ip>`) to pin an IP manually.
   Once `beam_rincon` is set, automatic rediscovery (speaker offline, Rescan, `sonos-beam discover`, `beam_discover` without `pin`) only follows that same speaker to a new IP; it never switches to another Sonos room that happens to answer while the Beam is unplugged. To switch speakers, pin an IP, run `sonos-beam discover --pin`, or call `beam_discover` with `pin: true` (`pin: false` / `discover --list` only lists).
   While the speaker is offline, automatic retries use SSDP only and back off (BeamWin: 20 s, 1 min, 5 min, then every 15 min; Beam.app: 15 s doubling up to 10 min); a network change or the speaker coming back resets the backoff. The TCP `:1400` subnet sweep runs only on an explicit Rescan or on first launch with no speaker configured.
2. **Dual-PC BeamLink Setup:** Add the other computer's IP address(es) and the same pairing key on both machines:
   ```json
   {
     "link_local_name": "Studio-Mac",
     "link_peer_name": "Desk-PC",
     "link_peer_ips": [
       "192.168.1.20",
       "100.64.0.20"
     ],
     "link_key": "<64 random hex characters, identical on both computers and in BeamPixel>"
   }
   ```
   Generate the key once (for example `python3 -c "import secrets; print(secrets.token_hex(32))"`), paste it into `config.json` on both computers and into **BeamLink pairing key** in BeamPixel's Settings (needed for Direct UDP), then restart the apps. All BeamLink UDP traffic is encrypted and authenticated with it (AES-256-GCM, protocol v2); without a key BeamLink UDP stays off. **Upgrading from an older build:** v2 does not talk to v1, so update both computers and the phone together; `"link_allow_unauthenticated": true` (only while `link_key` is empty) keeps the old unencrypted protocol running as a temporary bridge.
   BeamLink probes all IPs in `link_peer_ips` (plus `link_peer_ip` if set), automatically selects the lowest-RTT route, and restricts inbound `UDP :18422` / `:18423` strictly to those allowlisted peer IPs.
   Secondary (client) streams **everything the computer plays** to the peer (on Windows the default output is switched to VB-Cable or captured by loopback; on macOS whatever plays to BlackHole). By default only you start it, by choosing **Secondary** in the app, the CLI or Raycast: `Auto` mode no longer follows a peer that has the Beam into Secondary, a peer's **Swap Roles** / `set_mode client` request is refused (the status line says the peer asked), and agents get `capture_needs_user`. Set `"link_allow_remote_capture": true` to restore the old hands-free behaviour. Every start of Secondary shows a notification, and the tray / menu bar tooltip reads `Sending … audio → <peer>` while it lasts. When Secondary ends the app switches back to the output that was the default before (saved by device ID as `link_restore_output`, so a kill or crash while Secondary is undone at the next launch), preferring the Beam's S/PDIF adapter when it is connected.
3. **Android / Pixel Bridge Setup:**
   - **USB ADB:** Plug in your Android device with USB Debugging enabled. With one phone attached `Beam.app` / `BeamWin` use it; with several attached they pick none until you set `"pixel_usb_serial"` (the serial `adb devices` shows) to pin one. Once pinned, only that phone is ever used: a Wireless ADB connection must report the same `ro.serialno` before the audio server is pushed to it.
   - **Wireless ADB:** use Android 11+ **Wireless debugging** (paired, TLS). The apps reconnect only to advertisers that are the pinned phone or sit at `"pixel_lan_ip"` / `"pixel_tailscale_ip"`, never to every phone on the network. **Upgrading:** the old plaintext `adb connect <ip>:5555` fallback (`adb tcpip`) and the `adb_port` key in `~/.config/pixel-bridge/config.json` are gone; if you still use `adb tcpip`, run `adb connect <phone-ip>:5555` yourself and set `pixel_lan_ip`, and the apps pick that connection up.
   - **Wireless ADB / Direct UDP / BeamPixel App Control:** Add your phone's LAN and/or Tailscale IPs to `"pixel_allowed_ips"` (and optionally set `"pixel_lan_ip"` / `"pixel_tailscale_ip"` for Wireless ADB auto-reconnect). For extra authentication on `:18420`, set `"pixel_control_token"` to a shared secret and paste the same token in the Android app's Settings dialog. The token is honoured only over Tailscale by default, because `:18420` is plain HTTP; for token auth on the plain LAN set `"allow_lan_tokens": true` and tick **Also send the token to LAN hosts** in the app (or leave the token blank and rely on the IP allowlist there).
4. **AI Agent & MCP Guardrails:**
   - `"agent_mcp_enabled"` (default `true`): Master kill switch for `/mcp` and `/api/v1/*` (also togglable in the **Hardware** tab).
   - `"agent_max_volume"` (default `50`): Hard volume ceiling on AI agent volume increases (adjustable via the **Max Agent Vol** slider in the **Hardware** tab). Agents have no override; `"force": true` from older clients is ignored.
   - `"agent_max_local_volume"` (default `35`): Lower ceiling for agent volume changes on the computer's own output (`target: "local"`: headphones, PC/Mac speakers). The lower of the two applies.
   - `"agent_remote_token"` (default `""`): Leave blank for loopback-only (`127.0.0.1`), or set a strong secret to allow remote Tailscale agents via `Authorization: Bearer <token>` (header only).
   - `"allow_lan_tokens"` (default `false`): Also accept `pixel_control_token` / `agent_remote_token` from plain-LAN addresses. Leave it off unless you accept that anyone on the LAN path can read them.
5. **Output Device Roles (S/PDIF adapter, speakers, headphones):** The apps find the Beam's S/PDIF adapter, the speakers and headphones by name, using generic words (`spdif`, `optical`, `toslink`; `speaker`; `headphone`, `headset`, `buds`, common brands) listed in [config/device-patterns.json](config/device-patterns.json). If an output is mistaken for another (an HDMI monitor, a DAC without "headphone" in its name), pin it: **Device roles** in BeamWin's output picker (▾) or **Device Roles** in Beam.app's output menu, which sets `"device_role_spdif"`, `"device_role_speakers"` or `"device_role_headphones"` to the device's ID. To change the name rules instead, set `"spdif_device_match"`, `"speakers_device_match"` or `"headphones_device_match"` to a list of case-insensitive regular expressions (they replace the built-in list). `BeamWin.exe --devices` and `sonos-beam devices` show every output with its ID and role; the full rules are in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md#5-shared-predicates-one-rule-every-platform).
6. **Direct Ethernet and other personal setups:** nothing about one particular network or computer is built in any more.
   - `"direct_link_cidr"` (default `""`): the subnet of a cable straight to the speaker or the other computer, e.g. `"192.0.2.0/24"`. Addresses in it (and link-local `169.254.x.x`, always) are labelled **Direct Ethernet**; BeamWin tries direct-only peer candidates only while one of its adapters has an address in it. Sonos requests on macOS are bound to whichever interface's subnet holds the speaker, so no interface name is configured.
   - `"pixel_bridge_config_path"` (default `""`): an optional separate pixel-bridge `config.json` (a leading `~` is your home folder) whose `usb_serial`, `lan_ip` and `tailscale_ip` are used for the Android bridge and its allowlist.
   - **Upgrading:** older builds always read `~/.config/pixel-bridge/config.json` (on Windows `%USERPROFILE%\.config\pixel-bridge\config.json`) and treated `10.99.x.x` as Direct Ethernet bound to one fixed interface. If you relied on that, set `"pixel_bridge_config_path": "~/.config/pixel-bridge/config.json"` and `"direct_link_cidr"` to your cable's subnet; an S/PDIF adapter whose name has none of the generic words needs `"device_role_spdif"` (or a word in `"spdif_device_match"`).

### Hand-editing safely

`Beam.app`, `BeamWin`, the `sonos-beam` CLI, and `mcp/sonos_beam_mcp.py` all read and write this one file, and all follow the same rules:

- **A file that cannot be parsed is never overwritten.** If an edit leaves a typo, the apps keep running on the last settings they read (after a restart: on defaults, with the agent API switched **off** rather than back on), show the problem (a red banner in the flyout / panel, `stderr` in the CLIs), keep a copy as `config.json.corrupt-<timestamp>`, and refuse to save anything until you fix the file in place or delete it to start over. A missing or empty file simply means defaults.
- **Writes are atomic and serialized.** Every save goes to a temporary file that is renamed over `config.json`, under a writer lock (`config.json.lock`), so a reader never sees a half-written file and two writers do not drop each other's changes.
- **The file is private.** It holds tokens and keys, so on macOS (and Linux) every save leaves it mode `0600`, and a new `~/.config/sonos-beam` directory is created `0700`. An older `0644` file is tightened the next time any app saves. On Windows it inherits your profile's ACL.
- **Check or change a key without opening an editor (Windows):** `BeamWin.exe --config check`, `BeamWin.exe --config get <key>`, `BeamWin.exe --config set <key> <value>` (exit code `3` means the file is broken and nothing was written). BeamWin also tolerates trailing commas and `//` comments when reading; the other apps need strict JSON, and comments are dropped the next time BeamWin saves.
- **Unknown keys are kept.** A key written by a newer version or another platform survives a save by any of the four writers.
- **`SONOS_BEAM_CONFIG`** (environment variable) points all four at a different file, for tests or a portable setup.

---

## Security Model

- **Zero Cloud:** All Sonos UPnP, BeamLink UDP, Android bridge, and MCP/REST/SSE traffic stays strictly on your local network (or private Tailscale mesh).
- **Encrypted BeamLink + IP Allowlists:** `UDP :18422` (audio) and `UDP :18423` (control) are AES-256-GCM encrypted and authenticated with your `link_key` pairing key (replays and stale packets are dropped), and packets from any IP not in your configured `link_peer_ips` / `pixel_allowed_ips` are dropped before that.
- **Browser CSRF / DNS-Rebinding Defense:** All control endpoints on `TCP :18420` reject any request carrying a browser `Origin:` header (`403`) and return `Cache-Control: no-store`. State-changing routes accept `POST` only, every request must carry a `Host:` naming this machine (no DNS rebinding), and browser `Sec-Fetch-Site: cross-site` requests are refused. BeamLink role-control routes are loopback-only (`127.0.0.1`), MCP/REST routes require loopback or a constant-time `Authorization: Bearer <agent_remote_token>`, and Android remote control requires either an allowlisted IP or a constant-time `X-Beam-Token` match.
- **Secret Redaction & Agent Volume Cap:** `beam://config` and `GET /api/v1/config` automatically redact `agent_remote_token`, `pixel_control_token` and `link_key`, and `agent_max_volume` protects against runaway volume commands.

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
- [config/config.schema.json](config/config.schema.json) — Key names, types and defaults of `~/.config/sonos-beam/config.json` ([config/config.example.json](config/config.example.json) is the same as a ready-to-copy file).
- [SECURITY.md](SECURITY.md) — Local-first threat model, volume/CSRF guardrails, and vulnerability reporting.
- [CONTRIBUTING.md](CONTRIBUTING.md) — Build instructions, parity standards, and PR checklist.
- [LICENSE](LICENSE) — MIT License.
