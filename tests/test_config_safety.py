"""
A config.json that cannot be parsed must never be replaced by defaults.

Covers the two Python writers (mcp/sonos_beam_mcp.py, macos/cli/sonos-beam) and, when BEAMWIN_EXE
points at a built BeamWin.exe, the C# writer through `BeamWin.exe --config`.
Run with:  python -m unittest discover -s tests
"""
from __future__ import annotations

import ipaddress
import json
import os
import tempfile
import time
import unittest
from pathlib import Path

import beamtesting as bt

BROKEN = '{\n  "beam_ip": "192.0.2.10",\n  "agent_mcp_enabled": false,\n  "agent_max_volume": 35,,\n}\n'


class PythonWriterSafety:
    """Mixin: subclasses set KIND to a key of beamtesting.PYTHON_SCRIPTS."""

    KIND = ""

    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.path = Path(self._tmp.name) / "cfg" / "config.json"
        self.mod = bt.load_script(self.KIND, self.path)

    def write(self, text: str) -> None:
        self.path.parent.mkdir(parents=True, exist_ok=True)
        self.path.write_text(text, encoding="utf-8")

    def test_missing_file_gives_defaults_and_first_save_creates_it(self):
        self.assertEqual(self.mod.load_config(), {})
        self.assertEqual(self.mod.config_state(), "missing")
        self.assertTrue(self.mod.update_config({"beam_ip": "192.0.2.10"}))
        self.assertEqual(json.loads(self.path.read_text(encoding="utf-8")), {"beam_ip": "192.0.2.10"})
        self.assertEqual(bt.leftovers(self.path), [])

    def test_empty_file_counts_as_missing(self):
        self.write("  \n")
        self.assertEqual(self.mod.load_config(), {})
        self.assertEqual(self.mod.config_state(), "missing")
        self.assertTrue(self.mod.update_config({"beam_room": "Den"}))
        self.assertEqual(self.mod.load_config(), {"beam_room": "Den"})

    def test_corrupt_file_is_kept_backed_up_and_never_overwritten(self):
        self.write(BROKEN)
        before = self.path.read_bytes()

        cfg = self.mod.load_config()
        self.assertEqual(self.mod.config_state(), "corrupt")
        self.assertIs(cfg.get("agent_mcp_enabled"), False, "must not fail open on the agent kill switch")
        self.assertNotIn("192.0.2.10", self.mod.config_problem() or "", "problem text must not echo file contents")

        self.assertFalse(self.mod.update_config({"beam_ip": "192.0.2.99"}))
        self.assertFalse(self.mod.save_config({"beam_ip": "192.0.2.99"}))
        self.assertEqual(self.path.read_bytes(), before)

        backups = bt.corrupt_backups(self.path)
        self.assertEqual(len(backups), 1)
        self.assertEqual(backups[0].read_bytes(), before)

        self.mod.load_config()
        self.mod.update_config({"beam_ip": "192.0.2.99"})
        self.assertEqual(len(bt.corrupt_backups(self.path)), 1, "the same bad file is backed up once")
        self.assertEqual(bt.leftovers(self.path), [])

    def test_non_object_root_is_corrupt(self):
        self.write("[1, 2, 3]\n")
        self.mod.load_config()
        self.assertEqual(self.mod.config_state(), "corrupt")
        self.assertFalse(self.mod.update_config({"beam_ip": "192.0.2.99"}))
        self.assertEqual(self.path.read_text(encoding="utf-8"), "[1, 2, 3]\n")

    def test_last_good_config_survives_a_later_typo_and_saving_resumes_once_fixed(self):
        good = bt.sample_config()
        self.write(json.dumps(good, indent=2))
        self.assertEqual(self.mod.load_config(), good)

        self.write(BROKEN)
        self.assertEqual(self.mod.load_config(), good, "last good in-memory config keeps being used")
        self.assertFalse(self.mod.update_config({"agent_max_volume": 90}))

        self.write(json.dumps(good, indent=2))
        self.assertTrue(self.mod.update_config({"agent_max_volume": 40}))
        self.assertEqual(self.mod.config_state(), "ok")
        self.assertIsNone(self.mod.config_problem())
        expected = dict(good, agent_max_volume=40)
        self.assertEqual(json.loads(self.path.read_text(encoding="utf-8")), expected)

    def test_utf8_bom_is_accepted(self):
        self.path.parent.mkdir(parents=True, exist_ok=True)
        self.path.write_bytes(b"\xef\xbb\xbf" + json.dumps({"beam_room": "Den"}).encode("utf-8"))
        self.assertEqual(self.mod.load_config(), {"beam_room": "Den"})
        self.assertEqual(self.mod.config_state(), "ok")

    def test_update_merges_into_the_file_as_it_is_now(self):
        self.write(json.dumps({"beam_ip": "192.0.2.10"}))
        self.mod.load_config()
        # Another writer adds a key after this process last read the file.
        self.write(json.dumps({"beam_ip": "192.0.2.10", "link_peer_ips": ["192.0.2.20"]}))
        self.assertTrue(self.mod.update_config({"beam_room": "Den"}))
        self.assertEqual(json.loads(self.path.read_text(encoding="utf-8")),
                         {"beam_ip": "192.0.2.10", "link_peer_ips": ["192.0.2.20"], "beam_room": "Den"})


class McpScriptSafety(PythonWriterSafety, unittest.TestCase):
    KIND = "mcp"

    def test_discover_pin_reports_when_config_cannot_be_saved(self):
        self.write(BROKEN)
        # The documentation address stands in for a LAN subnet of this computer (SEC-14 set_ip check).
        self.mod._local_ipv4_networks = lambda: (ipaddress.IPv4Network("192.0.2.0/24"),)
        self.mod.sonos_get = lambda ip, path, *a, **k: (
            "<root><device><manufacturer>Sonos</manufacturer><roomName>Den</roomName>"
            "<modelName>Sonos Beam</modelName><UDN>uuid:RINCON_000E58A1B2C301400</UDN></device></root>")
        # A corrupt config reads as agents off, so the stdio fallback refuses outright (COR-11) ...
        ok, result = self.mod.execute_standalone_tool("beam_discover", {"set_ip": "192.0.2.10"})
        self.assertFalse(ok)
        self.assertEqual(result.get("error"), "agent_mcp_disabled")
        self.assertEqual(self.path.read_text(encoding="utf-8"), BROKEN)
        # ... and a file that breaks after the kill switch was read is still never overwritten.
        ok, result = self.mod.execute_standalone_tool("beam_discover", {"set_ip": "192.0.2.10"},
                                                      cfg={"agent_mcp_enabled": True})
        self.assertFalse(ok)
        self.assertEqual(result.get("error"), "config_not_saved")
        self.assertEqual(self.path.read_text(encoding="utf-8"), BROKEN)


class MacCliSafety(PythonWriterSafety, unittest.TestCase):
    KIND = "cli"


@unittest.skipUnless(bt.beamwin_exe(), "set BEAMWIN_EXE to a built BeamWin.exe to run the C# config tests")
class BeamWinSafety(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.path = Path(self._tmp.name) / "cfg" / "config.json"
        self.exe = str(bt.beamwin_exe())
        probe = bt.run_tool([self.exe, "--config", "path"], self.path)
        self.assertEqual(probe.returncode, 0, probe.stderr)
        self.assertEqual(Path(probe.stdout.strip()), self.path, "BeamWin.exe must honour SONOS_BEAM_CONFIG")

    def config(self, *args: str):
        return bt.run_tool([self.exe, "--config", *args], self.path)

    def write(self, text: str) -> None:
        self.path.parent.mkdir(parents=True, exist_ok=True)
        self.path.write_text(text, encoding="utf-8")

    def test_missing_file_then_set_creates_it(self):
        self.assertEqual(self.config("check").returncode, 0)
        self.assertFalse(self.path.exists(), "check must not create the file")
        res = self.config("set", "agent_max_volume", "40")
        self.assertEqual(res.returncode, 0, res.stderr)
        self.assertEqual(json.loads(self.path.read_text(encoding="utf-8"))["agent_max_volume"], 40)
        self.assertEqual(bt.leftovers(self.path), [])

    def test_corrupt_file_is_kept_backed_up_and_never_overwritten(self):
        self.write('{ "beam_ip": "192.0.2.10", "agent_mcp_enabled": tru }\n')
        before = self.path.read_bytes()

        check = self.config("check", "--json")
        self.assertEqual(check.returncode, 3, check.stdout + check.stderr)
        self.assertEqual(json.loads(check.stdout)["state"], "corrupt")
        self.assertNotIn("192.0.2.10", check.stdout + check.stderr, "problem text must not echo file contents")

        self.assertEqual(self.config("get", "agent_mcp_enabled").stdout.strip(), "false",
                         "must not fail open on the agent kill switch")
        res = self.config("set", "beam_ip", "192.0.2.99")
        self.assertEqual(res.returncode, 3, res.stdout + res.stderr)
        self.assertEqual(self.path.read_bytes(), before)

        backups = bt.corrupt_backups(self.path)
        self.assertEqual(len(backups), 1)
        self.assertEqual(backups[0].read_bytes(), before)
        self.assertEqual(bt.leftovers(self.path), [])

    def test_hand_edit_slips_are_tolerated(self):
        # Trailing comma, a comment, an integer written as 50.0 and an explicit null string.
        self.write('{\n  // peer list\n  "link_peer_ips": ["192.0.2.20",],\n'
                   '  "agent_max_volume": 50.0,\n  "beam_rincon": null,\n  "agent_mcp_enabled": false,\n}\n')
        self.assertEqual(self.config("check").returncode, 0)
        self.assertEqual(self.config("get", "agent_max_volume").stdout.strip(), "50")
        self.assertEqual(self.config("get", "beam_rincon").stdout.strip(), '""')
        res = self.config("set", "beam_room", "Den")
        self.assertEqual(res.returncode, 0, res.stderr)
        saved = json.loads(self.path.read_text(encoding="utf-8"))
        self.assertEqual(saved["link_peer_ips"], ["192.0.2.20"])
        self.assertIs(saved["agent_mcp_enabled"], False)
        self.assertEqual(saved["beam_room"], "Den")
        self.assertEqual(bt.corrupt_backups(self.path), [])

    def test_wrong_type_blocks_saving_instead_of_resetting(self):
        self.write(json.dumps(dict(bt.sample_config(), link_peer_ips="192.0.2.20")))
        before = self.path.read_bytes()
        self.assertEqual(self.config("check").returncode, 3)
        self.assertEqual(self.config("set", "beam_room", "Den").returncode, 3)
        self.assertEqual(self.path.read_bytes(), before)

    def test_set_rejects_unknown_keys_and_bad_values(self):
        self.write(json.dumps(bt.sample_config()))
        before = self.path.read_bytes()
        self.assertEqual(self.config("set", "no_such_key", "1").returncode, 2)
        self.assertEqual(self.config("set", "agent_mcp_enabled", "maybe").returncode, 2)
        self.assertEqual(self.path.read_bytes(), before)

    def test_waits_for_the_cross_process_writer_lock(self):
        mod = bt.load_script("mcp", self.path)
        self.write(json.dumps(bt.sample_config()))
        with mod._config_file_lock():
            started = time.monotonic()
            res = self.config("set", "agent_max_volume", "45")
            elapsed = time.monotonic() - started
        # BeamWin waits up to 2 s for the lock, then writes anyway (the rename is atomic).
        self.assertEqual(res.returncode, 0, res.stderr)
        self.assertGreaterEqual(elapsed, 1.5, "BeamWin did not wait for the lock held by the Python writer")
        self.assertEqual(json.loads(self.path.read_text(encoding="utf-8"))["agent_max_volume"], 45)


if __name__ == "__main__":
    unittest.main()
