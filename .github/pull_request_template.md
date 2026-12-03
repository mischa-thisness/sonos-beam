## What and why

<!-- One or two sentences: what changes, and why. Link the issue if there is one. -->

## Platforms touched

- [ ] Windows (`windows/BeamWin`)
- [ ] macOS (`macos/BeamApp`, `macos/cli`, Hammerspoon)
- [ ] Android (`android/BeamPixel`)
- [ ] Python MCP / CLI (`mcp/`, `macos/cli/sonos-beam`)
- [ ] Docs, skills, CI only

## Checklist (from [CONTRIBUTING.md](../CONTRIBUTING.md))

- [ ] C#: `dotnet build windows/BeamWin/BeamWin.csproj -c Release` succeeds with 0 errors.
- [ ] Swift: `macos/BeamApp/build.sh --no-install` succeeds on macOS 14+.
- [ ] Android: `android/BeamPixel/gradlew -p android/BeamPixel testDebugUnitTest assembleDebug` succeeds.
- [ ] Python: `python3 -m py_compile mcp/sonos_beam_mcp.py macos/cli/sonos-beam`, `python3 mcp/sonos_beam_mcp.py --self-test` and `python3 -m unittest discover -s tests` exit `0`.
- [ ] Parity: config keys (`config/config.schema.json` + `config/config.example.json`), the BeamLink wire protocol, MCP tool/resource/prompt schemas, REST endpoints and agent guardrails stay aligned across `BeamAgentServer.cs`, `BeamAgentServer.swift` and `mcp/sonos_beam_mcp.py`.
- [ ] Zero cloud: all new traffic stays on localhost or the private network.
- [ ] Zero PII: no personal hostnames, IPs, serials, UDNs, user paths or tokens in `git diff` (use documentation placeholders).
- [ ] Docs updated where tools, endpoints or config fields changed (`README.md`, `mcp/README.md`, `llms.txt`, schema, example config).
