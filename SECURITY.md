# Security Policy

## Local-First Security Architecture

**Sonos Beam Control Suite (`sonos-beam`)** is designed to operate with **zero cloud dependencies**. All Sonos UPnP/SOAP traffic (`:1400`), BeamLink dual-PC raw-PCM audio/control packets (`UDP :18422` / `:18423`), Android audio bridge control, and AI-agent MCP / REST / OpenAPI / SSE endpoints (`TCP :18420`) remain strictly on localhost or your private local/Tailscale network.

### Built-In Guardrails

1. **Per-Install Local Secret, Loopback-Only MCP & REST Plane by Default (`127.0.0.1:18420`):**
   - Loopback alone is not trusted: other OS users on the same machine, local tools and container port proxies also arrive from `127.0.0.1`. On first start Beam.app / BeamWin create a random 256-bit secret in `local-token` next to `config.json` (`~/.config/sonos-beam/local-token`; mode `0600` on macOS, a DACL that grants only the current user on Windows). Every control route requires it as `Authorization: Bearer <secret>`, loopback included; without it loopback callers get `401 local_token_required`. Only `/openapi.json` and `/.well-known/agent.json` stay readable from loopback without it.
   - The bundled clients read the file themselves: the macOS `sonos-beam` CLI (and therefore the Raycast scripts), the BeamWin CLI and `BeamWin.exe --mcp`, and `mcp/sonos_beam_mcp.py`. They never send it anywhere but loopback. `--mcp-config http|vscode` prints a client config with the header filled in; other HTTP clients must add the header by hand. To rotate the secret, quit the app, delete `local-token` and start the app again.
   - `/mcp`, `/api/v1/*` and `/api/v1/events` accept loopback holders of the local secret, or remote callers only when you explicitly configure a non-empty `agent_remote_token` in `~/.config/sonos-beam/config.json`.
   - BeamLink role-control routes (`/beamlink/*`) accept loopback holders of the local secret only; agent and phone tokens never reach them.
   - `/pixel-audio/*` accepts loopback holders of the local secret or the Android companion (`pixel_allowed_ips` / `pixel_control_token`). The `127.0.0.1` entry in the phone allowlist (used by the local adb bridge) no longer authorizes HTTP requests.
   - `GET /beamlink` telemetry (peer names, peer and phone IPs, playback activity) is answered only for loopback holders of the local secret, the Android companion (same `pixel_allowed_ips` / `pixel_control_token` check as `/pixel-audio`) or an `agent_remote_token` holder while the agent kill switch is on; anyone else gets `401` / `403`.
   - The listener itself binds all interfaces because the Sonos speaker (media), BeamLink peers and the phone must reach it; every route on it is gated by source and/or token as described here.
2. **Browser CSRF / DNS-Rebinding Protection:**
   - All control endpoints on `TCP :18420` reject requests carrying a browser `Origin:` header with `403 Forbidden` (`browser_origin_forbidden`) and return `Cache-Control: no-store`.
   - Every route that changes state (`/beamlink/*`, `/pixel-audio/*` other than the bare status, `/mcp`, `POST /api/v1/*`) accepts `POST` only; `GET` returns `405`. A cross-site `<img>` or link (which carries no `Origin:`) can no longer start phone capture or change the BeamLink role.
   - Every request on `:18420`, media included, must carry a `Host:` that names this machine (an IP literal, `localhost`, the machine's own host name or `<name>.local` / `<name>.<tailnet>.ts.net`); anything else gets `403 host_not_allowed`, which stops DNS-rebinding pages from reading status or media.
   - Requests a browser marks as `Sec-Fetch-Site: cross-site` or `same-site` get `403 cross_site_forbidden`.
3. **Constant-Time Token Authentication & Automatic Secret Redaction:**
   - Optional remote MCP/REST access requires a constant-time `Authorization: Bearer <agent_remote_token>` match.
   - Android remote control on `:18420` requires either an allowlisted IP (`pixel_allowed_ips`) or a constant-time `X-Beam-Token` (`pixel_control_token`) match.
   - Tokens are accepted in headers only, never in the query string (`?token=` is ignored), and each header carries one kind: `X-Beam-Token` only the phone's `pixel_control_token`, `Authorization: Bearer` only the local secret or `agent_remote_token`.
   - `:18420` is plain HTTP, so a token sent over the LAN can be read by anyone on the path. Remote tokens therefore count only from loopback and Tailscale addresses (`100.64.0.0/10`, `fd7a:115c:a1e0::/48`); from a plain-LAN address they are refused with `403 token_refused_on_lan`. Set `"allow_lan_tokens": true` to accept them on the LAN anyway (the earlier behaviour). The phone's IP allowlist without a token keeps working on the LAN.
   - The clients follow the same rule: BeamPixel sends `X-Beam-Token` only to Tailscale IPs unless **Also send the token to LAN hosts** is ticked in its settings, and `mcp/sonos_beam_mcp.py` / `BeamWin.exe --mcp` send `SONOS_BEAM_TOKEN` only over HTTPS, to loopback or to Tailscale unless `SONOS_BEAM_ALLOW_LAN_TOKEN=1`.
   - `beam://config` and `GET /api/v1/config` automatically redact `agent_remote_token` and `pixel_control_token`.
4. **Master Kill Switch & Agent Volume Ceiling:**
   - `"agent_mcp_enabled": false` (also togglable 1-click in the **Hardware** tab) immediately disables `/mcp` and `/api/v1/*` with `503 Service Unavailable` and withdraws `agent_remote_token` access to `GET /beamlink`, so no agent credential reaches any route while it is off. The stdio servers (`mcp/sonos_beam_mcp.py`, `BeamWin.exe --mcp`) enforce it as well when the desktop app is closed and they talk to the speaker directly: every tool call returns `agent_mcp_disabled`. `/beamlink/*` and `/pixel-audio/*` are not agent routes: they serve your own CLI, Raycast scripts and phone, need the local secret or the phone's credentials, and keep working with the kill switch off. An agent running as your own OS user can read `local-token` just as it can read `config.json`; the kill switch does not contain such an agent.
   - `"agent_max_volume"` (default `50%`, adjustable via the **Max Agent Vol** slider in the **Hardware** tab) enforces a hard upper bound on AI-agent volume increases. Agents cannot lift it (the former `force` argument is gone and ignored if sent); only the user raises it. `"agent_max_local_volume"` (default `35%`) applies a lower bound to headphones and computer speakers (`target: "local"`). Turning an audible volume down is always allowed; unmuting an output whose stored volume is above the ceiling first lowers it to the ceiling.
   - Every state-changing tool is annotated `destructiveHint: true` (`openWorldHint: true` for LAN discovery, BeamLink and the phone bridge), so MCP clients that auto-approve harmless tools still ask first. Agent mix gain is capped at 100%.
5. **Local File Push Is User-Only, Media URLs Are Unguessable:**
   - Pushing a local audio file is possible only from the app window (drag and drop / **Choose File**) and the CLI. The MCP/REST `beam_announce` tool offers `chime` and `tts` only; `push_file` is rejected with `push_file_not_available`.
   - Media for the speaker is served from `TCP :18420` under one-off `/media/<128-bit random>.<ext>` URLs, only to the speaker it was pushed to and to loopback, only for audio file types, and only until playback ends or the entry times out.
6. **Strict UDP Peer IP Allowlists:**
   - `UDP :18422` (audio) and `UDP :18423` (control/RTT) silently drop packets from any IP address not present in your configured `link_peer_ips` / `link_peer_ip` / `pixel_allowed_ips`.
7. **BeamLink Audio Capture Needs You (Data Flows):**
   - What leaves the computer: in **Secondary (client)** role BeamWin sends everything Windows plays (VB-Cable made the default output at unity volume, or WASAPI loopback of the default output, meeting audio included) and Beam.app sends everything played to BlackHole 2ch, as 48 kHz PCM to the peer on `UDP :18422`. In **Primary (host)** role nothing is captured; peer and phone audio is received and played. BeamPixel's Direct UDP mode sends the phone's media, game and unknown-usage playback (Android `AudioPlaybackCapture`, started only after Android's own screen-cast consent and shown by its ongoing notification) to the chosen desktop on `UDP :18422`. The adb bridge carries phone audio over USB or Wireless ADB, not BeamLink UDP.
   - Who can start capture: only you, by choosing **Secondary** in the app, the CLI or Raycast (`/beamlink/*` needs the local secret). Unless `"link_allow_remote_capture": true` is set, `Auto` mode never turns into Secondary because the peer reports `has_spdif` or `role: host`, a peer's `set_mode client` request (Swap Roles on the other computer) is refused, and the MCP/REST `beam_link` tool returns `capture_needs_user` for `set_mode client`, `configure` with `mode: client` and a `swap` that would make this computer the sender.
   - Visibility: every start of Secondary raises a notification (Windows notification from the tray icon; macOS notification once Beam is allowed to post them, in addition to macOS's own microphone-in-use indicator for the BlackHole input), and the tray / menu bar tooltip starts with `Sending … audio → <peer>` for as long as capture runs.
8. **LAN-Controlled Names Are Cleaned and Labelled:**
   - Sonos room and model names, BeamLink peer names and roles, and audio device names can be set by other hosts on the LAN. Before they reach the UI, the config or AI agents they are cut to 64 characters and stripped of control, invisible-formatting and markup characters; agent status, resources and SSE events carry an `untrusted_text` note telling agents to treat them as data.
9. **Externalized Runtime Config & Zero-PII Hygiene:**
   - Speaker IPs, Sonos UDNs (`beam_rincon`), peer routes, device serials, and tokens live strictly outside the repository in `~/.config/sonos-beam/config.json`.

## Reporting a Vulnerability

If you discover a security vulnerability in `sonos-beam` (such as an authentication bypass, CSRF bypass, UDP allowlist bypass, command injection, or credential leak):

1. **Do not** open a public GitHub issue with exploit details.
2. Report it privately via [GitHub Security Advisories](https://github.com/mischa-thisness/sonos-beam/security/advisories/new) on `mischa-thisness/sonos-beam`.
3. Include reproduction steps, affected component (`Beam.app`, `BeamWin`, `BeamPixel`, `mcp/sonos_beam_mcp.py`, or CLI helpers), and impact assessment.

We aim to acknowledge reports within 72 hours and publish a coordinated fix promptly.
