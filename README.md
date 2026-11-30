# Sonos Beam Control Suite, BeamLink & BeamPixel (v1.4.0)

Zero-cloud, ultra-low-latency desktop control center, symmetrical dual-computer live audio bridge (**BeamLink**), and native Android Quick Settings / Widget controller (**BeamPixel**) for **Sonos Beam (Gen 2)** (and compatible Sonos soundbars) across **macOS**, **Windows 11**, and **Android**.

Licensed under the [MIT License](LICENSE).

---

## Highlights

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
- **Full CLI & Raycast Parity:** Identical CLI capabilities (`sonos-beam` on macOS, `BeamWin.exe` on Windows) and matching 11-script Raycast packs (`macos/raycast/` and `windows/raycast/`).

---

## Repository Layout

```text
sonos-beam/
├── macos/
│   ├── BeamApp/                  # Beam.app (SwiftUI + CoreAudio + BeamLink + Android Audio)
│   ├── cli/                      # sonos-beam CLI, spdif_keepalive.c, measure_latency.swift
│   ├── hammerspoon/              # Optional rotary-knob & volume-key controller (Lua)
│   ├── raycast/                  # macOS Raycast Script Commands (beam-*.sh)
│   └── launchagents/             # us.thisness.beam.plist LaunchAgent template
├── windows/
│   ├── BeamWin/                  # .NET 8 WPF + WASAPI tray app & CLI
│   ├── raycast/                  # Windows Raycast Script Commands (beam-*.ps1)
│   └── build.ps1                 # Single-command publish & optional tray restart
├── android/
│   ├── BeamPixel/                # Native Kotlin Android app (QS Tile, 2x1 & 4x2 Widgets, Direct UDP + UPnP)
│   ├── install.sh                # macOS/Linux ADB build & install helper
│   └── install.ps1               # Windows ADB build & install helper
├── config/
│   └── config.example.json       # Shared ~/.config/sonos-beam/config.json schema
├── docs/
│   └── ARCHITECTURE.md           # Wire protocol v1, latency benchmarks & engineering notes
├── AGENTS.md                     # Developer / coding-agent quick context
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

### 2. Build & Run

#### macOS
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
```powershell
git clone https://github.com/mischa-thisness/sonos-beam.git
cd sonos-beam\windows
.\build.ps1
.\BeamWin\publish\BeamWin.exe --tray
```
Or download the prebuilt `BeamWin-v1.4.0-win-x64.zip` from [GitHub Releases](https://github.com/mischa-thisness/sonos-beam/releases), extract it, and run `BeamWin.exe --tray`. Toggle **Start with Windows** in the **Hardware** tab to install an automatic startup entry (or elevated `\BeamWin-Tray` task when run as Administrator).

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

---

## Security Model

- **Zero Cloud:** All Sonos UPnP, BeamLink UDP, and Android bridge traffic stays strictly on your local network (or private Tailscale mesh).
- **Strict IP Allowlists:** `UDP :18422` (audio) and `UDP :18423` (control) drop packets from any IP not in your configured `link_peer_ips` / `pixel_allowed_ips`.
- **Browser CSRF / DNS-Rebinding Defense:** All control endpoints on `TCP :18420` reject any request carrying a browser `Origin:` header (`403`) and return `Cache-Control: no-store`. BeamLink role-control routes are loopback-only (`127.0.0.1`), and Android remote control requires either an allowlisted IP or a constant-time `X-Beam-Token` match.

---

## Documentation

- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) — Wire protocol v1 specification, measured acoustic latency benchmarks, and platform engineering notes.
- [windows/BeamWin/README.md](windows/BeamWin/README.md) — Windows tray applet features and full CLI reference.
