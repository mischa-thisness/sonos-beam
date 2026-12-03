"""
Speaker trust (SEC-14): anything on the LAN can answer on :1400, so speaker responses are capped
in size and time, and values placed in SOAP bodies are XML-escaped.

No network: responses and the SOAP transport are fakes, and the config lives in a temp directory.
Run with:  python -m unittest discover -s tests
"""
from __future__ import annotations

import json
import tempfile
import unittest
from pathlib import Path

import beamtesting as bt


class FakeResponse:
    """An http.client response stand-in that hands out `chunks` one read at a time."""

    def __init__(self, chunks):
        self.chunks = list(chunks)
        self.reads = 0

    def read1(self, n=-1):
        self.reads += 1
        return self.chunks.pop(0) if self.chunks else b""


class EndlessResponse(FakeResponse):
    def read1(self, n=-1):
        self.reads += 1
        return b"x" * 65536


class ReadCappedMixin:
    KIND = ""

    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.mod = bt.load_script(self.KIND, Path(self._tmp.name) / "config.json")

    def test_normal_response_is_returned_whole(self):
        body = self.mod.read_capped(FakeResponse([b"<root>", b"Sonos", b"</root>"]), timeout=2.0)
        self.assertEqual(body, b"<root>Sonos</root>")

    def test_endless_response_is_refused_at_the_cap(self):
        resp = EndlessResponse([])
        with self.assertRaises(ValueError):
            self.mod.read_capped(resp, timeout=2.0)
        self.assertLessEqual(resp.reads * 65536, self.mod.SONOS_MAX_RESPONSE_BYTES + 65536)

    def test_slow_trickle_is_refused_after_the_deadline(self):
        clock = [0.0]
        real_monotonic = self.mod.time.monotonic

        class Trickle(FakeResponse):
            def read1(self, n=-1):
                clock[0] += 1.0  # one byte per second, forever
                return b"x"

        self.mod.time.monotonic = lambda: clock[0]
        try:
            with self.assertRaises(TimeoutError):
                self.mod.read_capped(Trickle([]), timeout=2.0)
        finally:
            self.mod.time.monotonic = real_monotonic
        self.assertLessEqual(clock[0], 6.0)


class McpReadCapped(ReadCappedMixin, unittest.TestCase):
    KIND = "mcp"


class CliReadCapped(ReadCappedMixin, unittest.TestCase):
    KIND = "cli"


class McpSoapEscaping(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        path = Path(self._tmp.name) / "config.json"
        # A RINCON planted by a LAN host that answered discovery.
        path.write_text(json.dumps({"beam_ip": "192.0.2.10", "beam_rincon": "RINCON_X</CurrentURI><Evil/>",
                                    "agent_mcp_enabled": True}), encoding="utf-8")
        self.mod = bt.load_script("mcp", path)
        self.soap = []
        self.mod.sonos_soap = lambda ip, p, service, action, body="", timeout=2.5: self.soap.append((action, body)) or "<ok/>"

    def test_optical_uri_rincon_is_escaped(self):
        ok, _ = self.mod.execute_standalone_tool("beam_audio_route", {"optical_tv": True})
        self.assertTrue(ok)
        body = dict(self.soap)["SetAVTransportURI"]
        self.assertNotIn("<Evil/>", body)
        self.assertIn("&lt;Evil/&gt;", body)


if __name__ == "__main__":
    unittest.main()
