# Changelog

All notable changes to the Sonos Beam Control Suite (Beam.app, BeamWin, BeamPixel, the CLIs and the
stdio MCP server) are recorded here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/)
and the project uses [Semantic Versioning](https://semver.org/).

The version lives in one place, the `VERSION` file at the repository root. BeamWin and BeamCli read it
at build time (`windows/Directory.Build.props`), Beam.app gets it from `macos/BeamApp/build.sh`, and
BeamPixel's `versionName`/`versionCode` come from it in Gradle. The Python CLI, the stdio MCP server,
`Info.plist` and the document headers carry a copy that `tests/test_version_sync.py` keeps equal to
`VERSION`. `--version` on `sonos-beam`, `BeamWin.exe`/`BeamCli.exe` and `mcp/sonos_beam_mcp.py`
prints it.

## [1.6.0] - Unreleased

### Security
- The `:18420` control listener requires a per-install local secret, accepts mutations only as POST,
  checks the `Host` header, refuses tokens over plain-LAN HTTP and in query strings, caps request
  sizes and connections, and reserves connection slots for loopback clients. Local clients verify the
  server before sending a secret.
- BeamLink UDP audio is encrypted and authenticated with a pairing key, and a machine asks for local
  consent before BeamLink captures its audio.
- Agents can no longer push arbitrary files; media is served under random, revocable keys. Agent tool
  annotations are honest and the volume ceiling cannot be overridden by an agent.
- Autostart on Windows uses the per-user `Run` key; the elevated `\BeamWin-Tray` logon task is no longer
  created and is removed on upgrade.
- Owner-only config files, XML-escaped SOAP values, bounded Sonos responses, strict `set_ip`
  validation, TTS text passed on stdin, and Android capture limited to the chosen device.

### Added
- `BeamCli.exe`, a console front end for the BeamWin CLI that returns exit codes.
- `toggle`, `keepalive`, `scene`, `doctor` and `config` commands on both CLIs, and `--version` on both
  CLIs and the stdio MCP server.
- Configurable output device roles, pinnable by device ID.
- Native volume keys, Auto-Mute on Sleep and a real Launch at Login item in Beam.app.
- `config/config.schema.json`, config round-trip tests and a CHANGELOG.

### Changed
- BeamWin targets .NET 10 LTS (`global.json` pins SDK 10.0.x).
- BeamPixel takes its version from `VERSION` (it reported 1.4.0 before) and derives `versionCode`
  as `MAJOR * 10000 + MINOR * 100 + PATCH`.
- Generated stdio MCP client configs name the server script by absolute path.
- Android builds use a committed, checksum-pinned Gradle wrapper and an R8-minified release build.

### Fixed
- An unparseable `config.json` is never overwritten, and unknown keys are kept.
- Speaker discovery follows the configured speaker and backs off while it is offline.
- Speaker commands the Beam rejects are reported as errors and rolled back in the UI.
- BeamLink output restore, WASAPI restarts, loopback resampling and 5.1/7.1 downmix.
- Many macOS threading, SOAP timeout and resource-handling fixes.

## [1.5.0] - 2026-11-29

See the `v1.5.0` tag and its GitHub release notes.

## [1.4.0]

See the `v1.4.0` tag.

[1.6.0]: https://github.com/mischa-thisness/sonos-beam/compare/v1.5.0...HEAD
[1.5.0]: https://github.com/mischa-thisness/sonos-beam/compare/v1.4.0...v1.5.0
[1.4.0]: https://github.com/mischa-thisness/sonos-beam/releases/tag/v1.4.0
