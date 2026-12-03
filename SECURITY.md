# Security Policy

## Local-First Security Architecture

**Sonos Beam Control Suite (`sonos-beam`)** is designed to operate with **zero cloud dependencies**. All Sonos UPnP/SOAP traffic (`:1400`), BeamLink dual-PC raw-PCM audio/control packets (`UDP :18422` / `:18423`), Android audio bridge control, and AI-agent MCP / REST / OpenAPI / SSE endpoints (`TCP :18420`) remain strictly on localhost or your private local/Tailscale network.

### Built-In Guardrails

1. **Loopback-Only MCP & REST Plane by Default (`127.0.0.1:18420`):**
   - `/mcp`, `/api/v1/*`, `/openapi.json`, `/.well-known/agent.json`, and `/api/v1/events` accept loopback (`127.0.0.1`) requests only unless you explicitly configure a non-empty `agent_remote_token` in `~/.config/sonos-beam/config.json`.
   - BeamLink role-control routes remain strictly loopback-only (`127.0.0.1`).
   - `GET /beamlink` telemetry (peer names, peer and phone IPs, playback activity) is answered only for loopback, the Android companion (same `pixel_allowed_ips` / `pixel_control_token` check as `/pixel-audio`) or an `agent_remote_token` holder; anyone else gets `403 unauthorized`.
   - The listener itself binds all interfaces because the Sonos speaker (media), BeamLink peers and the phone must reach it; every route on it is gated by source and/or token as described here.
2. **Browser CSRF / DNS-Rebinding Protection:**
   - All control endpoints on `TCP :18420` reject requests carrying a browser `Origin:` header with `403 Forbidden` (`browser_origin_forbidden`) and return `Cache-Control: no-store`.
   - Every route that changes state (`/beamlink/*`, `/pixel-audio/*` other than the bare status, `/mcp`, `POST /api/v1/*`) accepts `POST` only; `GET` returns `405`. A cross-site `<img>` or link (which carries no `Origin:`) can no longer start phone capture or change the BeamLink role.
   - Every request on `:18420`, media included, must carry a `Host:` that names this machine (an IP literal, `localhost`, the machine's own host name or `<name>.local` / `<name>.<tailnet>.ts.net`); anything else gets `403 host_not_allowed`, which stops DNS-rebinding pages from reading status or media.
   - Requests a browser marks as `Sec-Fetch-Site: cross-site` or `same-site` get `403 cross_site_forbidden`.
3. **Constant-Time Token Authentication & Automatic Secret Redaction:**
   - Optional remote MCP/REST access requires a constant-time `Authorization: Bearer <agent_remote_token>` match.
   - Android remote control on `:18420` requires either an allowlisted IP (`pixel_allowed_ips`) or a constant-time `X-Beam-Token` (`pixel_control_token`) match.
   - `beam://config` and `GET /api/v1/config` automatically redact `agent_remote_token` and `pixel_control_token`.
4. **Master Kill Switch & Agent Volume Ceiling:**
   - `"agent_mcp_enabled": false` (also togglable 1-click in the **Hardware** tab) immediately disables `/mcp` and `/api/v1/*` with `503 Service Unavailable`.
   - `"agent_max_volume"` (default `50%`, adjustable via the **Max Agent Vol** slider in the **Hardware** tab) enforces a hard upper bound on AI-agent volume mutations unless `"force": true` is explicitly passed.
5. **Local File Push Is User-Only, Media URLs Are Unguessable:**
   - Pushing a local audio file is possible only from the app window (drag and drop / **Choose File**) and the CLI. The MCP/REST `beam_announce` tool offers `chime` and `tts` only; `push_file` is rejected with `push_file_not_available`.
   - Media for the speaker is served from `TCP :18420` under one-off `/media/<128-bit random>.<ext>` URLs, only to the speaker it was pushed to and to loopback, only for audio file types, and only until playback ends or the entry times out.
6. **Strict UDP Peer IP Allowlists:**
   - `UDP :18422` (audio) and `UDP :18423` (control/RTT) silently drop packets from any IP address not present in your configured `link_peer_ips` / `link_peer_ip` / `pixel_allowed_ips`.
7. **LAN-Controlled Names Are Cleaned and Labelled:**
   - Sonos room and model names, BeamLink peer names and roles, and audio device names can be set by other hosts on the LAN. Before they reach the UI, the config or AI agents they are cut to 64 characters and stripped of control, invisible-formatting and markup characters; agent status, resources and SSE events carry an `untrusted_text` note telling agents to treat them as data.
8. **Externalized Runtime Config & Zero-PII Hygiene:**
   - Speaker IPs, Sonos UDNs (`beam_rincon`), peer routes, device serials, and tokens live strictly outside the repository in `~/.config/sonos-beam/config.json`.

## Reporting a Vulnerability

If you discover a security vulnerability in `sonos-beam` (such as an authentication bypass, CSRF bypass, UDP allowlist bypass, command injection, or credential leak):

1. **Do not** open a public GitHub issue with exploit details.
2. Report it privately via [GitHub Security Advisories](https://github.com/mischa-thisness/sonos-beam/security/advisories/new) on `mischa-thisness/sonos-beam`.
3. Include reproduction steps, affected component (`Beam.app`, `BeamWin`, `BeamPixel`, `mcp/sonos_beam_mcp.py`, or CLI helpers), and impact assessment.

We aim to acknowledge reports within 72 hours and publish a coordinated fix promptly.
