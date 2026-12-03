"""
Per-install local secret (SEC-4): Beam.app and BeamWin create ~/.config/sonos-beam/local-token on first
start, and every control route on :18420 requires it as "Authorization: Bearer <secret>", loopback
included. The Python clients (mcp/sonos_beam_mcp.py and the macOS CLI) read it, never create it, and
never send it anywhere but loopback.

Nothing here touches the network or the real config directory.
Run with:  python -m unittest discover -s tests
"""
from __future__ import annotations

import contextlib
import io
import json
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import beamtesting as bt

PLACEHOLDER_SECRET = "0123456789abcdef" * 4  # 64 hex characters, obviously not a real secret


class McpLocalTokenTests(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.cfg_dir = Path(self._tmp.name) / "cfg"
        self.cfg_dir.mkdir()
        self.mod = bt.load_script("mcp", self.cfg_dir / "config.json")
        self.token_file = self.cfg_dir / "local-token"

    def test_path_is_next_to_config(self):
        self.assertEqual(self.mod.local_token_path(), self.token_file)

    def test_missing_file_reads_as_none(self):
        self.assertIsNone(self.mod.read_local_token())

    def test_reads_and_normalizes(self):
        self.token_file.write_text(PLACEHOLDER_SECRET.upper() + "\n", encoding="ascii")
        self.assertEqual(self.mod.read_local_token(), PLACEHOLDER_SECRET)

    def test_malformed_file_is_ignored(self):
        for bad in ("", "short", "z" * 64, PLACEHOLDER_SECRET + "00"):
            self.token_file.write_text(bad, encoding="ascii")
            self.assertIsNone(self.mod.read_local_token(), bad)

    def test_client_never_creates_the_file(self):
        self.mod.read_local_token()
        self.mod.local_auth_header_value()
        self.assertFalse(self.token_file.exists())

    def http_config(self, client):
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            self.mod.print_client_config(client)
        return json.loads(out.getvalue())

    def test_http_client_config_carries_the_secret(self):
        self.token_file.write_text(PLACEHOLDER_SECRET, encoding="ascii")
        cfg = self.http_config("http")["mcpServers"]["sonos-beam"]
        self.assertEqual(cfg["headers"]["Authorization"], "Bearer " + PLACEHOLDER_SECRET)
        cfg = self.http_config("vscode")["servers"]["sonos-beam"]
        self.assertEqual(cfg["headers"]["Authorization"], "Bearer " + PLACEHOLDER_SECRET)

    def test_http_client_config_placeholder_without_secret(self):
        value = self.http_config("http")["mcpServers"]["sonos-beam"]["headers"]["Authorization"]
        self.assertTrue(value.startswith("Bearer <"), value)
        self.assertIn("local-token", value)

    def test_stdio_config_has_no_secret(self):
        self.token_file.write_text(PLACEHOLDER_SECRET, encoding="ascii")
        cfg = self.http_config("stdio")["mcpServers"]["sonos-beam"]
        self.assertNotIn("headers", cfg)

    def captured_proxy_headers(self, env):
        seen = {}

        def fake_urlopen(req, timeout=None):
            seen.update({k.lower(): v for k, v in req.header_items()})
            raise OSError("no network in tests")

        with mock.patch.dict("os.environ", env, clear=False), \
                mock.patch.object(self.mod.urllib.request, "urlopen", fake_urlopen):
            self.assertIsNone(self.mod.proxy_to_desktop_mcp("{}"))
        return seen

    def test_proxy_sends_secret_to_loopback(self):
        self.token_file.write_text(PLACEHOLDER_SECRET, encoding="ascii")
        seen = self.captured_proxy_headers({"SONOS_BEAM_URL": "http://127.0.0.1:18420", "SONOS_BEAM_TOKEN": ""})
        self.assertEqual(seen.get("authorization"), "Bearer " + PLACEHOLDER_SECRET)

    def test_proxy_never_sends_secret_to_remote_host(self):
        self.token_file.write_text(PLACEHOLDER_SECRET, encoding="ascii")
        seen = self.captured_proxy_headers({"SONOS_BEAM_URL": "http://192.0.2.40:18420", "SONOS_BEAM_TOKEN": ""})
        self.assertNotIn("authorization", seen)

    def test_remote_token_wins_over_secret(self):
        self.token_file.write_text(PLACEHOLDER_SECRET, encoding="ascii")
        seen = self.captured_proxy_headers({"SONOS_BEAM_URL": "http://127.0.0.1:18420", "SONOS_BEAM_TOKEN": "test-agent-token"})
        self.assertEqual(seen.get("authorization"), "Bearer test-agent-token")


class RemoteTokenTransportTests(unittest.TestCase):
    """SEC-9: SONOS_BEAM_TOKEN never travels in cleartext to a plain-LAN host."""

    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.mod = bt.load_script("mcp", Path(self._tmp.name) / "cfg" / "config.json")

    def test_allowed_destinations(self):
        with mock.patch.dict("os.environ", {"SONOS_BEAM_ALLOW_LAN_TOKEN": ""}, clear=False):
            ok = self.mod.remote_token_allowed
            self.assertTrue(ok("http://127.0.0.1:18420"))
            self.assertTrue(ok("http://100.64.0.10:18420"))
            self.assertTrue(ok("http://desk.example.ts.net:18420"))
            self.assertTrue(ok("https://192.0.2.40:18420"))
            self.assertFalse(ok("http://192.0.2.40:18420"))
            self.assertFalse(ok("http://100.128.0.1:18420"))
        with mock.patch.dict("os.environ", {"SONOS_BEAM_ALLOW_LAN_TOKEN": "1"}, clear=False):
            self.assertTrue(self.mod.remote_token_allowed("http://192.0.2.40:18420"))

    def proxy_auth(self, env):
        seen = {}

        def fake_urlopen(req, timeout=None):
            seen.update({k.lower(): v for k, v in req.header_items()})
            raise OSError("no network in tests")

        with mock.patch.dict("os.environ", env, clear=False), \
                mock.patch.object(self.mod.urllib.request, "urlopen", fake_urlopen), \
                contextlib.redirect_stderr(io.StringIO()):
            self.mod.proxy_to_desktop_mcp("{}")
        return seen.get("authorization")

    def test_proxy_drops_token_for_plain_lan(self):
        env = {"SONOS_BEAM_URL": "http://192.0.2.40:18420", "SONOS_BEAM_TOKEN": "test-agent-token",
               "SONOS_BEAM_ALLOW_LAN_TOKEN": ""}
        self.assertIsNone(self.proxy_auth(env))

    def test_proxy_sends_token_over_tailscale(self):
        env = {"SONOS_BEAM_URL": "http://100.64.0.40:18420", "SONOS_BEAM_TOKEN": "test-agent-token",
               "SONOS_BEAM_ALLOW_LAN_TOKEN": ""}
        self.assertEqual(self.proxy_auth(env), "Bearer test-agent-token")

    def test_proxy_lan_opt_in(self):
        env = {"SONOS_BEAM_URL": "http://192.0.2.40:18420", "SONOS_BEAM_TOKEN": "test-agent-token",
               "SONOS_BEAM_ALLOW_LAN_TOKEN": "1"}
        self.assertEqual(self.proxy_auth(env), "Bearer test-agent-token")


class CliLocalTokenTests(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.cfg_dir = Path(self._tmp.name) / "cfg"
        self.cfg_dir.mkdir()
        self.mod = bt.load_script("cli", self.cfg_dir / "config.json")
        self.token_file = self.cfg_dir / "local-token"

    def test_reads_secret_next_to_config(self):
        self.assertIsNone(self.mod.read_local_token())
        self.token_file.write_text(PLACEHOLDER_SECRET + "\n", encoding="ascii")
        self.assertEqual(self.mod.read_local_token(), PLACEHOLDER_SECRET)

    def test_beam_app_calls_carry_the_secret(self):
        self.token_file.write_text(PLACEHOLDER_SECRET, encoding="ascii")
        sent = {}

        class FakeConn:
            def __init__(self, host, port, timeout=None):
                sent["host"] = host

            def request(self, method, path, headers=None):
                sent["headers"] = dict(headers or {})
                raise OSError("no network in tests")

        with mock.patch.object(self.mod.http.client, "HTTPConnection", FakeConn):
            status, _ = self.mod._beam_app_api("POST", "/beamlink/swap")
        self.assertEqual(status, 0)
        self.assertEqual(sent["host"], "127.0.0.1")
        self.assertEqual(sent["headers"].get("Authorization"), "Bearer " + PLACEHOLDER_SECRET)


if __name__ == "__main__":
    unittest.main()
