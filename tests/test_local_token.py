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

    def captured_proxy_headers(self, env, prover_secret=PLACEHOLDER_SECRET, proof_requests=None):
        """Headers of the /mcp request (empty when none was made). /local-proof is answered as a server
        holding `prover_secret` would (None: the server does not know the route)."""
        seen = {}

        def fake_urlopen(req, timeout=None):
            headers = {k.lower(): v for k, v in req.header_items()}
            if req.full_url.endswith("/local-proof"):
                if proof_requests is not None:
                    proof_requests.append(headers)
                if prover_secret is None:
                    raise self.mod.urllib.error.HTTPError(req.full_url, 404, "Not Found", {}, io.BytesIO(b""))
                proof = self.mod.server_proof(prover_secret, headers["x-beam-challenge"])
                return io.BytesIO(json.dumps({"ok": True, "proof": proof}).encode())
            seen.update(headers)
            raise OSError("no network in tests")

        with mock.patch.dict("os.environ", env, clear=False), \
                mock.patch.object(self.mod.urllib.request, "urlopen", fake_urlopen), \
                contextlib.redirect_stderr(io.StringIO()):
            self.assertIsNone(self.mod.proxy_to_desktop_mcp("{}"))
        return seen

    def test_proxy_sends_secret_to_loopback(self):
        self.token_file.write_text(PLACEHOLDER_SECRET, encoding="ascii")
        proof_requests = []
        seen = self.captured_proxy_headers({"SONOS_BEAM_URL": "http://127.0.0.1:18420", "SONOS_BEAM_TOKEN": ""},
                                           proof_requests=proof_requests)
        self.assertEqual(seen.get("authorization"), "Bearer " + PLACEHOLDER_SECRET)
        # SEC-17: the proof request itself carries no credentials and a fresh random challenge.
        self.assertEqual(len(proof_requests), 1)
        self.assertNotIn("authorization", proof_requests[0])
        self.assertRegex(proof_requests[0]["x-beam-challenge"], r"^[0-9a-f]{32}$")

    def test_proxy_withholds_secret_from_server_without_proof(self):
        # SEC-17: a process squatting on :18420 (wrong secret, or no proof route) never receives the secret.
        self.token_file.write_text(PLACEHOLDER_SECRET, encoding="ascii")
        env = {"SONOS_BEAM_URL": "http://127.0.0.1:18420", "SONOS_BEAM_TOKEN": ""}
        self.assertEqual(self.captured_proxy_headers(env, prover_secret="f" * 64), {})
        self.assertEqual(self.captured_proxy_headers(env, prover_secret=None), {})

    def test_server_proof_vector(self):
        # Shared with LocalControlGuard.cs and BeamAgentServer.swift: HMAC-SHA256 keyed with the hex secret.
        import hashlib
        import hmac
        challenge = "00112233445566778899aabbccddeeff"
        want = hmac.new(PLACEHOLDER_SECRET.encode(), ("sonos-beam-server-proof:" + challenge).encode(),
                        hashlib.sha256).hexdigest()
        self.assertEqual(self.mod.server_proof(PLACEHOLDER_SECRET, challenge.upper()), want)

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

    def fake_beam_app(self, prover_secret):
        """HTTPConnection stand-in: answers /local-proof as a server holding `prover_secret` would and
        records every other request (which then fails like a dropped connection)."""
        sent = {"requests": []}
        mod = self.mod

        class FakeResp:
            def __init__(self, status, body):
                self.status = status
                self._body = body

            def read(self, n=-1):
                return self._body

        class FakeConn:
            def __init__(self, host, port, timeout=None):
                sent["host"] = host
                self._resp = None

            def request(self, method, path, body=None, headers=None):
                headers = dict(headers or {})
                if path == "/local-proof":
                    sent["proof_headers"] = headers
                    proof = mod.hmac.new(prover_secret.encode(), (mod.SERVER_PROOF_CONTEXT + headers["X-Beam-Challenge"]).encode(),
                                         mod.hashlib.sha256).hexdigest()
                    self._resp = FakeResp(200, json.dumps({"ok": True, "proof": proof}).encode())
                    return
                sent["requests"].append((method, path, headers))
                raise OSError("no network in tests")

            def getresponse(self):
                return self._resp

            def close(self):
                pass

        return sent, FakeConn

    def test_beam_app_calls_carry_the_secret(self):
        self.token_file.write_text(PLACEHOLDER_SECRET, encoding="ascii")
        sent, fake = self.fake_beam_app(PLACEHOLDER_SECRET)
        with mock.patch.object(self.mod.http.client, "HTTPConnection", fake):
            status, _ = self.mod._beam_app_api("POST", "/beamlink/swap")
        self.assertEqual(status, 0)
        self.assertEqual(sent["host"], "127.0.0.1")
        self.assertNotIn("Authorization", sent["proof_headers"])
        self.assertEqual(sent["requests"][0][2].get("Authorization"), "Bearer " + PLACEHOLDER_SECRET)

    def test_beam_app_secret_withheld_without_proof(self):
        # SEC-17: a squatter on :18420 that cannot prove it holds the secret never receives it.
        self.token_file.write_text(PLACEHOLDER_SECRET, encoding="ascii")
        sent, fake = self.fake_beam_app("f" * 64)
        with mock.patch.object(self.mod.http.client, "HTTPConnection", fake):
            status, data = self.mod._beam_app_api("POST", "/beamlink/swap")
        self.assertEqual(status, 0)
        self.assertEqual(data.get("error"), "server_proof_failed")
        self.assertEqual(sent["requests"], [])


if __name__ == "__main__":
    unittest.main()
