"""
Truthful speaker errors (ENG-11, COR-12, COR-10).

- The Python SOAP client reads the HTTP status: a UPnP fault (HTTP 500 + errorCode) and a speaker that
  does not answer are reported as ok=false (sonos_soap_failed / sonos_unreachable), never as success.
  A fake speaker on an ephemeral loopback port stands in for :1400.
- Bad sleep timers and an unknown RINCON are refused before anything is sent.
- C# and Swift: the clients parse the status line, timeouts raise, agent servers catch per tool, scenes
  collect step results (source-level checks; Swift cannot be compiled here).
- BeamWin.exe --mcp (when BEAMWIN_EXE is set): a SOAP fault and an offline speaker come back as tool
  errors and the standalone server keeps answering. Uses a fake speaker on 127.0.0.1:1400 when that
  port is free, and a temp config.

Run with:  python -m unittest discover -s tests
"""
from __future__ import annotations

import http.server
import json
import os
import re
import socket
import subprocess
import tempfile
import threading
import unittest
from pathlib import Path
from unittest import mock

import beamtesting as bt
from test_agent_guardrails import StandaloneHarness

CS_CLIENT = bt.ROOT / "windows" / "BeamWin" / "Services" / "SonosUpnpClient.cs"
CS_AGENT = bt.ROOT / "windows" / "BeamWin" / "Services" / "BeamAgentServer.cs"
SWIFT_APP = bt.ROOT / "macos" / "BeamApp" / "BeamApp.swift"
SWIFT_AGENT = bt.ROOT / "macos" / "BeamApp" / "BeamAgentServer.swift"

FAULT_BODY = (
    '<?xml version="1.0"?><s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body>'
    "<s:Fault><faultcode>s:Client</faultcode><faultstring>UPnPError</faultstring><detail>"
    '<UPnPError xmlns="urn:schemas-upnp-org:control-1-0"><errorCode>402</errorCode>'
    "<errorDescription>Invalid Args</errorDescription></UPnPError></detail></s:Fault></s:Body></s:Envelope>"
)
OK_BODY = '<?xml version="1.0"?><s:Envelope><s:Body><u:SetVolumeResponse/></s:Body></s:Envelope>'


def read(path):
    return path.read_text(encoding="utf-8")


def code_only(text):
    return re.sub(r"//[^\n]*", "", text)


class FakeSpeaker:
    """A tiny HTTP server that answers every POST with `status` and `body` and records the SOAP actions."""

    def __init__(self, status=500, body=FAULT_BODY, port=0):
        self.status, self.body, self.actions = status, body, []
        outer = self

        class Handler(http.server.BaseHTTPRequestHandler):
            def do_POST(self):
                length = int(self.headers.get("Content-Length") or 0)
                self.rfile.read(length)
                outer.actions.append((self.headers.get("SOAPACTION") or "").strip('"').split("#")[-1])
                data = outer.body.encode("utf-8")
                self.send_response(outer.status)
                self.send_header("Content-Type", 'text/xml; charset="utf-8"')
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                self.wfile.write(data)

            do_GET = do_POST

            def log_message(self, *a):
                pass

        self.server = http.server.ThreadingHTTPServer(("127.0.0.1", port), Handler)
        self.port = self.server.server_address[1]
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)

    def __enter__(self):
        self.thread.start()
        return self

    def __exit__(self, *exc):
        self.server.shutdown()
        self.server.server_close()


def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


class PythonSoapClientTests(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        path = Path(self._tmp.name) / "config.json"
        path.write_text(json.dumps({"beam_ip": "127.0.0.1", "beam_rincon": "RINCON_000E58A1B2C301400",
                                    "agent_max_volume": 50}), encoding="utf-8")
        self.mod = bt.load_script("mcp", path)

    def redirect(self, port):
        """Point the client's fixed :1400 at `port`."""
        real = self.mod.http.client.HTTPConnection
        return mock.patch.object(self.mod.http.client, "HTTPConnection",
                                 lambda host, _port, timeout=None: real(host, port, timeout=timeout))

    def test_soap_fault_raises_with_upnp_error(self):
        with FakeSpeaker() as spk, self.redirect(spk.port):
            with self.assertRaises(self.mod.SonosError) as cm:
                self.mod.sonos_soap("127.0.0.1", "/MediaRenderer/RenderingControl/Control", "RenderingControl",
                                    "SetVolume", "<InstanceID>0</InstanceID>")
        err = cm.exception
        self.assertEqual((err.action, err.http_status, err.upnp_error), ("SetVolume", 500, 402))
        self.assertEqual(err.description, "Invalid Args")

    def test_tool_reports_speaker_rejection(self):
        with FakeSpeaker() as spk, self.redirect(spk.port):
            ok, res = self.mod.execute_standalone_tool("beam_eq_and_dsp", {"bass": 3})
        self.assertFalse(ok)
        self.assertEqual(res["error"], "sonos_soap_failed")
        self.assertEqual(res["action"], "SetBass")
        self.assertEqual(res["upnp_error"], 402)
        self.assertEqual(res["http_status"], 500)
        self.assertEqual(spk.actions, ["SetBass"])

    def test_tool_success_on_2xx(self):
        with FakeSpeaker(200, OK_BODY) as spk, self.redirect(spk.port):
            ok, res = self.mod.execute_standalone_tool("beam_eq_and_dsp", {"bass": 3})
        self.assertTrue(ok, res)
        self.assertEqual(res["applied"], {"bass": 3})

    def test_offline_speaker_is_unreachable(self):
        with self.redirect(free_port()):
            ok, res = self.mod.execute_standalone_tool("beam_hardware", {"led": False})
        self.assertFalse(ok)
        self.assertEqual(res["error"], "sonos_unreachable")
        self.assertEqual(res["action"], "SetLEDState")

    def test_status_still_reads_best_effort(self):
        with FakeSpeaker() as spk, self.redirect(spk.port):
            res = self.mod.standalone_status()
        self.assertTrue(res["ok"])  # status is a read: the speaker answering with errors just means offline
        self.assertFalse(res["sonos"]["online"])


class PythonValidationTests(StandaloneHarness, unittest.TestCase):
    def test_free_form_sleep_timer_is_refused_before_sending(self):
        for value in ("2h", "tomorrow", "1:2:3", "00:61:00"):
            with self.subTest(value=value):
                ok, res = self.call("beam_hardware", {"led": True, "sleep_timer": value})
                self.assertFalse(ok)
                self.assertEqual(res["error"], "invalid_sleep_timer")
        self.assertEqual(self.soap, [])

    def test_valid_sleep_timers(self):
        for value, want in (("1h", "01:00:00"), ("00:45:00", "00:45:00"), ("off", "off"), ("1:30:00", "1:30:00")):
            with self.subTest(value=value):
                ok, res = self.call("beam_hardware", {"sleep_timer": value})
                self.assertTrue(ok, res)
                self.assertEqual(res["applied"]["sleep_timer"], want)

    def test_optical_without_rincon_is_an_error(self):
        cfg = {"beam_ip": "192.0.2.10", "beam_rincon": "", "agent_mcp_enabled": True}
        ok, res = self.mod.execute_standalone_tool("beam_audio_route", {"optical_tv": True}, cfg=cfg)
        self.assertFalse(ok)
        self.assertEqual(res["error"], "sonos_rincon_unknown")
        self.assertEqual(self.soap, [])

    def test_soap_failure_reaches_the_rpc_result(self):
        def failing(ip, path_, service, action, body="", timeout=2.5):
            raise self.mod.SonosError(action, 500, 701, "Transition not available")

        self.mod.sonos_soap = failing
        resp = self.mod.handle_standalone_rpc({"jsonrpc": "2.0", "id": 7, "method": "tools/call",
                                               "params": {"name": "beam_volume", "arguments": {"action": "mute"}}})
        result = resp["result"]
        self.assertIs(result["isError"], True)
        self.assertEqual(result["structuredContent"]["error"], "sonos_soap_failed")
        self.assertEqual(result["structuredContent"]["upnp_error"], 701)


class CSharpSourceTests(unittest.TestCase):
    def test_client_reads_status_and_never_swallows_read_errors(self):
        src = code_only(read(CS_CLIENT))
        self.assertNotRegex(src, r"catch\s*\{\s*break;\s*\}")
        self.assertIn("class SonosSoapException", src)
        self.assertIn("throw new SonosSoapException(", src)
        self.assertIn("throw new TimeoutException(", src)
        self.assertIn('XmlTag("errorCode"', src)

    def test_agent_catches_per_tool_and_on_rest(self):
        src = code_only(read(CS_AGENT))
        self.assertIn("ExecuteToolCoreAsync", src)
        self.assertIn('error = "sonos_soap_failed"', src)
        self.assertIn('error = "sonos_unreachable"', src)
        self.assertIn('error = "invalid_argument"', src)
        self.assertIn('error = "internal_error"', src)  # REST last-resort guard
        self.assertIn('"scene_step_failed"', src)
        self.assertIn("IsSleepDuration(sleepNorm)", src)
        self.assertNotIn("GetValue<string>()", src, "untyped JSON-RPC members must not throw on a number")
        self.assertIn("-32603, ex.Message", src)

    def test_scenes_do_not_discard_sub_step_results(self):
        src = code_only(read(CS_AGENT))
        scene = src[src.index("ExecuteSceneAsync(JsonObject args)"):src.index("BuildUnifiedStatusAsync(bool refreshLive)")]
        self.assertNotRegex(scene, r"\n\s*await Execute\w+Async\(")


class SwiftSourceTests(unittest.TestCase):
    def test_client_reads_status_and_throws_on_timeouts(self):
        src = code_only(read(SWIFT_APP))
        self.assertIn("struct SonosSOAPError", src)
        self.assertIn("throw SonosSOAPError(action: what, httpStatus: status", src)
        self.assertIn('xmlTag("errorCode"', src)
        self.assertIn("no complete response within", src)

    def test_agent_write_paths_do_not_discard_errors(self):
        src = code_only(read(SWIFT_AGENT))
        self.assertNotRegex(src, r"_ = try\? (vm\.)?client\.soap\(")
        self.assertIn("executeToolCore", src)
        self.assertIn('"scene_step_failed"', src)
        self.assertIn('"invalid_sleep_timer"', src)
        scene = src[src.index("private func executeScene("):src.index("private func buildUnifiedStatus(")]
        self.assertNotRegex(scene, r"_ = execute\w+\(")


@unittest.skipUnless(bt.beamwin_exe(), "set BEAMWIN_EXE to a built BeamWin.exe to run the C# stdio test")
class BeamWinStandaloneErrors(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.path = Path(self._tmp.name) / "cfg" / "config.json"
        self.path.parent.mkdir(parents=True)
        self.path.write_text(json.dumps({"beam_ip": "127.0.0.1", "beam_rincon": "RINCON_000E58A1B2C301400",
                                         "agent_mcp_enabled": True, "agent_max_volume": 50}), encoding="utf-8")

    def run_mcp(self, *requests):
        env = dict(os.environ)
        env[bt.CONFIG_ENV] = str(self.path)
        env["SONOS_BEAM_URL"] = "http://127.0.0.1:9"  # closed port: forces the standalone fallback
        env.pop("SONOS_BEAM_TOKEN", None)
        stdin = "".join((r if isinstance(r, str) else json.dumps(r)) + "\n" for r in requests)
        res = subprocess.run([str(bt.beamwin_exe()), "--mcp"], input=stdin, env=env, capture_output=True,
                             text=True, timeout=90, encoding="utf-8", errors="replace")
        return {r.get("id"): r for r in (json.loads(l) for l in res.stdout.splitlines() if l.strip().startswith("{"))}

    @staticmethod
    def call(rid, name, args):
        return {"jsonrpc": "2.0", "id": rid, "method": "tools/call", "params": {"name": name, "arguments": args}}

    def speaker_port_free(self):
        try:
            with socket.socket() as s:
                s.bind(("127.0.0.1", 1400))
            return True
        except OSError:
            return False

    def test_soap_fault_is_a_tool_error(self):
        if not self.speaker_port_free():
            self.skipTest("127.0.0.1:1400 is in use")
        with FakeSpeaker(port=1400) as spk:
            out = self.run_mcp(self.call(1, "beam_volume", {"action": "set", "value": 10}))
        result = out[1]["result"]
        self.assertIs(result["isError"], True)
        sc = result["structuredContent"]
        self.assertEqual(sc["error"], "sonos_soap_failed")
        self.assertEqual(sc["action"], "SetVolume")
        self.assertEqual(sc["upnp_error"], 402)
        self.assertEqual(spk.actions, ["SetVolume"])

    def test_offline_speaker_and_bad_input_do_not_end_the_session(self):
        if not self.speaker_port_free():
            self.skipTest("127.0.0.1:1400 is in use")
        out = self.run_mcp(
            self.call(1, "beam_volume", {"action": "mute"}),
            {"jsonrpc": "2.0", "id": 2, "method": 5},
            self.call(3, "beam_volume", {"action": 5}),
            {"jsonrpc": "2.0", "id": 4, "method": "ping"},
        )
        self.assertEqual(out[1]["result"]["structuredContent"]["error"], "sonos_unreachable")
        self.assertIn("error", out[2])
        self.assertIs(out[3]["result"]["isError"], True)
        self.assertEqual(out[4]["result"], {})


if __name__ == "__main__":
    unittest.main()
