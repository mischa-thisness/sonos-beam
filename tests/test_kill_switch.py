"""
The agent kill switch (agent_mcp_enabled=false) also holds in the stdio standalone fallbacks that run
when the desktop app is closed (COR-11): mcp/sonos_beam_mcp.py and BeamWin.exe --mcp refuse every tool
with agent_mcp_disabled before touching the speaker or config.json.

No network: the Python speaker calls are replaced by fakes, and BeamWin.exe --mcp is pointed at a closed
loopback port so its proxy falls back to the standalone path. The config lives in a temp directory.
Run with:  python -m unittest discover -s tests
"""
from __future__ import annotations

import json
import os
import subprocess
import tempfile
import unittest
from pathlib import Path

import beamtesting as bt

TOOLS = ("beam_status", "beam_discover", "beam_volume", "beam_eq_and_dsp", "beam_hardware", "beam_audio_route")


class Harness:
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.path = Path(self._tmp.name) / "cfg" / "config.json"
        self.path.parent.mkdir(parents=True)

    def write(self, **cfg):
        base = {"beam_ip": "192.0.2.10", "beam_rincon": "RINCON_000E58A1B2C301400"}
        base.update(cfg)
        self.path.write_text(json.dumps(base), encoding="utf-8")
        return json.dumps(base)


class PythonStandaloneKillSwitch(Harness, unittest.TestCase):
    def setUp(self):
        super().setUp()
        self.mod = bt.load_script("mcp", self.path)
        self.calls = []
        self.mod.sonos_soap = lambda *a, **k: self.calls.append(("soap", a[3])) or "<ok/>"
        self.mod.sonos_get = lambda *a, **k: self.calls.append(("get", a[1])) or None
        self.mod.discover_sonos_ssdp = lambda *a, **k: self.calls.append(("ssdp",)) or []

    def test_every_tool_is_refused_when_disabled(self):
        before = self.write(agent_mcp_enabled=False)
        for name in TOOLS:
            with self.subTest(name):
                ok, res = self.mod.execute_standalone_tool(name, {"action": "mute", "buttons_locked": True, "pin": True})
                self.assertFalse(ok)
                self.assertEqual(res["error"], "agent_mcp_disabled")
                self.assertEqual(res["tool"], name)
        self.assertEqual(self.calls, [])
        self.assertEqual(self.path.read_text(encoding="utf-8"), before)

    def test_non_boolean_value_counts_as_off(self):
        self.write(agent_mcp_enabled="false")
        ok, res = self.mod.execute_standalone_tool("beam_volume", {"action": "mute"})
        self.assertFalse(ok)
        self.assertEqual(res["error"], "agent_mcp_disabled")

    def test_corrupt_config_counts_as_off(self):
        self.path.write_text('{ "beam_ip": "192.0.2.10", "agent_mcp_enabled": tru }', encoding="utf-8")
        ok, res = self.mod.execute_standalone_tool("beam_volume", {"action": "mute"})
        self.assertFalse(ok)
        self.assertEqual(res["error"], "agent_mcp_disabled")
        self.assertEqual(self.calls, [])

    def test_tools_call_rpc_reports_is_error(self):
        self.write(agent_mcp_enabled=False)
        resp = self.mod.handle_standalone_rpc({"jsonrpc": "2.0", "id": 7, "method": "tools/call",
                                               "params": {"name": "beam_volume", "arguments": {"action": "mute"}}})
        self.assertIs(resp["result"]["isError"], True)
        self.assertEqual(resp["result"]["structuredContent"]["error"], "agent_mcp_disabled")
        resp = self.mod.handle_standalone_rpc({"jsonrpc": "2.0", "id": 8, "method": "resources/read",
                                               "params": {"uri": "beam://config"}})
        self.assertIn("agent_mcp_disabled", resp["error"]["message"])

    def test_enabled_or_missing_key_still_works(self):
        for cfg in ({"agent_mcp_enabled": True}, {}):
            with self.subTest(cfg=cfg):
                self.write(**cfg)
                ok, res = self.mod.execute_standalone_tool("beam_volume", {"action": "mute"})
                self.assertTrue(ok, res)
        self.assertIn(("soap", "SetMute"), self.calls)


@unittest.skipUnless(bt.beamwin_exe(), "set BEAMWIN_EXE to a built BeamWin.exe to run the C# stdio test")
class BeamWinStandaloneKillSwitch(Harness, unittest.TestCase):
    def run_mcp(self, *requests):
        env = dict(os.environ)
        env[bt.CONFIG_ENV] = str(self.path)
        env["SONOS_BEAM_URL"] = "http://127.0.0.1:9"  # closed port: forces the standalone fallback
        env.pop("SONOS_BEAM_TOKEN", None)
        stdin = "".join(json.dumps(r) + "\n" for r in requests)
        res = subprocess.run([str(bt.beamwin_exe()), "--mcp"], input=stdin, env=env, capture_output=True,
                             text=True, timeout=60, encoding="utf-8", errors="replace")
        return [json.loads(line) for line in res.stdout.splitlines() if line.strip().startswith("{")]

    def test_tools_are_refused_when_disabled(self):
        before = self.write(agent_mcp_enabled=False)
        reqs = [{"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2025-11-25"}}]
        reqs += [{"jsonrpc": "2.0", "id": i + 2, "method": "tools/call",
                  "params": {"name": name, "arguments": {"action": "set", "value": 10, "pin": True}}}
                 for i, name in enumerate(("beam_discover", "beam_volume", "beam_status"))]
        out = {r["id"]: r for r in self.run_mcp(*reqs)}
        self.assertIn("result", out[1])
        for rid in (2, 3, 4):
            result = out[rid]["result"]
            self.assertIs(result["isError"], True)
            self.assertEqual(result["structuredContent"]["error"], "agent_mcp_disabled")
        self.assertEqual(self.path.read_text(encoding="utf-8"), before)


if __name__ == "__main__":
    unittest.main()
