# BeamWin — Native Windows 11 Sonos Beam Tray Applet, CLI & MCP Server (v1.6.0)

Native `.NET 10` WPF + Win32 system-tray control center for Sonos Beam Gen 2 (and compatible Sonos soundbars) with 1:1 feature parity with macOS `Beam.app` — direct UPnP/SOAP on port `1400` over Wi-Fi/LAN or direct Ethernet, zero cloud dependency.

## Features
- **Native Win32 Tray & Top/Bottom Bar Flyout:** Direct `Shell_NotifyIconW` host with `TaskbarCreated` auto-recovery, exact `Shell_NotifyIconGetRect` anchoring (supports top or bottom taskbars, Per-Monitor V2 DPI aware), cached high-DPI dynamic soundbar `HICON`, dynamic right-click context menu with live checkmarks, global **`Ctrl+Alt+B`** flyout toggle, single-instance wake, software WPF rendering resilient to GPU TDR resets, lightweight background polling (3 requests when hidden vs 18 when open), and `SessionLock` polling pause.
- **Header & Auto-Discovery:** Interface-bound SSDP M-SEARCH + parallel TCP `:1400` subnet scan (bypasses Tailscale/virtual adapters), inline room rename (`SetZoneAttributes`), inline manual IP override, and live HT audio format badge (`Stereo PCM 2.0`, `Dolby 5.1`, `Dolby Atmos`, `Stream Push`).
- **Windows Output & Optical Keep-Alive:** Native CoreAudio (`IPolicyConfig`) output switcher (`Beam/SPDIF` · `PC` · `Phones`), Optical TV input switch (`x-sonos-htastream:<rincon>:spdif`), and built-in 48 kHz silent PCM optical keep-alive (`winmm`, strictly bound to USB SPDIF devices).
- **Volume & Global Key / Knob Hook:** Context-aware volume control (controls Headphones/PC natively when selected, Sonos Beam when on SPDIF/VB-Cable), live debounced `0–100%` slider, mute toggle, hardware `RampToVolume`, and dedicated STA-thread low-level volume-key hook (`1%` step, `Alt+Shift` `5%` step).
- **DSP & EQ Tab:** 5 presets (`Flat`, `Music`, `Cinema`, `Night`, `Voice`), live `Bass`/`Treble`/`Height` (`-10..+10`) sliders, `Dialog Sync` (`0ms`..`+5`), and `Loudness` / `Night` / `Speech` toggles.
- **Link Tab (BeamLink + Native Android / Pixel Mixer):**
  - Symmetrical dual-PC `UDP :18422` / `:18423` PCM bridge (`Auto` / `Primary` / `Secondary` / `Off`, 1-click **Swap Roles**, lazy 0%-CPU Host idle standby, `VB-Cable` unity volume enforcement, AES-256-GCM pairing-key encryption (`link_key`) plus peer-IP allowlisting, `6/10/16 ms` adaptive ring buffer, `0–150%` Peer Mix).
  - Native **Android / Pixel** raw `48 kHz` stereo PCM receiver (`BeamPixelAudioEngine.cs`) + **Direct Android UDP (`BLNK flags=1`)** ingestion for the `BeamPixel` Android app: on-demand ADB / `adb mdns services` / TCP/IP discovery, direct WASAPI additive mixing into USB SPDIF / Beam (or forwarding over BeamLink when Secondary), `0–150%` phone mix + mute, `35/50/80 ms` adaptive jitter buffer, phone speaker duplicate (`Dup`), 3× auto-reconnect backoff, and clean zero-orphan teardown.
  - Authorized control API on `http://<host>:18420/pixel-audio[/{start|beam|stop|toggle|gain/<v>|mute/<m>|buffer/<35|50|80>|dup/<m>}]` (loopback with the per-install `local-token` secret, or allowlisted phone IPs / optional `X-Beam-Token`, with browser `Origin:` CSRF protection).
- **Push Tab:** Built-in `:18420` lossless HTTP `206` byte-range stream server (drag-and-drop or pick FLAC/WAV/ALAC/AIFF/MP3/OGG), 48 kHz two-tone harmonic **Chime**, native Windows SAPI **Speak (TTS)**, Play/Pause, and auto-return to Optical TV watcher.
- **Hardware & AI Agent / MCP Tab:** Touch Button Lock, Status LED, IR Repeater, IR LED Feedback, TV Autoplay (Optical), Auto-Mute on PC Sleep + Auto-Unmute on Wake (`PowerModeChanged`), Capture Volume Keys, Start with Windows (per-user `HKCU\...\Run --tray` entry at standard integrity; the elevated `\BeamWin-Tray` task of v1.5.0 and earlier is no longer created and is removed on upgrade), Sleep Timer (`Off / 15m / 30m / 60m`), and **AI Agent / MCP** card (`127.0.0.1:18420/mcp` toggle, `Max Agent Vol` safety slider, 1-click **Copy MCP Config**).
- **Native Embedded MCP, REST, OpenAPI & SSE (`:18420`):** Built-in Streamable HTTP MCP (`POST /mcp`), REST API (`/api/v1/*`), OpenAPI 3.1 (`/openapi.json`), agent manifest (`/.well-known/agent.json`), and real-time SSE (`/api/v1/events`), plus zero-Python native stdio MCP via `BeamWin.exe --mcp` and config generator `BeamWin.exe --mcp-config`.
- **Headless CLI & Raycast Integration (1:1 parity with macOS `sonos-beam`):** Works directly from Raycast (`windows/raycast/beam-*.ps1`) or PowerShell and signals the running tray icon to refresh immediately. The Raycast scripts find `BeamWin.exe` through `$env:BEAMWIN_EXE` (full path), then `PATH`, then `windows\BeamWin\publish\BeamWin.exe` next to the scripts' own checkout, then `%LOCALAPPDATA%\Programs\BeamWin\BeamWin.exe`, so they work from any clone location and with a `BeamWin.exe` unpacked from a release zip; they wait for the command and return its exit code:
  ```powershell
  BeamWin.exe --status [--json]
  BeamWin.exe --discover [--json]
  BeamWin.exe --set-ip <ip>
  BeamWin.exe --rename <name>
  BeamWin.exe --vol [+5|-5|20]
  BeamWin.exe --ramp 18
  BeamWin.exe --mute [on|off|toggle]
  BeamWin.exe --preset <flat|music|cinema|night|voice>
  BeamWin.exe --bass <-10..10> | --treble <-10..10> | --height <-10..10>
  BeamWin.exe --dialog <0..5>
  BeamWin.exe --night [on|off|toggle]
  BeamWin.exe --speech [on|off|toggle]
  BeamWin.exe --loudness [on|off|toggle]
  BeamWin.exe --autoplay <on|off> | --ungroup
  BeamWin.exe --led <on|off> | --buttons <lock|unlock> | --ir <on|off>
  BeamWin.exe --sleep <off|HH:MM:SS>
  BeamWin.exe --optical
  BeamWin.exe --output <beam|speakers|headphones|<device>>
  BeamWin.exe --toggle                                     # Beam (S/PDIF) <-> speakers, like `sonos-beam toggle`
  BeamWin.exe --keepalive [status|on|off|toggle] [--json]  # optical keep-alive in the running tray
  BeamWin.exe --scene <cinema|music|late_night|focus_headphones|meeting_mute|stealth_hardware|tv_reset> [--volume N] [--json]
  BeamWin.exe --doctor [--json]                            # read-only health check; exit 1 when a check fails
  BeamWin.exe --version                                    # version from the repo's VERSION file, plus the git commit
  BeamWin.exe --chime
  BeamWin.exe --tts "Dinner is ready"
  BeamWin.exe --push "C:\Music\track.flac"
  BeamWin.exe --beamlink [status|mode <auto|host|client|off>|swap|output <follow|spdif>] [--json]
  BeamWin.exe --pixel-audio [status|on|off|start|beam|stop|toggle|gain <0..150>|mute [on|off|toggle]|buffer <35|50|80>|dup [on|off|toggle]] [--json]
  BeamWin.exe --mcp
  BeamWin.exe --mcp-config [http|claude|stdio|vscode|python]
  BeamWin.exe --config [check|path|get <key>|set <key> <value>] [--json]   # config.json only; exit 3 = file broken, nothing written
  ```
  `--keepalive` and `--scene` act on the running tray (the keep-alive lives in the tray process; `--keepalive` uses the local-secret-only `/keepalive` routes). `--scene` runs the tray's `beam_scene` macros through `POST /api/v1/scene`, so it needs the **AI Agent / MCP** switch on and the agent volume ceiling applies to its `--volume`. `--doctor` checks config.json, the configured speaker, the S/PDIF adapter, the local secret and the tray, and changes nothing. The same commands exist in the macOS CLI (`sonos-beam toggle | keepalive | scene | doctor | config`); `tests/test_cli_parity.py` fails when one CLI gains a command the other lacks.
  **Scripts and exit codes:** `BeamWin.exe` is a GUI-subsystem program, so `cmd.exe` and PowerShell do not wait for it and do not see its exit code unless its output is piped or redirected. For scripting use **`BeamCli.exe`** (published next to `BeamWin.exe` by `build.ps1`): it takes the same arguments, runs `BeamWin.exe`, relays stdin/stdout/stderr, waits and exits with BeamWin's exit code (`0` ok, `1` error, `2` usage error, bad value or, for `--status`, speaker offline, `3` config file unusable), so `%ERRORLEVEL%` and `$LASTEXITCODE` work. Ctrl+C or closing the console also ends the command (e.g. a running `--push`). Without `BeamCli.exe`, pipe the output instead: `BeamWin.exe --status | Out-String` waits and sets `$LASTEXITCODE`.

## Build & Publish
Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) on Windows 11 (x64); `global.json` at the repo root pins the 10.0 SDK band.
The published app is framework-dependent and needs the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (x64); `.\build.ps1 -SelfContained` bundles the runtime instead.
Upgrading from a .NET 8 build: install the .NET 10 Desktop Runtime (or publish with `-SelfContained`), then run `.\build.ps1 -RestartTray`. The .NET 8 runtime is no longer needed and, since it is out of support, can be uninstalled.

```powershell
cd windows
.\build.ps1
# Or if upgrading a running tray instance:
.\build.ps1 -RestartTray
```
Output is published to `windows\BeamWin\publish\BeamWin.exe`, with the console CLI front end `BeamCli.exe` next to it.
