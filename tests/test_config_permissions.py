"""
config.json holds tokens and keys: the POSIX writers keep it owner-only, and what agents can read of it
(beam://config) is an allowlist with secrets redacted.

The mode tests run on POSIX only (Windows relies on the profile ACL). The Swift store is covered when
BEAM_SWIFT_CONFIG_TOOL points at a compiled macos/tests/config-tool.
Run with:  python -m unittest discover -s tests
"""
from __future__ import annotations

import json
import os
import stat
import tempfile
import unittest
from pathlib import Path

import beamtesting as bt

POSIX = os.name == "posix"


def mode_of(path: Path) -> int:
    return stat.S_IMODE(path.stat().st_mode)


class OwnerOnlyWrites:
    """Mixin: subclasses implement set_key(key, value) for one writer."""

    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.path = Path(self._tmp.name) / "cfg" / "config.json"

    def set_key(self, key, value):
        raise NotImplementedError

    def test_new_file_is_0600_in_a_0700_directory(self):
        self.set_key("agent_remote_token", "placeholder-token-value")
        self.assertEqual(mode_of(self.path), 0o600)
        self.assertEqual(mode_of(self.path.parent), 0o700)

    def test_world_readable_file_is_tightened_on_save(self):
        self.path.parent.mkdir(parents=True)
        self.path.write_text(json.dumps({"beam_room": "Den"}), encoding="utf-8")
        os.chmod(self.path, 0o644)
        self.set_key("beam_room", "Office")
        self.assertEqual(mode_of(self.path), 0o600)
        self.assertEqual(json.loads(self.path.read_text(encoding="utf-8"))["beam_room"], "Office")
        self.assertEqual(bt.leftovers(self.path), [])


@unittest.skipUnless(POSIX, "file modes are POSIX only")
class McpScriptOwnerOnly(OwnerOnlyWrites, unittest.TestCase):
    def set_key(self, key, value):
        self.assertTrue(bt.load_script("mcp", self.path).update_config({key: value}))


@unittest.skipUnless(POSIX, "file modes are POSIX only")
class MacCliOwnerOnly(OwnerOnlyWrites, unittest.TestCase):
    def set_key(self, key, value):
        self.assertTrue(bt.load_script("cli", self.path).update_config({key: value}))


@unittest.skipUnless(POSIX and bt.swift_config_tool(), "set BEAM_SWIFT_CONFIG_TOOL to a compiled macos/tests/config-tool")
class SwiftStoreOwnerOnly(OwnerOnlyWrites, unittest.TestCase):
    def set_key(self, key, value):
        res = bt.run_tool([str(bt.swift_config_tool()), "set", key, json.dumps(value)], self.path)
        self.assertEqual(res.returncode, 0, res.stdout + res.stderr)


class SanitizedConfig(unittest.TestCase):
    """beam://config in the stdio MCP server: the same allowlist as BeamWin and Beam.app."""

    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.mod = bt.load_script("mcp", Path(self._tmp.name) / "config.json")

    def test_secrets_are_redacted_and_unknown_keys_dropped(self):
        cfg = {
            "beam_ip": "192.0.2.10",
            "link_key": "placeholder-link-key-0123456789",
            "pixel_control_token": "placeholder-pixel-token",
            "agent_remote_token": "   ",
            "pixel_usb_serial": "PLACEHOLDER-SERIAL",
            "pixel_lan_ip": "192.0.2.30",
            "some_future_secret": "placeholder-future-secret",
            "beam_room": "Den<script>",
            "agent_max_volume": 500,
        }
        out = self.mod.sanitized_config(cfg)
        self.assertEqual(out["beam_ip"], "192.0.2.10")
        self.assertEqual(out["link_key"], "***REDACTED***")
        self.assertEqual(out["pixel_control_token"], "***REDACTED***")
        self.assertEqual(out["agent_remote_token"], "")
        for hidden in ("pixel_usb_serial", "pixel_lan_ip", "some_future_secret"):
            self.assertNotIn(hidden, out)
        self.assertEqual(out["beam_room"], "Denscript")
        self.assertEqual(out["agent_max_volume"], 100)
        self.assertIs(out["agent_mcp_enabled"], True)
        text = json.dumps(out)
        self.assertNotIn("placeholder", text)
        self.assertNotIn("PLACEHOLDER", text)

    def test_allowlist_keys_exist_in_the_schema(self):
        schema = json.loads((bt.ROOT / "config" / "config.schema.json").read_text(encoding="utf-8"))
        unknown = [k for k in self.mod.SANITIZED_CONFIG_KEYS if k not in schema["properties"]]
        self.assertEqual(unknown, [])
        for key in self.mod.SECRET_CONFIG_KEYS:
            self.assertIn(key, self.mod.SANITIZED_CONFIG_KEYS)


if __name__ == "__main__":
    unittest.main()
