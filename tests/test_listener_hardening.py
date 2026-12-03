"""
Listener hardening (ENG-12, COR-23, SEC-17, SEC-18).

- The :18420 listener and the BeamLink UDP sockets bind exclusively and never fall back to a random port
  (checked at source level for C# and Swift, which cannot run here).
- Request size and connection caps exist in both HTTP servers.
- Integer tool arguments such as {"value": 1e300} are refused instead of crashing (Swift Int() traps) or
  overflowing, and the Python stdio server answers bad input with JSON-RPC errors and keeps running.

No network: the desktop-app proxy and the speaker are replaced by fakes, the config lives in a temp directory.
Run with:  python -m unittest discover -s tests
"""
from __future__ import annotations

import io
import json
import re
import unittest
from unittest import mock

import beamtesting as bt
from test_agent_guardrails import StandaloneHarness

CS_LISTENER = bt.ROOT / "windows" / "BeamWin" / "Services" / "LocalLosslessStreamServer.cs"
CS_LINK = bt.ROOT / "windows" / "BeamWin" / "Services" / "BeamLinkEngine.cs"
CS_AGENT = bt.ROOT / "windows" / "BeamWin" / "Services" / "BeamAgentServer.cs"
SWIFT_APP = bt.ROOT / "macos" / "BeamApp" / "BeamApp.swift"
SWIFT_LINK = bt.ROOT / "macos" / "BeamApp" / "BeamLinkEngine.swift"
SWIFT_AGENT = bt.ROOT / "macos" / "BeamApp" / "BeamAgentServer.swift"


def read(path):
    return path.read_text(encoding="utf-8")


def code_only(text):
    """Source with // comments removed, so explanatory comments may name the old socket options."""
    return re.sub(r"//[^\n]*", "", text)


class ExclusiveBindSourceTests(unittest.TestCase):
    def test_windows_listener_is_exclusive_without_fallback(self):
        src = code_only(read(CS_LISTENER))
        self.assertIn("ExclusiveAddressUse = true", src)
        self.assertNotIn("SocketOptionName.ReuseAddress", src)
        self.assertNotIn("new TcpListener(IPAddress.Any, 0)", src)
        self.assertIn("BindError", src)

    def test_windows_beamlink_udp_is_exclusive(self):
        src = code_only(read(CS_LINK))
        self.assertIn("ExclusiveAddressUse = true", src)
        self.assertNotIn("SocketOptionName.ReuseAddress", src)

    def test_macos_sockets_have_no_reuseport(self):
        for path in (SWIFT_APP, SWIFT_LINK):
            self.assertNotIn("SO_REUSEPORT", code_only(read(path)), path.name)
        self.assertIn("bindError", code_only(read(SWIFT_APP)))

    def test_beamlink_receivers_drop_their_own_reflected_packets(self):
        # SEC-7: one key serves both directions, so a spoofer could reflect a computer's own sealed
        # datagrams back to it (for example its "set_mode auto" sent while switching Off).
        cs = code_only(read(CS_LINK))
        self.assertIn("_ctrlSender.IsOwnId(hdr.SenderId)", cs)
        self.assertIn("_audioSender.IsOwnId(hdr.SenderId)", cs)
        swift = code_only(read(SWIFT_LINK))
        self.assertIn("ctrlSender.isOwnId(opened.header.senderId)", swift)
        self.assertIn("audioSender.isOwnId(opened.header.senderId)", swift)

    def test_accept_loops_back_off(self):
        self.assertNotRegex(code_only(read(SWIFT_APP)), r"if cfd < 0 \{ continue \}")
        self.assertIn("acceptFailures", code_only(read(SWIFT_APP)))
        self.assertIn("failures", code_only(read(CS_LISTENER)))


class RequestCapSourceTests(unittest.TestCase):
    def test_header_body_and_connection_caps(self):
        for path in (CS_LISTENER, SWIFT_APP):
            src = code_only(read(path))
            self.assertIn("431 Request Header Fields Too Large", src, path.name)
            self.assertIn("413 Content Too Large", src, path.name)
            self.assertRegex(src, r"(?i)maxConnectionsPerIp", path.name)
            # LAN hosts must not be able to fill every slot and lock out loopback clients.
            self.assertRegex(src, r"(?i)loopbackReservedConnections", path.name)

    def test_server_proof_route_on_both_servers(self):
        self.assertIn("ServerProofRoute", read(CS_LISTENER))
        self.assertIn("serverProofRoute", read(SWIFT_APP))


class IntArgumentSourceTests(unittest.TestCase):
    def test_swift_never_converts_unchecked_doubles(self):
        # Int(d.rounded()) traps on 1e300; every JSON or config double goes through safeInt(), which
        # checks isFinite and the range first and is the only place left that converts.
        src = code_only(read(SWIFT_AGENT))
        self.assertEqual(src.count("Int(d.rounded())"), 1)
        self.assertNotIn("Int($0.rounded())", src)
        self.assertRegex(src, r"guard d\.isFinite, abs\(d\) <= Double\(argIntLimit\)")

    def test_csharp_guards_double_arguments(self):
        self.assertIn("double.IsFinite(dv)", read(CS_AGENT))


class PythonIntArgTests(StandaloneHarness, unittest.TestCase):
    def test_int_arg_accepts_numbers(self):
        f = self.mod.int_arg
        self.assertEqual(f({"v": 7}, "v"), 7)
        self.assertEqual(f({"v": 5.6}, "v"), 6)
        self.assertEqual(f({"v": " -3 "}, "v"), -3)
        self.assertEqual(f({"v": "12.4"}, "v"), 12)

    def test_int_arg_refuses_junk(self):
        for bad in (1e300, float("inf"), float("nan"), "inf", "1e300", "abc", None, True, [1], {"a": 1}, 10 ** 30):
            with self.assertRaises(self.mod.ArgumentError, msg=repr(bad)):
                self.mod.int_arg({"v": bad}, "v")

    def rpc(self, args):
        req = {"jsonrpc": "2.0", "id": 7, "method": "tools/call", "params": {"name": "beam_volume", "arguments": args}}
        return self.mod.handle_standalone_rpc(req)

    def test_huge_volume_is_an_error_not_a_crash(self):
        resp = self.rpc({"action": "set", "value": 1e300})
        self.assertTrue(resp["result"]["isError"])
        self.assertEqual(resp["result"]["structuredContent"]["error"], "invalid_argument")
        self.assertEqual(self.soap, [])

    def test_non_object_arguments_and_params(self):
        resp = self.rpc([1, 2])
        self.assertEqual(resp["error"]["code"], -32602)
        resp = self.mod.handle_standalone_rpc({"jsonrpc": "2.0", "id": 8, "method": "tools/call", "params": "x"})
        self.assertEqual(resp["error"]["code"], -32602)


class PythonServeStdioTests(StandaloneHarness, unittest.TestCase):
    def run_stdio(self, lines):
        out = io.StringIO()
        with mock.patch.object(self.mod, "proxy_to_desktop_mcp", lambda line: None), \
                mock.patch.object(self.mod.sys, "stdin", io.StringIO("".join(l + "\n" for l in lines))), \
                mock.patch.object(self.mod.sys, "stdout", out):
            self.assertEqual(self.mod.serve_stdio(), 0)
        return [json.loads(l) for l in out.getvalue().splitlines() if l.strip()]

    def test_bad_requests_get_errors_and_the_server_keeps_going(self):
        real = self.mod.handle_standalone_rpc
        calls = {"n": 0}

        def flaky(req):
            calls["n"] += 1
            if calls["n"] == 1:
                raise RuntimeError("boom")
            return real(req)

        with mock.patch.object(self.mod, "handle_standalone_rpc", flaky):
            out = self.run_stdio([
                '{"jsonrpc":"2.0","id":1,"method":"ping"}',
                '[1,2,3]',
                '{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"beam_volume","arguments":{"action":"set","value":1e300}}}',
                '{"jsonrpc":"2.0","id":3,"method":"ping"}',
            ])
        self.assertEqual(out[0]["id"], 1)
        self.assertEqual(out[0]["error"]["code"], -32603)
        self.assertNotIn("boom", out[0]["error"]["message"])
        self.assertEqual(out[1]["error"]["code"], -32600)
        self.assertTrue(out[2]["result"]["isError"])
        self.assertEqual(out[3], {"jsonrpc": "2.0", "id": 3, "result": {}})


if __name__ == "__main__":
    unittest.main()
