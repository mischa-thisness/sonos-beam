"""
MCP and media-server protocol correctness (COR-9, COR-25, COR-21, COR-24).

- The stdio proxies (mcp/sonos_beam_mcp.py and BeamWin.exe --mcp) turn a desktop /mcp answer that is
  not JSON-RPC (503 agent_mcp_disabled, 401/403 refused credentials) into a JSON-RPC error carrying
  the request's id, and send nothing for notifications. A fake desktop server on an ephemeral
  loopback port stands in for :18420; SONOS_BEAM_TOKEN is a placeholder.
- BeamWin.exe --mcp runs only when BEAMWIN_EXE is set.
- GET /mcp is 405 with an Allow header on both desktop servers (source-level check).
- Agent volume 'set'/'ramp' send the level before SetMute(0) (fake speaker for Python, source for C#/Swift).
- Media servers resolve RFC 9110 byte ranges (suffix, open-ended, 416 for unsatisfiable, 200 for
  multi-range); the macOS CLI resolver runs here, C# and Swift are checked in source.

Run with:  python -m unittest discover -s tests
"""
from __future__ import annotations

import http.server
import json
import os
import subprocess
import sys
import tempfile
import threading
import unittest
from pathlib import Path

import beamtesting as bt

PLACEHOLDER_TOKEN = "test-token-placeholder"


class FakeDesktop:
    """Answers every POST /mcp with `status` and `body` and records the Authorization headers."""

    def __init__(self, status, body):
        self.status, self.body, self.auth = status, body, []
        outer = self

        class Handler(http.server.BaseHTTPRequestHandler):
            def do_POST(self):
                self.rfile.read(int(self.headers.get("Content-Length") or 0))
                outer.auth.append(self.headers.get("Authorization"))
                data = outer.body.encode("utf-8")
                self.send_response(outer.status)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                self.wfile.write(data)

            def log_message(self, *a):
                pass

        self.server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.url = f"http://127.0.0.1:{self.server.server_address[1]}"
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)

    def __enter__(self):
        self.thread.start()
        return self

    def __exit__(self, *exc):
        self.server.shutdown()
        self.server.server_close()


DISABLED = '{"ok":false,"error":"agent_mcp_disabled"}'
FORBIDDEN = '{"ok":false,"error":"loopback_or_token_required"}'
INIT = {"jsonrpc": "2.0", "id": 7, "method": "initialize", "params": {"protocolVersion": "2025-11-25"}}
NOTE = {"jsonrpc": "2.0", "method": "notifications/initialized"}


class ProxiedReplyTests(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.mod = bt.load_script("mcp", Path(self._tmp.name) / "config.json")

    def reply(self, req, status, body):
        out = self.mod.proxied_reply(json.dumps(req), status, body)
        return None if out is None else json.loads(out)

    def test_jsonrpc_body_passes_through(self):
        body = '{"jsonrpc":"2.0","id":7,"result":{}}'
        self.assertEqual(self.mod.proxied_reply(json.dumps(INIT), 200, body), body)

    def test_disabled_body_becomes_jsonrpc_error(self):
        out = self.reply(INIT, 503, DISABLED)
        self.assertEqual(out["jsonrpc"], "2.0")
        self.assertEqual(out["id"], 7)
        self.assertEqual(out["error"]["code"], -32000)
        self.assertIn("agent_mcp_disabled", out["error"]["message"])
        self.assertEqual(out["error"]["data"]["error"], "agent_mcp_disabled")

    def test_forbidden_non_json_body(self):
        out = self.reply(INIT, 403, "Forbidden")
        self.assertEqual(out["id"], 7)
        self.assertIn("403", out["error"]["message"])
        self.assertEqual(out["error"]["data"], "Forbidden")

    def test_notification_gets_no_reply(self):
        self.assertIsNone(self.reply(NOTE, 503, DISABLED))
        self.assertIsNone(self.reply(INIT, 202, ""))

    def test_batch_gets_one_error_per_request(self):
        out = self.reply([INIT, NOTE, {"jsonrpc": "2.0", "id": "x", "method": "ping"}], 403, FORBIDDEN)
        self.assertEqual([r["id"] for r in out], [7, "x"])


class StdioProxyEndToEnd(unittest.TestCase):
    """The proxy as an MCP client sees it: one line in, a JSON-RPC line with the same id out."""

    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.path = Path(self._tmp.name) / "config.json"
        self.path.write_text(json.dumps({"agent_mcp_enabled": True}), encoding="utf-8")

    def env(self, url):
        env = dict(os.environ)
        env[bt.CONFIG_ENV] = str(self.path)
        env["SONOS_BEAM_URL"] = url
        env["SONOS_BEAM_TOKEN"] = PLACEHOLDER_TOKEN
        return env

    def run_proxy(self, argv, url):
        stdin = json.dumps(NOTE) + "\n" + json.dumps(INIT) + "\n"
        res = subprocess.run(argv, input=stdin, env=self.env(url), capture_output=True, text=True,
                             timeout=60, encoding="utf-8", errors="replace")
        return [json.loads(l) for l in res.stdout.splitlines() if l.strip()]

    def check(self, argv):
        for status, body in ((503, DISABLED), (403, FORBIDDEN)):
            with self.subTest(status=status), FakeDesktop(status, body) as desk:
                lines = self.run_proxy(argv, desk.url)
                self.assertEqual(len(lines), 1, lines)
                self.assertEqual(lines[0]["jsonrpc"], "2.0")
                self.assertEqual(lines[0]["id"], 7)
                self.assertEqual(lines[0]["error"]["code"], -32000)
                self.assertIn(f"Bearer {PLACEHOLDER_TOKEN}", desk.auth)

    def test_python_proxy(self):
        self.check([sys.executable, str(bt.PYTHON_SCRIPTS["mcp"])])

    @unittest.skipUnless(bt.beamwin_exe(), "set BEAMWIN_EXE to a built BeamWin.exe to run the C# stdio test")
    def test_beamwin_proxy(self):
        self.check([str(bt.beamwin_exe()), "--mcp"])


CS_AGENT = bt.ROOT / "windows" / "BeamWin" / "Services" / "BeamAgentServer.cs"
SWIFT_AGENT = bt.ROOT / "macos" / "BeamApp" / "BeamAgentServer.swift"


def mcp_route_block(text, start, end):
    a = text.index(start)
    return text[a:text.index(end, a)]


class GetMcpIs405Source(unittest.TestCase):
    """COR-25: GET /mcp is 405 with Allow (no JSON metadata document); source-level, since the
    desktop servers need the running app (C#) or cannot be compiled here (Swift)."""

    def test_csharp(self):
        text = CS_AGENT.read_text(encoding="utf-8")
        block = mcp_route_block(text, 'if (routeKey == "mcp")', "HandleMcpRpcHttpAsync(body, extra)")
        self.assertNotIn('method == "GET"', block)
        self.assertIn('extra["Allow"] = "POST, DELETE"', block)
        self.assertIn("(405,", block)
        self.assertNotIn("MCP endpoint metadata", text)

    def test_swift(self):
        text = SWIFT_AGENT.read_text(encoding="utf-8")
        block = mcp_route_block(text, 'if routeKey == "mcp" {', "handleMcpRpcHTTP(body: body")
        self.assertNotIn('method == "GET"', block)
        self.assertIn('extra["Allow"] = "POST, DELETE"', block)
        self.assertIn("(405,", block)
        self.assertNotIn("MCP endpoint metadata", text)


class VolumeBeforeUnmute(unittest.TestCase):
    """COR-21: 'set' and 'ramp' apply the level before SetMute(0), so a muted speaker never plays at
    its old volume. The Python path runs against a fake speaker; C# and Swift are checked in source."""

    def setUp(self):
        from test_truthful_errors import FakeSpeaker, OK_BODY
        self.FakeSpeaker, self.OK_BODY = FakeSpeaker, OK_BODY
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        path = Path(self._tmp.name) / "config.json"
        path.write_text(json.dumps({"beam_ip": "127.0.0.1", "beam_rincon": "RINCON_000E58A1B2C301400",
                                    "agent_mcp_enabled": True, "agent_max_volume": 50}), encoding="utf-8")
        self.mod = bt.load_script("mcp", path)

    def run_tool(self, args):
        from unittest import mock
        real = self.mod.http.client.HTTPConnection
        with self.FakeSpeaker(200, self.OK_BODY) as spk, mock.patch.object(
                self.mod.http.client, "HTTPConnection",
                lambda host, _port, timeout=None: real(host, spk.port, timeout=timeout)):
            ok, res = self.mod.execute_standalone_tool("beam_volume", args)
        return ok, res, spk.actions

    def test_python_set(self):
        ok, res, actions = self.run_tool({"action": "set", "value": 30})
        self.assertTrue(ok, res)
        self.assertEqual(actions, ["SetVolume", "SetMute"])

    def test_python_ramp(self):
        ok, res, actions = self.run_tool({"action": "ramp", "value": 30})
        self.assertTrue(ok, res)
        self.assertEqual(actions, ["RampToVolume", "SetMute"])

    def test_python_set_zero_does_not_unmute(self):
        ok, res, actions = self.run_tool({"action": "set", "value": 0})
        self.assertTrue(ok, res)
        self.assertEqual(actions, ["SetVolume"])

    def assert_level_then_unmute(self, text, start, end):
        block = mcp_route_block(text, start, end)
        unmute = block.index("<DesiredMute>0</DesiredMute>")
        self.assertLess(block.index('"RampToVolume"'), unmute)
        if '"SetVolume"' in block:
            self.assertLess(block.index('"SetVolume"'), unmute)

    def test_csharp_agent(self):
        self.assert_level_then_unmute(CS_AGENT.read_text(encoding="utf-8"),
                                      "CheckVolumeCeiling(desired, local: false, currentVolume: current)",
                                      "_vm.RefreshAsync(fullOverride: false)")

    def test_swift_agent(self):
        self.assert_level_then_unmute(SWIFT_AGENT.read_text(encoding="utf-8"),
                                      "checkVolumeCeiling(desired, current: current)", "triggerRefresh()")


CS_STREAM = bt.ROOT / "windows" / "BeamWin" / "Services" / "LocalLosslessStreamServer.cs"
SWIFT_APP = bt.ROOT / "macos" / "BeamApp" / "BeamApp.swift"

# (Range header, expected (kind, start, end)) for a 1000-byte body.
RANGE_CASES = [
    (None, ("full", 0, 999)),
    ("bytes=0-99", ("partial", 0, 99)),
    ("bytes=900-", ("partial", 900, 999)),
    ("bytes=-500", ("partial", 500, 999)),
    ("bytes=-5000", ("partial", 0, 999)),
    ("bytes=990-5000", ("partial", 990, 999)),
    (" BYTES=5-5 ", ("partial", 5, 5)),
    ("bytes=1000-", ("unsatisfiable", 0, 0)),
    ("bytes=5000-6000", ("unsatisfiable", 0, 0)),
    ("bytes=-0", ("unsatisfiable", 0, 0)),
    ("bytes=50-10", ("full", 0, 999)),
    ("bytes=0-9,20-29", ("full", 0, 999)),
    ("items=0-9", ("full", 0, 999)),
    ("bytes=abc-", ("full", 0, 999)),
    ("bytes=-", ("full", 0, 999)),
    ("bytes=+5-9", ("full", 0, 999)),
]


class ByteRanges(unittest.TestCase):
    """COR-24: suffix, open-ended and unsatisfiable Range requests on the media servers. The macOS
    Python CLI's resolver runs here; BeamWin's and Beam.app's are checked in source (BeamWin's was
    also exercised over loopback by a local harness)."""

    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.cli = bt.load_script("cli", Path(self._tmp.name) / "config.json")

    def test_cli_resolver(self):
        for header, expected in RANGE_CASES:
            with self.subTest(header=header):
                self.assertEqual(self.cli.resolve_byte_range(header, 1000), expected)

    def test_cli_empty_body(self):
        self.assertEqual(self.cli.resolve_byte_range("bytes=-10", 0)[0], "unsatisfiable")
        self.assertEqual(self.cli.resolve_byte_range("bytes=0-", 0)[0], "unsatisfiable")
        self.assertEqual(self.cli.resolve_byte_range(None, 0), ("full", 0, -1))

    def check_source(self, text, resolver, uses):
        self.assertIn(resolver, text)
        self.assertGreaterEqual(text.count(uses), 2)  # memory and file items
        self.assertIn("416 Range Not Satisfiable", text)
        self.assertIn("bytes */", text)
        self.assertNotIn("rangeStart", text)

    def test_csharp_source(self):
        self.check_source(CS_STREAM.read_text(encoding="utf-8"), "ResolveByteRange(string? header, long total)",
                          "ResolveByteRange(rangeHeader, total)")

    def test_swift_source(self):
        self.check_source(SWIFT_APP.read_text(encoding="utf-8"), "func resolveByteRange(_ header: String?, total: Int)",
                          "Self.resolveByteRange(rangeHeader, total: total)")


if __name__ == "__main__":
    unittest.main()
