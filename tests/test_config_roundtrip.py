"""
Every writer of the shared config.json must change only the key it was asked to change:
unknown keys (added by a newer build or another platform) and all other values survive.

Also checks that config/config.schema.json, config/config.example.json and the per-platform
defaults agree.

Writers: the two Python scripts (always), BeamWin.exe when BEAMWIN_EXE is set, and the Swift
BeamConfigStore when BEAM_SWIFT_CONFIG_TOOL points at a compiled macos/tests/config-tool.
Run with:  python -m unittest discover -s tests
"""
from __future__ import annotations

import json
import re
import tempfile
import unittest
from pathlib import Path
from typing import Any, Dict

import beamtesting as bt

SCHEMA = json.loads((bt.ROOT / "config" / "config.schema.json").read_text(encoding="utf-8"))
EXAMPLE = json.loads((bt.ROOT / "config" / "config.example.json").read_text(encoding="utf-8"))

# Keys no implementation knows, of every JSON shape a future version might add.
UNKNOWN_KEYS: Dict[str, Any] = {
    "future_flag": True,
    "future_text": "kept as written",
    "future_number": 7,
    "future_list": ["192.0.2.40", "192.0.2.41"],
    "future_object": {"mode": "x", "levels": [1, 2, 3], "nested": {"on": False}},
    "future_null": None,
}


def start_config() -> Dict[str, Any]:
    """The example config with user data and unknown keys on top."""
    cfg = dict(EXAMPLE)
    cfg.update(bt.sample_config())
    cfg.update(UNKNOWN_KEYS)
    return cfg


class RoundTrip:
    """Mixin: subclasses implement set_key(key, value) for one writer."""

    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.path = Path(self._tmp.name) / "cfg" / "config.json"
        self.path.parent.mkdir(parents=True)
        self.start = start_config()
        self.path.write_text(json.dumps(self.start, indent=2) + "\n", encoding="utf-8")

    def set_key(self, key: str, value: Any) -> None:
        raise NotImplementedError

    def saved(self) -> Dict[str, Any]:
        return json.loads(self.path.read_text(encoding="utf-8"))

    def test_changing_one_key_changes_nothing_else(self):
        self.set_key("beam_room", "Studio")
        self.assertEqual(self.saved(), dict(self.start, beam_room="Studio"))
        self.assertEqual(bt.leftovers(self.path), [])

    def test_unknown_keys_survive_repeated_saves(self):
        self.set_key("agent_max_volume", 40)
        self.set_key("beam_ip", "192.0.2.11")
        saved = self.saved()
        for key, value in UNKNOWN_KEYS.items():
            self.assertIn(key, saved)
            self.assertEqual(saved[key], value, key)
        self.assertEqual(saved, dict(self.start, agent_max_volume=40, beam_ip="192.0.2.11"))

    def test_kill_switch_and_tokens_are_not_reset(self):
        self.set_key("beam_room", "Studio")
        saved = self.saved()
        self.assertIs(saved["agent_mcp_enabled"], False)
        self.assertEqual(saved["agent_max_volume"], 35)
        self.assertEqual(saved["agent_remote_token"], "test-agent-token")
        self.assertEqual(saved["pixel_control_token"], "test-pixel-token")
        self.assertEqual(saved["link_peer_ips"], ["192.0.2.20", "198.51.100.20"])


class McpScriptRoundTrip(RoundTrip, unittest.TestCase):
    def set_key(self, key, value):
        mod = bt.load_script("mcp", self.path)
        self.assertTrue(mod.update_config({key: value}))


class MacCliRoundTrip(RoundTrip, unittest.TestCase):
    def set_key(self, key, value):
        mod = bt.load_script("cli", self.path)
        self.assertTrue(mod.update_config({key: value}))


@unittest.skipUnless(bt.beamwin_exe(), "set BEAMWIN_EXE to a built BeamWin.exe to run the C# config tests")
class BeamWinRoundTrip(RoundTrip, unittest.TestCase):
    def set_key(self, key, value):
        res = bt.run_tool([str(bt.beamwin_exe()), "--config", "set", key, json.dumps(value)], self.path)
        self.assertEqual(res.returncode, 0, res.stdout + res.stderr)


@unittest.skipUnless(bt.swift_config_tool(), "set BEAM_SWIFT_CONFIG_TOOL to a compiled macos/tests/config-tool")
class SwiftStoreRoundTrip(RoundTrip, unittest.TestCase):
    def set_key(self, key, value):
        res = bt.run_tool([str(bt.swift_config_tool()), "set", key, json.dumps(value)], self.path)
        self.assertEqual(res.returncode, 0, res.stdout + res.stderr)

    def test_corrupt_file_is_kept_backed_up_and_never_overwritten(self):
        tool = str(bt.swift_config_tool())
        self.path.write_text('{ "beam_ip": "192.0.2.10", "agent_mcp_enabled": tru }\n', encoding="utf-8")
        before = self.path.read_bytes()
        check = bt.run_tool([tool, "check"], self.path)
        self.assertEqual(check.returncode, 3, check.stdout + check.stderr)
        self.assertEqual(check.stdout.strip(), "corrupt")
        self.assertEqual(bt.run_tool([tool, "get", "agent_mcp_enabled"], self.path).stdout.strip(), "false",
                         "must not fail open on the agent kill switch")
        self.assertEqual(bt.run_tool([tool, "set", "beam_ip", "192.0.2.99"], self.path).returncode, 3)
        self.assertEqual(self.path.read_bytes(), before)
        backups = bt.corrupt_backups(self.path)
        self.assertEqual(len(backups), 1)
        self.assertEqual(backups[0].read_bytes(), before)
        self.assertEqual(bt.leftovers(self.path), [])

    def test_missing_file_then_set_creates_it(self):
        tool = str(bt.swift_config_tool())
        self.path.unlink()
        self.assertEqual(bt.run_tool([tool, "check"], self.path).stdout.strip(), "missing")
        self.assertEqual(bt.run_tool([tool, "set", "agent_max_volume", "40"], self.path).returncode, 0)
        self.assertEqual(self.saved(), {"agent_max_volume": 40})


class SchemaAgreement(unittest.TestCase):
    """config.schema.json is the single source of key names, types and defaults."""

    PROPS: Dict[str, Dict[str, Any]] = SCHEMA["properties"]
    JSON_TYPES = {"string": str, "boolean": bool, "integer": int, "number": (int, float), "array": list}

    def test_schema_keeps_unknown_keys_legal(self):
        self.assertIs(SCHEMA.get("additionalProperties"), True)

    def test_every_default_matches_its_declared_type(self):
        for key, spec in self.PROPS.items():
            self.assertIn("default", spec, key)
            self.assertIsInstance(spec["default"], self.JSON_TYPES[spec["type"]], key)
            if spec["type"] in ("integer", "number"):
                self.assertNotIsInstance(spec["default"], bool, key)

    def test_example_config_is_exactly_the_schema_defaults(self):
        defaults = {key: spec["default"] for key, spec in self.PROPS.items()}
        self.assertEqual(EXAMPLE, defaults)
        self.assertEqual(list(EXAMPLE), list(defaults), "keep the example in schema order")

    def test_csharp_defaults_match_schema(self):
        source = (bt.ROOT / "windows" / "BeamWin" / "Services" / "BeamConfig.cs").read_text(encoding="utf-8")
        found = re.findall(
            r'\[JsonPropertyName\("([a-z_]+)"\)\]\s*public\s+([\w<>]+)\s+\w+\s*\{\s*get;\s*set;\s*\}\s*=\s*([^;]+);',
            source)
        csharp = {}
        for key, cs_type, literal in found:
            literal = literal.strip()
            if literal in ("true", "false"):
                value: Any = literal == "true"
            elif literal == "new()":
                value = []
            elif literal.startswith('"'):
                value = json.loads(literal)
            else:
                value = float(literal) if cs_type == "double" else int(literal)
            csharp[key] = (cs_type, value)
        self.assertEqual(sorted(csharp), sorted(self.PROPS), "BeamConfigData keys differ from the schema")
        cs_types = {"string": "string", "boolean": "bool", "integer": "int", "number": "double", "array": "List<string>"}
        for key, spec in self.PROPS.items():
            cs_type, value = csharp[key]
            self.assertEqual(cs_type, cs_types[spec["type"]], key)
            self.assertEqual(value, spec["default"], key)

    def test_swift_boolean_fallbacks_match_schema(self):
        pattern = re.compile(r'\["([a-z_]+)"\] as\? Bool\)? *\?\? *(true|false)')
        checked = 0
        for path in sorted((bt.ROOT / "macos" / "BeamApp").glob("*.swift")):
            for key, literal in pattern.findall(path.read_text(encoding="utf-8")):
                if key in self.PROPS:
                    checked += 1
                    self.assertEqual(literal == "true", self.PROPS[key]["default"], f"{path.name}: {key}")
        self.assertGreaterEqual(checked, 5, "the Swift fallback pattern no longer matches the sources")

    def test_python_fallbacks_match_schema(self):
        pattern = re.compile(r'\.get\("([a-z_]+)", *(True|False|-?\d+|"[^"]*")\)')
        checked = 0
        for path in bt.PYTHON_SCRIPTS.values():
            for key, literal in pattern.findall(path.read_text(encoding="utf-8")):
                if key in self.PROPS:
                    checked += 1
                    value = {"True": True, "False": False}.get(literal, None)
                    if value is None:
                        value = json.loads(literal)
                    self.assertEqual(value, self.PROPS[key]["default"], f"{path.name}: {key}")
        self.assertGreaterEqual(checked, 3, "the Python fallback pattern no longer matches the sources")


if __name__ == "__main__":
    unittest.main()
