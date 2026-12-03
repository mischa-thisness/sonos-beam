# Sonos Beam, BeamLink, BeamPixel & Embedded MCP — Technical Architecture (v1.6.0)

## 1. Example Hardware & Network Topology
All IPs, room names, peer hostnames, and device serials are configured at runtime in `~/.config/sonos-beam/config.json` (with automatic SSDP discovery for Sonos speakers):

| Node | Role | Example LAN IP | Optional Tailscale IP | Optional Direct Ethernet | Audio Hardware |
|---|---|---|---|---|---|
| **Sonos Beam Gen 2** | Soundbar (`S31`) | `192.168.1.50` (auto-discovered) | — | Optional `192.0.2.50` | Optical-to-HDMI adapter ← TOSLINK ← USB SPDIF Adapter |
| **macOS Host (`Beam.app`)** | Primary (Host) or Secondary (Client) | `192.168.1.10` | `100.64.0.10` | Optional `192.0.2.1` (lowest RTT) | USB SPDIF Adapter (`48 kHz / 24-bit LPCM`), `BlackHole 2ch` |
| **Windows 11 Host (`BeamWin`)** | Secondary (Client) or Primary (Host) | `192.168.1.20` | `100.64.0.20` | Optional `192.0.2.2` (lowest RTT) | System Speakers/Headphones, `VB-Cable` (`CABLE Input`) |
| **Android Device (`BeamPixel`)** | 3rd Audio Source + Native Controller | `192.168.1.30` | `100.64.0.30` | — | Host Bridge (`scrcpy-server` raw 48 kHz PCM) or Direct UDP (`BLNK flags=1`, `AudioPlaybackCapture`) |

**Direct Ethernet** is any address in `direct_link_cidr` (empty by default; e.g. `192.0.2.0/24` for a cable straight to the speaker or the other computer) or an IPv4 link-local address (`169.254.0.0/16`). It only changes labels ("Direct Ethernet" in the status line and the BeamLink route list) and, on Windows, whether direct-only peer candidates are tried. No interface name is configured: macOS (Beam.app, the CLI, the Hammerspoon script) binds each Sonos request with `IP_BOUND_IF` to the interface whose own subnet holds the speaker, and leaves routed addresses to the routing table.

## 2. Measured Ground-Truth Acoustic Latency
Measured via `macos/cli/measure_latency.swift` (3-chirp acoustic loopback benchmark):
- **Pure USB SPDIF + TOSLINK + Sonos Beam Gen 2 DSP:** **`36.3 ms`** (`0.02 ms` spread)
- **macOS App → Sonos Beam (Primary):** **`39.7 ms`** (64-frame DAW) / **`49.1 ms`** (512-frame standard)
- **Windows (Secondary) → macOS (Primary) → Sonos Beam over LAN Wi-Fi:**
  - `LowLatencyLoopbackCapture` (`8 ms` buffer + `timeBeginPeriod(1)` = **4 ms** quantum)
  - LAN Wi-Fi UDP transport: **~3 ms one-way** (`5.5–8 ms` RTT)
  - Adaptive jitter buffer: **6 / 10 / 16 ms** (default `10 ms`, fractional ±0.15% crystal-drift matching, 1 ms unity deadband)
  - CoreAudio 64-frame `HALOutput` mixer: **1.33 ms** (adds **0 ms** to local Primary apps)
  - **Total Secondary → Beam:** **~46–56 ms** over Wi-Fi (**~42–50 ms** over Direct Ethernet)
- **Verified Live Stress Test:** 1.54 s continuous harmonic chord from Secondary → Primary: **`385 / 385` packets delivered (`0%` loss)**, **0 mid-stream dropouts** (`underruns: 1` strictly for clean end-of-clip fade-out).

## 3. `BeamLink` v2 Symmetrical Wire Protocol (Extended for Android Direct UDP)
Identical binary + JSON protocol implemented in `macos/BeamApp/BeamLinkEngine.swift`, `windows/BeamWin/Services/BeamLinkEngine.cs` + `BeamLinkCrypto.cs`, and `android/BeamPixel/.../BeamLinkUdpPacket.kt`. Every datagram on both ports is encrypted and authenticated with **AES-256-GCM** under a key derived from the shared pairing key `link_key` (same string on both computers and in BeamPixel's Settings, 16+ characters; 64 random hex characters recommended, e.g. `python3 -c "import secrets; print(secrets.token_hex(32))"`).

### Envelope (both ports)
- **Key:** `HMAC-SHA256(key = UTF-8(link_key trimmed), message = "BeamLink v2 AES-256-GCM")` → 32-byte AES key.
- **24-byte Little-Endian Header** (sent in clear, authenticated as GCM associated data):
  - Bytes `0..3`: Magic `"BLNK"` (`0x42, 0x4C, 0x4E, 0x4B`) on `:18422` audio, `"BLNC"` (`0x42, 0x4C, 0x4E, 0x43`) on `:18423` control
  - Byte `4`: Protocol version (`2`; the version field lets receivers tell v2 from legacy v1)
  - Byte `5`: Flags (audio only, `0` on control):
    - `0` = Desktop Peer interleaved `int16 LE` stereo PCM → fed to `ring` (must originate from allowlisted peer IP in `link_peer_ip` / `link_peer_ips`)
    - `1` = **Android Direct UDP** interleaved `int16 LE` stereo PCM → fed to `pixelRing` (must originate from allowlisted IP in `pixel_allowed_ips` / `pixel_lan_ip` / `pixel_tailscale_ip` / the optional file named by `pixel_bridge_config_path`; 3.5 s inactivity auto-timeout)
  - Bytes `6..7`: `frames` (`uint16 LE`, `192` frames = `4.0 ms` @ 48 kHz; `0` on control)
  - Bytes `8..19`: GCM nonce = sender id (8 random bytes, new each time a sender starts) + counter (`uint32 LE`, never repeats per sender id)
  - Bytes `20..23`: sender clock (`uint32 LE`, Unix seconds)
- **Payload:** GCM ciphertext (audio: `frames * 4` bytes interleaved `int16 LE` stereo at 48 kHz; control: UTF-8 JSON below), followed by the **16-byte GCM tag**.
- **Receiver checks, in order:** magic for the port, version `2`, source IP on the allowlist (no implicit `127.0.0.1`), timestamp within `±300 s` of the receiver's clock (keep both computers and the phone on network time), GCM tag, a sender id that is not the receiver's own (both directions share the key, so this drops the receiver's own packets reflected back), then a replay window per stream (peer audio, phone audio, control): a 64-counter sliding window per sender id, and a new sender id is accepted only with a newer timestamp than the current one (or after the current one has been silent for 300 s). Anything else is dropped silently.

- **Sockets:** both ports are bound exclusively (`SO_EXCLUSIVEADDRUSE` on Windows, no `SO_REUSEADDR`/`SO_REUSEPORT` on macOS), so no other process can co-bind them and race for datagrams. If a port is taken, BeamLink reports `BeamLink off · UDP :18422/:18423 is in use by another program` until the app is restarted.

### Audio Stream — `UDP :18422`
- **Packet Size:** `808 bytes` total (24 header + 768 ciphertext + 16 tag; safely below Tailscale's 1280 MTU — zero fragmentation)
- **Silence Gate:** Stops transmitting after `1.5 s` of `< 1e-4` peak silence; wakes immediately on first non-zero sample. Both macOS and Windows Host receivers tear down their output engine after `8 s` idle (lazy 0%-CPU standby) and wake instantaneously on first peer or Android packet.

### Compatibility and legacy v1
- v1 (`"BLNK"`, version `1`, 16-byte header `frames, seq, sr=48000`, plain PCM; plain JSON on `:18423`) had no authentication: anyone able to spoof an allowlisted source IP could inject audio and role commands, and anyone on the path could listen.
- v2 builds speak v2 only when `link_key` is set. With `link_key` empty BeamLink UDP stays off (status `BeamLink off · set link_key …`, `GET /beamlink` reports `link_protocol: "off"`), unless `link_allow_unauthenticated` is `true`, which keeps speaking v1 as a temporary bridge to a peer or phone that has not been upgraded yet (`link_protocol: "v1-unauthenticated"`). A v1 and a v2 device never interoperate: upgrade both computers and BeamPixel, set the same `link_key` everywhere, restart the apps.

### Control & Multi-Route RTT Probe — `UDP :18423` (UTF-8 JSON inside the sealed `BLNC` envelope, Peer-IP Allowlisted)
- **Heartbeat (1 Hz to all configured candidate peer IPs):**
  ```json
  {"t":"hb","peer":"studio-mac","has_spdif":true,"role":"host","mode":"auto","ts":1764200000000}
  ```
- **Pong (immediate echo to sender IP for RTT measurement):**
  ```json
  {"t":"pong","peer":"desk-pc","has_spdif":false,"role":"client","mode":"auto","echo_ts":1764200000000}
  ```
- **Remote Role Sync Command (sent across all reachable candidate routes):**
  ```json
  {"t":"cmd","cmd":"set_mode","value":"host|client|auto|off"}
  ```
- **BeamLink Off:** a computer whose `mode` is `off` keeps answering heartbeats (so the peer still shows it online) but advertises `has_spdif: false` and `role: "idle"`, and receivers treat a peer advertising `mode: "off"` as not receiving. Switching a computer to Off sends the peer `set_mode` `auto` so it re-evaluates at once, unless that peer is itself in `host` or `off` mode.
- **Auto Role Negotiation (`mode == "auto"`):**
  - Local `has_spdif == true` → `host` (Receiver only)
  - Else if `link_allow_remote_capture` is `true` and the peer is online (`< 6.5 s` since last pong/hb), its advertised `mode` is not `off`, and `(peer_has_spdif || peer_role == "host")` → `client` (Sender only)
  - A computer in `client` mode also stays `idle` while the peer reports `mode: "off"` (status `<peer> has BeamLink off`).
  - Else → `idle` (never sends and receives simultaneously — zero feedback loops). With `link_allow_remote_capture` off (the default) the status line says the peer is Primary and the user chooses Secondary to send audio.
- **Capture consent:** `client` captures all audio the computer plays, so a received `set_mode` with `value: "client"` is applied only when `link_allow_remote_capture` is `true`; otherwise it is refused and the status line reports the request. `host`, `auto` and `off` requests are applied as before. Agent `beam_link` calls that would start `client` return `capture_needs_user` under the same rule, and every start of `client` raises a desktop notification.

### Local HTTP Stream, Control & Embedded MCP Server — `TCP :18420`
- **Fixed port, exclusive bind:** every client (CLIs, MCP configs, `mcp/sonos_beam_mcp.py`, BeamPixel) uses `18420`, so the server never moves to another port. It binds exclusively (`SO_EXCLUSIVEADDRUSE` on Windows; no `SO_REUSEPORT` on macOS), so no other process can co-bind it. If the port is taken, the app shows a red banner in the window (tray tooltip on Windows, AI Agent card on macOS), logs the reason and retries every 5 s.
- **Connection deadlines:** the whole request must arrive within 15 s; a control response must be sent within 15 s, each media chunk within 10 min (a paused speaker stops reading), and each SSE write within 5 s. Accept errors back off (up to 2 s) instead of spinning.
- **Size and connection caps:** headers up to 16 KB (`431` otherwise), bodies up to 256 KB (`413`; a malformed `Content-Length` gets `400`), at most 64 concurrent connections on Windows and 48 on macOS, and 16 per non-loopback address; connections over a cap are closed at once. Integer tool arguments must be finite and within ±1,000,000 (`{"value": 1e300}` is refused, never converted); the Python stdio server answers malformed requests with JSON-RPC errors and keeps running.
- Serves lossless files (`FLAC/WAV/ALAC/AIFF/MP3/OGG`) and in-memory Chime/TTS WAV with `HTTP 206 Partial Content` byte-range support for Sonos `AVTransport`: single `N-M`, open-ended `N-` and suffix `-N` ranges (RFC 9110), `416` with `Content-Range: bytes */<size>` when the first byte is past the end, and the full file (`200`) for multi-range or malformed `Range` headers.
  - Media is published only from the app window (drag and drop / Choose File) or the CLI, never by agents: `beam_announce` has no `push_file` action.
  - Each item gets a one-off URL `/media/<32 hex chars>.<ext>` (128-bit random key). It is answered only for the speaker it was pushed to and for loopback (everyone else gets `404`), only audio extensions are accepted, and it is dropped when playback returns to Optical TV, after 4 newer files / 8 newer clips, or after an idle timeout (4 h files, 10 min Chime/TTS).
- **Embedded Streamable HTTP MCP (`POST /mcp`, `DELETE /mcp`; `GET /mcp` is 405 because the server opens no server-to-client SSE stream, and endpoint metadata is in `/.well-known/agent.json`):** Full JSON-RPC 2.0 MCP implementation (`2024-11-05`..`2026-01-26`) inside both `Beam.app` (`BeamAgentServer.swift`) and `BeamWin` (`BeamAgentServer.cs`) with 10 annotated tools, 4 live resources (`beam://status`, `beam://devices`, `beam://link`, `beam://config`), 4 prompts, structured outputs, and `agent_max_volume` safety enforcement.
- **Unified REST API + OpenAPI 3.1 + Live SSE:** `GET /api/v1/{status|devices|config}`, `GET /api/v1/events` (real-time `text/event-stream` status push with 20 s keep-alive pings, max 16 concurrent clients), `POST /api/v1/{tool/<name>|sonos/volume|sonos/dsp|sonos/discover|sonos/hardware|audio/route|link|android|announce|scene}`, `GET /openapi.json`, and `GET /.well-known/agent.json`.
- **Truthful tool results:** every Sonos client (C#, Swift, Python) parses the HTTP status line and treats anything but `2xx` as a failure, and a read timeout is an error, never a short body. A UPnP SOAP fault becomes `{"ok": false, "error": "sonos_soap_failed", "action", "http_status", "upnp_error", "upnp_error_description"}`, a speaker that does not answer becomes `sonos_unreachable`, and a JSON argument of the wrong type becomes `invalid_argument`. `beam_scene` runs every step, lists them in `steps` and is `ok` only when all of them succeeded (`scene_step_failed` otherwise). REST tool routes answer `502` for speaker failures, `500` for an internal error and `400` for other refusals; no request ends in a dropped connection, and `BeamWin.exe --mcp` answers a failing standalone request with JSON-RPC `-32603` and keeps running.
- **Failed commands reach the user:** the window, menu bar and Pixel app roll an optimistic control back when the speaker refuses or does not answer, and show a short banner (a toast on Android). The last 20 failures, from the apps and agents alike, are kept in memory and appear as `recent_speaker_errors` in `beam_status` / `beam://status`.
- **Request checks on every route:** `Host:` must name this machine (IP literal, `localhost`, own host name, `<name>.local` or `<name>.<tailnet>.ts.net`, else `403 host_not_allowed`), browser `Sec-Fetch-Site: cross-site|same-site` is refused (`403 cross_site_forbidden`), and every state-changing route is `POST` only (`405` otherwise).
- **Per-install local secret:** on first start the app writes 256 random bits as hex to `local-token` next to `config.json` (`0600` on macOS, current-user-only DACL on Windows). Every control route requires `Authorization: Bearer <local secret>` from loopback too (`401 local_token_required` otherwise); only `/openapi.json` and `/.well-known/agent.json` are readable from loopback without it. The CLIs, `BeamWin.exe --mcp` and `mcp/sonos_beam_mcp.py` read the file and send it only to loopback. Before sending it they check that the server holds the same secret: `GET /local-proof` with `X-Beam-Challenge: <32 random hex>` returns `{"proof": HMAC-SHA256(key = secret as ASCII hex, "sonos-beam-server-proof:" + challenge)}`, answered only on loopback-to-loopback connections. A process that squats on `:18420` while the app is not running cannot answer it and never receives the secret (`server_proof_failed`; the stdio MCP proxies fall back to standalone mode).
- **Agent Security Model:** Loopback holders of the local secret by default, browser `Origin:` header CSRF rejection (`403`), optional `Authorization: Bearer <agent_remote_token>` for LAN/Tailscale remote agents, instant kill switch (`agent_mcp_enabled`), and automatic redaction of tokens in `beam://config`.
- `GET /beamlink`: live JSON telemetry (`active_role`, `peer_online`, `local_has_spdif`, `route_ip`, `route_label`, `rtt_ms`, `current_buffer_ms`, `packets_rx`, `packets_tx`, `underruns`, `rx_rms`, `tx_rms`, `virtual_cable_ready`, `pixel_direct_udp_active`, `pixel_direct_udp_ip`, `pixel_direct_udp_packets`, `status_detail`, ...) with `Cache-Control: no-store`. The full field list, types and rounding are in [`docs/schemas/beamlink-status.schema.json`](schemas/beamlink-status.schema.json), and `GET /pixel-audio` is in [`pixel-audio-status.schema.json`](schemas/pixel-audio-status.schema.json); both desktops emit the same names, and `tests/test_status_contract.py` checks the C# and Swift emitters and BeamPixel's reader against them. `blackhole_ready` (macOS only) is a deprecated alias of `virtual_cable_ready`. BeamPixel probes every configured desktop address and picks, in order: the preferred host from Settings (`mac` / `windows` match the address field it came from, any other value matches `local_peer`), a host already streaming phone audio, the BeamLink Primary, a host with `local_has_spdif`, LAN over Tailscale, lowest round trip. Answered only for loopback with the local secret, the Android companion (`pixel_allowed_ips` or `X-Beam-Token: <pixel_control_token>`) or `Authorization: Bearer <agent_remote_token>` while `agent_mcp_enabled` is on; otherwise `401` / `403 unauthorized`.
- `POST /beamlink/{swap|mode/<m>|output/<follow|spdif>}`: **loopback with the local secret only**, rejects browser `Origin:` header (`403 browser_origin_forbidden`).
- BeamWin only: `GET /keepalive` (`{"ok", "running", "wanted"}`) and `POST /keepalive/{on|off|toggle}` for `BeamWin.exe --keepalive`: **loopback with the local secret only**, like `/beamlink/*`; `on` without a connected S/PDIF adapter answers `409` with `error: keepalive_unavailable`. Not an agent route (agents use `beam_audio_route`), so the agent kill switch does not turn it off. On macOS the CLI runs its own keep-alive helper instead.
- `GET /pixel-audio` (status) and `POST /pixel-audio/{start|beam|stop|toggle|gain/<v>|mute/<m>|buffer/<35|50|80>|dup/<m>}` (`GET` on these returns `405`):
  - Authorized for loopback with the local secret OR allowlisted phone IPs other than `127.0.0.1` (`pixel_allowed_ips` / `pixel_lan_ip` / `pixel_tailscale_ip` / the optional file named by `pixel_bridge_config_path`) — or constant-time `X-Beam-Token` when `pixel_control_token` is set. Tokens are read from headers only (no `?token=`), and from loopback and Tailscale (`100.64.0.0/10`) only unless `allow_lan_tokens` is `true`; a token from a plain-LAN address gets `403 token_refused_on_lan`. BeamPixel sends the token only to Tailscale IPs unless its LAN opt-in is ticked.
  - Rejects browser `Origin:` headers on all control endpoints (CSRF / DNS-rebinding defense).
  - `/pixel-audio/beam` pins Host output to USB SPDIF (`Beam`), starts Android raw PCM streaming, and switches Sonos Beam to Optical TV.

## 4. Platform-Specific Engineering Findings & Workarounds
1. **Sonos Beam Gen 2 (`S31`) UPnP Quirks:**
   - Rejects `GetVolumeDB` / `SetVolumeDB` (`HTTP 500`); hardware amp supports integer `0..100` (`1%` steps).
   - Keep `AutoplayVolume` non-zero (e.g. `14`, `UseAutoplayVolume = 0`) so returning to `x-sonos-htastream:<rincon>:spdif` never resets volume to `0%`.
   - Decode RFC 7230 HTTP/1.1 chunked transfer-encoding responses in both UPnP clients for firmware versions that chunk `/status/zp` or SOAP payloads.
2. **Windows NAudio `WasapiLoopbackCapture` 50 ms Sleep Bug:**
   - Stock `new WasapiLoopbackCapture(dev)` hardcodes `audioBufferMillisecondsLength = 100` (`Thread.Sleep(50)`), causing 50 ms bursts and receiver underruns.
   - Fixed by subclassing `WasapiCapture` (`LowLatencyLoopbackCapture`) with `audioBufferMillisecondsLength: 8` + `winmm.dll` `timeBeginPeriod(1)` → **4 ms** capture cadence.
3. **Windows `OpticalKeepAlive` & `VB-Cable` Unity Volume:**
   - Never fall back to `WAVE_MAPPER` in `OpticalKeepAlive` (would accidentally open Headphones/Speakers when USB SPDIF is detached). The waveOut device is the one whose driver-reported instance ID equals the S/PDIF endpoint ID from `WindowsAudioHelper.Inspect` (name prefix only as a fallback; never a loose word such as "digital").
   - Same lifecycle as macOS: switching it on with no adapter fails (`keepalive_unavailable` for agents, a status note in the window) and nothing is remembered; while it is wanted, every audio-state refresh calls `Reconcile`, which stops it when the adapter is gone or replaced and starts it again when the adapter is back (at most every 10 s after a failure). A waveOut error or no buffer finishing for 3 s ends the worker, so it never shows as running while playing nowhere. The CLI helper `spdif_keepalive.c` exits with status 3 when its device stops being alive.
   - `WindowsAudioHelper.SetDeviceUnityVolume` forces `CABLE Input` to 100% unmuted on Client start (1:1 with macOS BlackHole unity volume).
4. **Windows WPF Stability & Bindings:**
   - `RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly` prevents silent UI freezes after GPU driver TDR resets.
   - `RangeBase.ValueProperty` defaults to `Mode=TwoWay`, throwing `InvalidOperationException` on read-only ViewModel properties (`LinkMeterValue`). Explicitly bind `Mode=OneWay`.
5. **Windows `VolumeKeyHook` Stability:**
   - Runs `WH_KEYBOARD_LL` on a dedicated STA background thread with its own Win32 `GetMessageW` loop so WPF UI stalls never trigger Windows `LowLevelHooksTimeout` silent unhooking.
6. **macOS SwiftUI CLT `swiftc`:**
   - Standalone CLI `swiftc` builds without Xcode project macros keep all UI state as `@Published` on `@MainActor final class BeamViewModel: ObservableObject` (zero `@State` macro dependencies).
   - Borderless `NSPanel` with rounded glass surface avoids `NSPopover` top clipping with auto-hidden menu bars.
   - Parallelized all 17 UPnP SOAP refresh calls via `DispatchGroup` + thread-safe `SonosPollBox` (drops full-poll latency from ~350 ms to <40 ms).
7. **macOS Global Volume Keys vs Display Utilities (e.g. BetterDisplay):**
   - Full-access `CGEventTap` utilities can intercept and drop `SOUND_UP`/`SOUND_DOWN`/`MUTE` on display/KVM re-initialization.
   - `Beam.app` installs its own head-inserted `CGEventTap` on NX_SYSDEFINED volume keys (`VolumeKeyTap.swift`, needs Accessibility permission), gated like Windows on `capture_volume_keys`, speaker online and `!isLocalOutputVolumeActive`, and re-enables the tap when macOS disables it for a timeout. Auto-Mute on Sleep observes `NSWorkspace.willSleepNotification` / `didWakeNotification` and `com.apple.screenIsLocked` / `screenIsUnlocked`, unmuting only what it muted and only after unlock.
   - Disable third-party audio-key interception (keeping display brightness control intact). The optional Hammerspoon script (`macos/hammerspoon/sonos-beam-ctrl.lua`) offers the same with `appWatcher`/`screenWatcher`/`sleepWatcher` re-arming and `us.thisness.beam.configChanged` live toggle syncing; it stands aside while `Beam.app` is running.
8. **Android 14+ (`BeamPixel`) MediaProjection & Quick Settings Constraints:**
   - Android 14+ requires `startForeground(..., FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION)` **before** calling `MediaProjectionManager.getMediaProjection()`.
   - Android 14+ requires `TileService.startActivityAndCollapse(PendingIntent)` when launching consent from a Quick Settings tile.
   - Host Bridge mode needs **zero runtime permissions** and works from the lock screen or any foreground app with zero consent dialogs because capture happens over USB or Wireless ADB on the desktop host.

## 5. Shared Predicates (one rule, every platform)

### Output device roles
Which local output is the **S/PDIF adapter** that feeds the Beam (`spdif`), the computer's **speakers** and its **headphones** decides the Beam / Mac / PC / Phones buttons, where the volume keys go, BeamLink's Auto role and `has_spdif`, Auto-Pull Peer and Auto Pixel. One implementation per platform: `windows/BeamWin/Services/DeviceRoles.cs`, `macos/BeamApp/DeviceRoles.swift`, `DeviceRolePolicy` in `macos/cli/sonos-beam`. Each device gets exactly one role, decided in this order:

| Step | Rule | Result |
|---|---|---|
| 1 | Device ID (Windows endpoint ID, CoreAudio UID) equals `device_role_spdif` / `device_role_speakers`, or is in `device_role_headphones` (case-insensitive) | that role |
| 2 | Name matches the built-in `virtual` list (BlackHole, VB-Cable, Voicemeeter, …) | `virtual` |
| 3 | Name matches the built-in `hands_free` list (Bluetooth HFP endpoints) | `hands_free` |
| 4 | `device_role_spdif` is empty and the name matches `spdif_device_match` | `spdif` |
| 5 | Name matches `headphones_device_match` | `headphones` |
| 6 | `device_role_speakers` is empty and the name matches `speakers_device_match` | `speakers` |
| 7 | anything else | `other` |

Patterns are case-insensitive regular expressions searched anywhere in the name; an entry that is not a valid expression is matched as plain text. An empty pattern key means the built-in list in [`config/device-patterns.json`](../config/device-patterns.json) (S/PDIF: `spdif`, `s/pdif`, `optical`, `toslink`; deliberately not `digital audio`, so an HDMI output named "Digital Audio (HDMI)" is never taken for the Beam). Pinning the S/PDIF adapter or the speakers turns name matching off for that role; pinned headphones add to the name matches. The first `spdif` device is the Beam output; on Windows the first `speakers` device (else the first ordinary output) is PC Speakers, and on macOS the built-in output stands in when no speakers match; the selected, then a pinned, then the first `headphones` device is Phones. Pin from the output picker (**Device roles** in BeamWin's ▾ menu, **Device Roles** in Beam.app's output menu) or set the keys by hand; `BeamWin.exe --devices` and `sonos-beam devices` list every output with its ID and role. [`tests/fixtures/device-roles.json`](../tests/fixtures/device-roles.json) holds shared cases that `tests/test_device_roles.py` runs through all three implementations (BeamWin via `--devices classify`, Swift via `macos/tests/device-roles-tool`).

### Speaker online
The speaker counts as **online** only when `GET http://<beam_ip>:1400/status/zp` answers with a document containing `<ZPSupportInfo` (case-insensitive). Any other answer on `:1400` (a router page, another device, an HTTP error) is offline, and `beam_set_ip` refuses such an address with `no_sonos_at_ip`. Same test in BeamWin (`SonosUpnpClient.PollSnapshotAsync`), Beam.app (`SonosUPnPClient.isZonePlayerStatus`), BeamPixel (`SonosXmlParser.isZonePlayerStatus`) and `mcp/sonos_beam_mcp.py`.

### Switch to optical
Switching the Beam to the TV input means: `BecomeCoordinatorOfStandaloneGroup` (where the platform ungroups), `SetAVTransportURI` to `x-sonos-htastream:<RINCON>:spdif`, then `Play`. Mute and Dialog Sync (`AudioDelay`) are left as the user set them by BeamWin, Beam.app, BeamPixel, the agent tools and auto-return. The one exception is the CLI's `sonos-beam tv` command, a deliberate full reset to the TV input, which also unmutes and sets Dialog Sync to 0.

### Direct Ethernet
An address is **Direct Ethernet** when it is IPv4 link-local (`169.254.0.0/16`) or inside `direct_link_cidr` (empty by default). BeamWin: `NetRoutes.IsDirectLink`; Beam.app: `SonosDiscovery.isDirectLink`. Sonos requests on macOS are bound to the interface whose own subnet holds the speaker (`SonosDiscovery.onLinkInterface`, `_iface_for_ip` in the CLI), never to a fixed interface name.
