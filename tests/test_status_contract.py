"""
The GET /beamlink and GET /pixel-audio JSON is a contract between three code bases (ENG-8, FEAT-21):
BeamWin and Beam.app emit it, BeamPixel reads it to pick a host. The schemas live in docs/schemas/.

- Both engines (BeamLinkEngine.cs / .swift, BeamPixelAudioEngine.cs / .swift) emit every required
  field and nothing the schema does not list.
- Every field BeamPixel reads is in the schema.
- The committed sample payloads in tests/fixtures/ validate against the schema; the Android unit test
  BeamlinkStatusParseTest parses the same files through BeamHostClient.parseBeamlinkStatus.

Source-level only: no app is started and nothing touches the network.
Run with:  python -m unittest discover -s tests
"""
from __future__ import annotations

import json
import re
import unittest
from typing import Any, Dict, List, Set

import beamtesting as bt

SCHEMAS = bt.ROOT / "docs" / "schemas"
FIXTURES = bt.ROOT / "tests" / "fixtures"
ANDROID = bt.ROOT / "android" / "BeamPixel" / "app" / "src" / "main" / "java" / "us" / "thisness" / "beampixel"


def load_json(path) -> Dict[str, Any]:
    return json.loads(path.read_text(encoding="utf-8"))


BEAMLINK = load_json(SCHEMAS / "beamlink-status.schema.json")
PIXEL = load_json(SCHEMAS / "pixel-audio-status.schema.json")

_TYPES = {
    "string": lambda v: isinstance(v, str),
    "boolean": lambda v: isinstance(v, bool),
    "integer": lambda v: isinstance(v, int) and not isinstance(v, bool),
    "number": lambda v: isinstance(v, (int, float)) and not isinstance(v, bool),
}


def validate(schema: Dict[str, Any], doc: Dict[str, Any]) -> List[str]:
    """The subset of JSON Schema the two status schemas use (no dependency on jsonschema)."""
    errors = [f"missing {k}" for k in schema["required"] if k not in doc]
    props = schema["properties"]
    for key, value in doc.items():
        rule = props.get(key)
        if rule is None:
            if schema.get("additionalProperties") is False:
                errors.append(f"unexpected {key}")
            continue
        if "type" in rule and not _TYPES[rule["type"]](value):
            errors.append(f"{key}: {value!r} is not {rule['type']}")
        if "enum" in rule and value not in rule["enum"]:
            errors.append(f"{key}: {value!r} not in {rule['enum']}")
        if "minimum" in rule and isinstance(value, (int, float)) and value < rule["minimum"]:
            errors.append(f"{key}: {value!r} below {rule['minimum']}")
    return errors


def block(text: str, start: str, end: str) -> str:
    i = text.index(start)
    j = text.index(end, i + len(start))
    return text[i + len(start):j]


def csharp_keys(path, signature: str) -> Set[str]:
    text = path.read_text(encoding="utf-8")
    body = block(text[text.index(signature):], "var payload = new", "};")
    return set(re.findall(r"^\s*([a-z][a-z0-9_]*)\s*(?:=|,|$)", body, re.M))


def swift_keys(path, signature: str) -> Set[str]:
    text = path.read_text(encoding="utf-8")
    body = block(text[text.index(signature):], "let dict: [String: Any] = [", "\n        ]")
    return set(re.findall(r'^\s*"([a-z][a-z0-9_]*)"\s*:', body, re.M))


def kotlin_reads(text: str) -> Set[str]:
    return set(re.findall(r'\b(?:opt\w+|has)\("([a-z][a-z0-9_]*)"', text))


class EmitterContract(unittest.TestCase):
    def check(self, schema: Dict[str, Any], keys: Set[str], where: str):
        self.assertTrue(keys, f"{where}: no keys found (did the emitter move?)")
        self.assertEqual(set(), set(schema["required"]) - keys, f"{where} does not emit")
        self.assertEqual(set(), keys - set(schema["properties"]), f"{where} emits fields the schema lacks")

    def test_beamlink_windows(self):
        keys = csharp_keys(bt.ROOT / "windows/BeamWin/Services/BeamLinkEngine.cs", "public byte[] GetStatusJsonBytes()")
        self.check(BEAMLINK, keys, "BeamLinkEngine.cs")

    def test_beamlink_macos(self):
        keys = swift_keys(bt.ROOT / "macos/BeamApp/BeamLinkEngine.swift", "func statusJSON() -> Data")
        self.check(BEAMLINK, keys, "BeamLinkEngine.swift")

    def test_beamlink_engines_agree(self):
        win = csharp_keys(bt.ROOT / "windows/BeamWin/Services/BeamLinkEngine.cs", "public byte[] GetStatusJsonBytes()")
        mac = swift_keys(bt.ROOT / "macos/BeamApp/BeamLinkEngine.swift", "func statusJSON() -> Data")
        deprecated = {k for k, v in BEAMLINK["properties"].items() if v.get("deprecated")}
        self.assertEqual(win - deprecated, mac - deprecated)

    def test_pixel_audio_windows(self):
        keys = csharp_keys(bt.ROOT / "windows/BeamWin/Services/BeamPixelAudioEngine.cs", "public byte[] GetStatusJsonBytes(bool ok = true)")
        self.check(PIXEL, keys, "BeamPixelAudioEngine.cs")

    def test_pixel_audio_macos(self):
        keys = swift_keys(bt.ROOT / "macos/BeamApp/BeamPixelAudioEngine.swift", "func statusJSON(ok: Bool = true) -> Data")
        self.check(PIXEL, keys, "BeamPixelAudioEngine.swift")


class ReaderContract(unittest.TestCase):
    def test_android_reads_only_schema_fields(self):
        text = (ANDROID / "BeamHostClient.kt").read_text(encoding="utf-8")
        beamlink = kotlin_reads(block(text, "internal fun parseBeamlinkStatus", "\n    )\n"))
        self.assertIn("local_has_spdif", beamlink)
        self.assertEqual(set(), beamlink - set(BEAMLINK["properties"]))
        pixel = kotlin_reads(block(text, "private fun parsePixelStatus", "\n    )\n"))
        pixel |= set(re.findall(r'pxResp\?\.opt\w+\("([a-z_]+)"', text))
        self.assertTrue(pixel)
        self.assertEqual(set(), pixel - set(PIXEL["properties"]))

    def test_android_reads_no_deprecated_field(self):
        text = (ANDROID / "BeamHostClient.kt").read_text(encoding="utf-8")
        deprecated = {k for k, v in BEAMLINK["properties"].items() if v.get("deprecated")}
        self.assertEqual(set(), kotlin_reads(text) & deprecated)


class Fixtures(unittest.TestCase):
    def test_beamlink_fixtures_validate(self):
        for name in ("beamlink-status.windows.json", "beamlink-status.macos.json"):
            with self.subTest(name=name):
                self.assertEqual([], validate(BEAMLINK, load_json(FIXTURES / name)))

    def test_pixel_fixture_validates(self):
        self.assertEqual([], validate(PIXEL, load_json(FIXTURES / "pixel-audio-status.json")))

    def test_validator_rejects_drift(self):
        doc = load_json(FIXTURES / "beamlink-status.windows.json")
        doc.pop("local_has_spdif")
        doc["blackhole_ready_typo"] = True
        doc["active_role"] = "primary"
        errors = validate(BEAMLINK, doc)
        self.assertIn("missing local_has_spdif", errors)
        self.assertIn("unexpected blackhole_ready_typo", errors)
        self.assertTrue(any(e.startswith("active_role") for e in errors))


if __name__ == "__main__":
    unittest.main()
