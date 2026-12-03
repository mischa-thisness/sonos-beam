# MCP & AI Agent Integration (`sonos-beam` v1.5.0)

`sonos-beam` ships as a **first-class, AI-agent-native audio platform** with zero cloud dependencies. Whenever `Beam.app` (macOS) or `BeamWin.exe` (Windows) is running, it exposes:

- **Embedded Streamable HTTP MCP:** `POST http://127.0.0.1:18420/mcp` (zero runtime dependencies)
- **Universal Stdio MCP:** `python3 mcp/sonos_beam_mcp.py` (macOS / Windows / Linux, zero pip packages, with standalone UPnP fallback when the GUI app is closed) or native `BeamWin.exe --mcp` (Windows, zero Python needed)
- **Local REST API v1 + OpenAPI 3.1:** `GET http://127.0.0.1:18420/openapi.json` & `/api/v1/*`
- **Live Server-Sent Events (SSE):** `GET http://127.0.0.1:18420/api/v1/events`
- **Agent Discovery Manifest:** `GET http://127.0.0.1:18420/.well-known/agent.json`

---

## 1-Step Client Setup

### Option A — Streamable HTTP MCP (Recommended: Zero Dependencies)
Works with **Antigravity, Cursor, Claude Code, Codex, Windsurf, OpenAI Agents SDK**:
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
**VS Code (`.vscode/mcp.json`):**
```json
{
  "servers": {
    "sonos-beam": {
      "type": "http",
      "url": "http://127.0.0.1:18420/mcp",
      "headers": { "Authorization": "Bearer <contents of ~/.config/sonos-beam/local-token>" }
    }
  }
}
```
*(You can also click **Copy MCP Config** inside the **Hardware** tab of `Beam.app` or `BeamWin`, or run `sonos-beam mcp-config` / `BeamWin.exe --mcp-config` / `python3 mcp/sonos_beam_mcp.py --print-config http`; these fill in the local secret.)*

The desktop app creates the per-install secret `local-token` next to `config.json` on first start. Every control route requires it, loopback included; without it you get `401 local_token_required`. The stdio servers below read it by themselves and send it only to loopback.

### Option B — Stdio MCP (Claude Desktop / Headless / Offline Fallback)
Cross-platform Python 3 stdlib (zero pip installs):
```json
{
  "mcpServers": {
    "sonos-beam": {
      "command": "python3",
      "args": ["/absolute/path/to/sonos-beam/mcp/sonos_beam_mcp.py"]
    }
  }
}
```
Windows native (zero Python required):
```json
{
  "mcpServers": {
    "sonos-beam": {
      "command": "C:\\path\\to\\BeamWin.exe",
      "args": ["--mcp"]
    }
  }
}
```

---

## MCP Capabilities

### 10 Tools (with MCP Annotations & Structured Outputs)
| Tool | Read-Only | What It Controls |
|---|---|---|
| `beam_status` | Yes | Complete live snapshot: Sonos + OS audio outputs + BeamLink + Android + safety caps |
| `beam_discover` | No | SSDP + LAN scan for Sonos speakers, or pin a speaker via `set_ip` (IPv4 literal on the local network: private, link-local or this computer's subnet; host names are refused). Without `pin` only the configured speaker (`beam_rincon`) is followed to a new IP; `pin: true` pins the best match, `pin: false` only lists |
| `beam_volume` | No | Context-aware (`active` / `beam` / `local`) get/set/step/ramp/mute (enforces `agent_max_volume`) |
| `beam_eq_and_dsp` | No | Presets (`flat`, `music`, `cinema`, `night`, `voice`) or batch Bass/Treble/Height/Dialog/Loudness/Night/Speech |
| `beam_audio_route` | No | Switch desktop output (`beam`/`headphones`/`speakers`/device), Optical TV, keep-alive, ungroup |
| `beam_link` | No | Dual-PC BeamLink roles (`auto`/`host`/`client`/`off`), `swap`, `follow`/`spdif`, `pull_to_headphones`, peer gain/buffer |
| `beam_android_audio` | No | Android/Pixel 48 kHz raw-PCM mixer (`start`/`beam`/`stop`/`toggle`/gain/mute/buffer/dup) |
| `beam_announce` | No | Harmonic `chime` or native `tts` speech announcements (with auto-return to Optical TV). Local file push is GUI/CLI only |
| `beam_hardware` | No | Status LED, button lock, IR repeater/LED, TV autoplay, sleep timer, room rename, sleep auto-mute, volume keys |
| `beam_scene` | No | 1-call macros: `cinema`, `music`, `late_night`, `focus_headphones`, `meeting_mute`, `stealth_hardware`, `tv_reset` |

### 4 Live Resources (`resources/read`)
- `beam://status` — Full unified state JSON
- `beam://devices` — Desktop output devices + pinned Sonos speaker
- `beam://link` — Live BeamLink RTT/buffer/RMS + Android mixer telemetry
- `beam://config` — Allowlisted keys of `~/.config/sonos-beam/config.json` (secret tokens redacted; other keys, such as the phone's adb serial, not shown)

### 4 Built-In Prompts (`prompts/get`)
- `movie-night`
- `late-night-listening`
- `diagnose-audio`
- `announce` (`message`)

---

## Safety & Security Guardrails

- **Max Agent Volume (`agent_max_volume`, default `50%`):** Configurable in `~/.config/sonos-beam/config.json` or via the **Max Agent Vol** slider in the **Hardware** tab. Agents cannot override it: there is no `force` argument, so only you raise the ceiling. `agent_max_local_volume` (default `35%`) caps `target: "local"` (headphones, computer speakers) lower still. Turning an audible volume down is always allowed; unmuting first lowers a stored volume above the ceiling to the ceiling.
- **Honest Tool Annotations:** Every tool except `beam_status` is `destructiveHint: true`, so MCP clients that auto-approve harmless tools still ask before a state change; `beam_discover`, `beam_link` and `beam_android_audio` are also `openWorldHint: true`. Agent mix gain (`remote_gain`, `gain`) stops at 100%; the app window and CLI still go to 150%.
- **Loopback + Local Secret by Default:** `/mcp`, `/api/v1/*` and `/api/v1/events` accept `127.0.0.1` callers that send `Authorization: Bearer <local-token>` (`/openapi.json` and `/.well-known/agent.json` need only loopback) and reject any browser `Origin:` header (`403 browser_origin_forbidden`) against CSRF/DNS-rebinding.
- **Optional Remote Agent Auth:** Set `"agent_remote_token"` in `~/.config/sonos-beam/config.json` to authorize remote Tailscale agents via `Authorization: Bearer <token>` (header only, never `?token=`). For the stdio proxy set `SONOS_BEAM_URL` to the desktop's Tailscale address and `SONOS_BEAM_TOKEN` to the token; it is not sent over plain HTTP to a LAN address unless `SONOS_BEAM_ALLOW_LAN_TOKEN=1`, and the desktop refuses LAN tokens unless `"allow_lan_tokens": true`.
- **1-Click Kill Switch:** Toggle **AI Agent / MCP** off in the **Hardware** tab (`"agent_mcp_enabled": false`) to immediately disable all MCP/REST agent mutations (`503`) and every route an `agent_remote_token` can reach. The stdio fallbacks (`mcp/sonos_beam_mcp.py`, `BeamWin.exe --mcp`) honour it too while the desktop app is closed: every tool returns `agent_mcp_disabled`. `/beamlink/*`, `/keepalive/*` and `/pixel-audio/*` serve your own CLI, Raycast scripts and phone, not agents, and stay on.
