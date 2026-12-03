"""
Output device roles (which output is the S/PDIF adapter for the Beam, the speakers, the headphones)
follow one set of rules on every platform: pinned device IDs first, then the configurable name
patterns, then the built-in lists in config/device-patterns.json (ENG-13, FEAT-8, COR-26).

- The Python CLI (macos/cli/sonos-beam) always runs the shared fixtures in tests/fixtures/device-roles.json.
- BeamWin.exe --devices classify runs them when BEAMWIN_EXE is set.
- macos/tests/device-roles-tool runs them when BEAM_SWIFT_DEVICE_ROLES_TOOL is set (CI on macOS).
- The built-in lists in DeviceRoles.cs, DeviceRoles.swift and the CLI must equal config/device-patterns.json.

No audio hardware is touched: devices are passed in as (id, name) pairs.
Run with:  python -m unittest discover -s tests
"""
from __future__ import annotations

import json
import os
import re
import subprocess
import tempfile
import unittest
from pathlib import Path
from typing import Any, Dict, List

import beamtesting as bt

PATTERNS = json.loads((bt.ROOT / "config" / "device-patterns.json").read_text(encoding="utf-8"))
FIXTURES = json.loads((bt.ROOT / "tests" / "fixtures" / "device-roles.json").read_text(encoding="utf-8"))["cases"]
LISTS = ("spdif", "speakers", "headphones", "virtual", "hands_free")


def swift_roles_tool():
    value = os.environ.get("BEAM_SWIFT_DEVICE_ROLES_TOOL", "").strip()
    return Path(value) if value and Path(value).is_file() else None


def payload(case: Dict[str, Any]) -> str:
    return json.dumps({"config": case["config"], "devices": [{"id": d[0], "name": d[1]} for d in case["devices"]]})


class FixtureRunner:
    """Mixin: subclasses implement roles(case) -> {id: role}."""

    def roles(self, case: Dict[str, Any]) -> Dict[str, str]:
        raise NotImplementedError

    def test_shared_fixtures(self):
        for case in FIXTURES:
            got = self.roles(case)
            for dev_id, name, expected in case["devices"]:
                with self.subTest(case=case["name"], device=name):
                    self.assertEqual(got.get(dev_id), expected)


class PythonCliRoles(FixtureRunner, unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.mod = bt.load_script("cli", Path(self._tmp.name) / "cfg" / "config.json")

    def roles(self, case):
        policy = self.mod.DeviceRolePolicy(case["config"])
        return {d[0]: policy.classify(d[1], d[0]) for d in case["devices"]}

    def test_pinned_headphones_are_picked_first(self):
        cfg_path = Path(self._tmp.name) / "cfg" / "config.json"
        cfg_path.parent.mkdir(parents=True, exist_ok=True)
        cfg_path.write_text(json.dumps({"device_role_headphones": ["uid-dac"]}), encoding="utf-8")
        self.mod.list_output_devices = lambda: [
            {"name": "AirPods Pro", "uid": "uid-air", "is_default": False},
            {"name": "USB Audio DAC", "uid": "uid-dac", "is_default": False},
        ]
        self.assertEqual(self.mod.find_headphones_device()["name"], "USB Audio DAC")

    def test_spdif_follows_the_pin_not_the_name(self):
        cfg_path = Path(self._tmp.name) / "cfg" / "config.json"
        cfg_path.parent.mkdir(parents=True, exist_ok=True)
        cfg_path.write_text(json.dumps({"device_role_spdif": "uid-hdmi"}), encoding="utf-8")
        self.mod.list_output_devices = lambda: [
            {"name": "USB SPDIF Adapter", "uid": "uid-usb", "is_default": False},
            {"name": "Digital Audio (HDMI)", "uid": "uid-hdmi", "is_default": False},
        ]
        self.assertEqual(self.mod.find_spdif_device()["name"], "Digital Audio (HDMI)")


@unittest.skipUnless(bt.beamwin_exe(), "set BEAMWIN_EXE to a built BeamWin.exe to run the C# role tests")
class BeamWinRoles(FixtureRunner, unittest.TestCase):
    def roles(self, case):
        with tempfile.TemporaryDirectory() as tmp:
            env = dict(os.environ)
            env[bt.CONFIG_ENV] = str(Path(tmp) / "config.json")
            res = subprocess.run([str(bt.beamwin_exe()), "--devices", "classify"], input=payload(case), env=env,
                                 capture_output=True, text=True, timeout=60, encoding="utf-8")
        self.assertEqual(res.returncode, 0, res.stdout + res.stderr)
        return {row["id"]: row["role"] for row in json.loads(res.stdout)}


@unittest.skipUnless(swift_roles_tool(), "set BEAM_SWIFT_DEVICE_ROLES_TOOL to a compiled macos/tests/device-roles-tool")
class SwiftRoles(FixtureRunner, unittest.TestCase):
    def roles(self, case):
        res = subprocess.run([str(swift_roles_tool())], input=payload(case), capture_output=True, text=True,
                             timeout=60, encoding="utf-8")
        self.assertEqual(res.returncode, 0, res.stdout + res.stderr)
        return {row["id"]: row["role"] for row in json.loads(res.stdout)}


def _string_list(literal: str) -> List[str]:
    """The string literals of a C#/Swift/Python list literal, unescaped."""
    return [json.loads('"' + m + '"') for m in re.findall(r'"((?:[^"\\]|\\.)*)"', literal)]


class BuiltinListsMatchSpec(unittest.TestCase):
    """config/device-patterns.json is the source; each platform's copy must equal it."""

    def test_csharp_copy(self):
        src = (bt.ROOT / "windows" / "BeamWin" / "Services" / "DeviceRoles.cs").read_text(encoding="utf-8")
        names = {"spdif": "BuiltinSpdif", "speakers": "BuiltinSpeakers", "headphones": "BuiltinHeadphones",
                 "virtual": "BuiltinVirtual", "hands_free": "BuiltinHandsFree"}
        for key, field in names.items():
            m = re.search(r"string\[\] " + field + r"\s*=\s*\{(.*?)\};", src, re.S)
            self.assertIsNotNone(m, field)
            self.assertEqual(_string_list(m.group(1)), PATTERNS[key], field)

    def test_swift_copy(self):
        src = (bt.ROOT / "macos" / "BeamApp" / "DeviceRoles.swift").read_text(encoding="utf-8")
        names = {"spdif": "builtinSpdif", "speakers": "builtinSpeakers", "headphones": "builtinHeadphones",
                 "virtual": "builtinVirtual", "hands_free": "builtinHandsFree"}
        for key, field in names.items():
            m = re.search(r"static let " + field + r"\s*=\s*\[(.*?)\]\n", src, re.S)
            self.assertIsNotNone(m, field)
            self.assertEqual(_string_list(m.group(1)), PATTERNS[key], field)

    def test_python_copy(self):
        with tempfile.TemporaryDirectory() as tmp:
            mod = bt.load_script("cli", Path(tmp) / "config.json")
        for key in LISTS:
            self.assertEqual(list(mod.DEVICE_PATTERNS_BUILTIN[key]), PATTERNS[key], key)

    def test_spec_patterns_compile(self):
        for key in LISTS:
            for p in PATTERNS[key]:
                re.compile(p)


if __name__ == "__main__":
    unittest.main()
