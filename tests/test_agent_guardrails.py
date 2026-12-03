"""
Agent tool guardrails (SEC-10): every state-changing tool is annotated destructiveHint=true, agents
have no `force` override for the volume ceiling, agent gain stops at 100 %, and the Python stdio
server parses boolean arguments strictly. The tool lists of the C# and Swift servers are checked at
source level; the Python stdio fallback is exercised with fake speaker calls.

No network: sonos_soap / standalone_status are replaced by fakes and the config lives in a temp directory.
Run with:  python -m unittest discover -s tests
"""
from __future__ import annotations

import json
import re
import tempfile
import unittest
from pathlib import Path

import beamtesting as bt

CS_SERVER = bt.ROOT / "windows" / "BeamWin" / "Services" / "BeamAgentServer.cs"
SWIFT_SERVER = bt.ROOT / "macos" / "BeamApp" / "BeamAgentServer.swift"


class StandaloneHarness:
    """Mixin: a fresh copy of mcp/sonos_beam_mcp.py on a temp config, with the speaker faked."""

    CONFIG = {"beam_ip": "192.0.2.10", "beam_rincon": "RINCON_000E58A1B2C301400", "agent_max_volume": 50}

    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        path = Path(self._tmp.name) / "cfg" / "config.json"
        path.parent.mkdir(parents=True)
        path.write_text(json.dumps(self.CONFIG), encoding="utf-8")
        self.mod = bt.load_script("mcp", path)
        self.soap = []
        self.speaker_volume = 30
        self.speaker_online = True
        self.speaker_muted = False

        def fake_soap(ip, path_, service, action, body="", timeout=2.5):
            self.soap.append((action, body))
            return "<ok/>"

        def fake_status():
            return {"sonos": {"online": self.speaker_online, "volume": self.speaker_volume, "muted": self.speaker_muted}}

        self.mod.sonos_soap = fake_soap
        self.mod.standalone_status = fake_status

    def call(self, name, args):
        return self.mod.execute_standalone_tool(name, args)

    def actions(self):
        return [a for a, _ in self.soap]


class ToolAnnotationTests(unittest.TestCase):
    def test_python_tools_are_destructive_unless_read_only(self):
        with tempfile.TemporaryDirectory() as tmp:
            mod = bt.load_script("mcp", Path(tmp) / "config.json")
        for tool in mod.TOOLS_SPEC:
            ann = tool["annotations"]
            with self.subTest(tool["name"]):
                self.assertIs(ann["destructiveHint"], not ann["readOnlyHint"])
                self.assertNotIn("force", tool["inputSchema"]["properties"])
        by_name = {t["name"]: t["annotations"] for t in mod.TOOLS_SPEC}
        self.assertIs(by_name["beam_status"]["readOnlyHint"], True)
        self.assertIs(by_name["beam_status"]["destructiveHint"], False)
        for name in ("beam_discover", "beam_link", "beam_android_audio"):
            self.assertIs(by_name[name]["openWorldHint"], True, name)

    def test_csharp_tool_list_has_no_force_and_derives_destructive(self):
        src = CS_SERVER.read_text(encoding="utf-8")
        self.assertIn('["destructiveHint"] = !readOnly', src)
        self.assertNotRegex(src, r'\["force"\]\s*=\s*Prop\(')
        self.assertNotRegex(src, r'GetBool\(args,\s*"force"')
        self.assertNotIn("0, 150) / 100.0", src, "agent gain must stop at AgentMaxGainPercent")

    def test_swift_tool_list_has_no_force_and_derives_destructive(self):
        src = SWIFT_SERVER.read_text(encoding="utf-8")
        self.assertIn('"destructiveHint": !readOnly', src)
        self.assertNotRegex(src, r'"force":\s*prop\(')
        self.assertNotRegex(src, r'boolArg\(args,\s*"force"\)')
        self.assertNotIn("min(150, g)", src, "agent gain must stop at agentMaxGainPercent")


class StrictBooleanTests(StandaloneHarness, unittest.TestCase):
    def test_arg_bool(self):
        f = self.mod.arg_bool
        for value, want in ((True, True), (False, False), (1, True), (0, False), ("false", False), ("Off", False),
                            (" true ", True), ("yes", True), ("maybe", None), (2, None), (None, None), ([], None)):
            with self.subTest(value=value):
                self.assertIs(f({"k": value}, "k"), want)
        self.assertIsNone(f({}, "k"))

    def test_string_false_does_not_lock_the_buttons(self):
        ok, res = self.call("beam_hardware", {"buttons_locked": "false", "led": "maybe"})
        self.assertTrue(ok)
        self.assertEqual(res["applied"], {"buttons_locked": False})
        self.assertEqual(self.soap, [("SetButtonLockState", "<DesiredButtonLockState>Off</DesiredButtonLockState>")])

    def test_string_false_does_not_switch_to_optical(self):
        ok, res = self.call("beam_audio_route", {"optical_tv": "false", "ungroup": "false"})
        self.assertFalse(ok)  # nothing the standalone server can do: falls through to desktop_app_required
        self.assertEqual(self.soap, [])


class VolumeCeilingTests(StandaloneHarness, unittest.TestCase):
    def test_force_no_longer_lifts_the_ceiling(self):
        for force in (True, "true", "false"):
            with self.subTest(force=force):
                ok, res = self.call("beam_volume", {"action": "set", "value": 80, "force": force})
                self.assertFalse(ok)
                self.assertEqual(res["error"], "volume_exceeds_agent_max")
                self.assertEqual(res["agent_max_volume"], 50)
        self.assertNotIn("SetVolume", self.actions())

    def test_within_ceiling_is_applied(self):
        ok, res = self.call("beam_volume", {"action": "set", "value": 45})
        self.assertTrue(ok)
        self.assertEqual(res["volume"], 45)
        self.assertIn("SetVolume", self.actions())

    def test_step_up_past_ceiling_is_refused(self):
        self.speaker_volume = 48
        ok, res = self.call("beam_volume", {"action": "step", "value": 5})
        self.assertFalse(ok)
        self.assertEqual(res["requested"], 53)

    def test_turning_down_from_above_the_ceiling_is_allowed(self):
        self.speaker_volume = 80
        ok, res = self.call("beam_volume", {"action": "step", "value": -5})
        self.assertTrue(ok, res)
        self.assertEqual(res["volume"], 75)
        ok, res = self.call("beam_volume", {"action": "set", "value": 70})
        self.assertTrue(ok, res)
        ok, res = self.call("beam_volume", {"action": "set", "value": 90})
        self.assertFalse(ok)

    def test_offline_speaker_gives_no_lowering_exemption(self):
        self.speaker_volume, self.speaker_online = 80, False
        ok, _ = self.call("beam_volume", {"action": "set", "value": 70})
        self.assertFalse(ok)

    def test_muted_speaker_gives_no_lowering_exemption(self):
        # Muted at 90: "lowering" to 70 would unmute it at 70, far above the ceiling.
        self.speaker_volume, self.speaker_muted = 90, True
        for args in ({"action": "set", "value": 70}, {"action": "step", "value": -5}):
            with self.subTest(args=args):
                ok, res = self.call("beam_volume", args)
                self.assertFalse(ok, res)
                self.assertEqual(res["error"], "volume_exceeds_agent_max")
        self.assertNotIn("SetMute", self.actions())

    def test_unmute_above_the_ceiling_lowers_to_the_ceiling_first(self):
        self.speaker_volume, self.speaker_muted = 90, True
        for action in ("unmute", "toggle_mute"):
            with self.subTest(action=action):
                self.soap.clear()
                ok, res = self.call("beam_volume", {"action": action})
                self.assertTrue(ok, res)
                self.assertEqual(res["volume_capped_to"], 50)
                self.assertEqual(self.actions(), ["SetVolume", "SetMute"])
                self.assertIn("<DesiredVolume>50</DesiredVolume>", self.soap[0][1])

    def test_unmute_within_the_ceiling_leaves_the_volume_alone(self):
        self.speaker_volume, self.speaker_muted = 40, True
        ok, res = self.call("beam_volume", {"action": "unmute"})
        self.assertTrue(ok, res)
        self.assertNotIn("volume_capped_to", res)
        self.assertEqual(self.actions(), ["SetMute"])


class LocalSecretDestinationTests(unittest.TestCase):
    def test_only_loopback_literals_count_as_loopback(self):
        with tempfile.TemporaryDirectory() as tmp:
            mod = bt.load_script("mcp", Path(tmp) / "config.json")
        for url, want in (("http://127.0.0.1:18420", True), ("http://localhost:18420", True), ("http://[::1]:18420", True),
                          ("http://127.example.com:18420", False), ("http://192.0.2.10:18420", False)):
            with self.subTest(url=url):
                self.assertIs(mod._is_loopback_url(url), want)


if __name__ == "__main__":
    unittest.main()
