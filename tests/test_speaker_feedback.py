"""
Failed speaker commands reach the user (FEAT-11).

The window, menu bar and phone apps used to update a control optimistically and drop the speaker's
answer, so a refused command left the UI showing a state the speaker never took. These source-level
checks pin the fix (Swift and Kotlin cannot be compiled here):

- Windows: SendSoapSafe reports whether the speaker accepted the command, rolls the control back and
  shows a banner; failures go to SpeakerErrorLog, which beam_status exposes as recent_speaker_errors.
- macOS: setters go through sendCommand, which rolls back and shows a banner; no `try?` on SOAP writes.
- Android: setSonosVolume rolls back its optimistic value and every toggle reports a refusal.

Run with:  python -m unittest discover -s tests
"""
from __future__ import annotations

import re
import unittest

import beamtesting as bt
from test_truthful_errors import code_only, read

WIN = bt.ROOT / "windows" / "BeamWin"
CS_VM = WIN / "ViewModels" / "BeamViewModel.cs"
CS_LOG = WIN / "Services" / "SpeakerErrorLog.cs"
CS_AGENT = WIN / "Services" / "BeamAgentServer.cs"
CS_XAML = WIN / "UI" / "BeamWindow.xaml"
SWIFT_APP = bt.ROOT / "macos" / "BeamApp" / "BeamApp.swift"
SWIFT_AGENT = bt.ROOT / "macos" / "BeamApp" / "BeamAgentServer.swift"
KT = bt.ROOT / "android" / "BeamPixel" / "app" / "src" / "main" / "java" / "us" / "thisness" / "beampixel"
KT_CONTROLLER = KT / "BeamController.kt"
KT_MAIN = KT / "MainActivity.kt"


def body_of(src: str, signature: str) -> str:
    """The brace-balanced body that follows `signature`."""
    start = src.index(signature)
    open_at = src.index("{", start)
    depth = 0
    for i in range(open_at, len(src)):
        if src[i] == "{":
            depth += 1
        elif src[i] == "}":
            depth -= 1
            if depth == 0:
                return src[open_at:i + 1]
    raise AssertionError(f"unbalanced body after {signature!r}")


class WindowsFeedbackTests(unittest.TestCase):
    def test_send_soap_safe_returns_result_and_reports(self):
        src = code_only(read(CS_VM))
        self.assertIn("private async Task<bool> SendSoapSafe(", src)
        body = body_of(src, "private async Task<bool> SendSoapSafe(")
        self.assertNotRegex(body, r"catch\s*\{\s*\}")
        self.assertIn("ReportSpeakerFailure(", body)
        self.assertIn("return false;", body)

    def test_toggles_roll_back(self):
        src = code_only(read(CS_VM))
        # Each optimistic setter passes a rollback lambda to SendSoapSafe.
        self.assertGreaterEqual(len(re.findall(r"_ = SendSoapSafe\([^;]*\(\) =>", src, re.S)), 8)
        self.assertIn("SpeakerError", src)

    def test_banner_and_log(self):
        self.assertIn("SpeakerError", read(CS_XAML))
        log = code_only(read(CS_LOG))
        self.assertIn("MaxEntries = 20", log)
        self.assertIn("UPnP error", log)
        agent = code_only(read(CS_AGENT))
        self.assertIn("recent_speaker_errors = SpeakerErrorLog.ForJson()", agent)
        self.assertGreaterEqual(agent.count("SpeakerErrorLog.Record("), 2)


class MacFeedbackTests(unittest.TestCase):
    def test_setters_do_not_swallow_soap_errors(self):
        src = code_only(read(SWIFT_APP))
        self.assertIn("func sendCommand(", src)
        self.assertIn("speakerErrorBanner", src)
        self.assertNotRegex(src, r"_\s*=\s*try\?\s*c\.soap\(")
        self.assertIn("SpeakerErrorLog.shared.record(", src)

    def test_status_exposes_recent_errors(self):
        src = code_only(read(SWIFT_AGENT))
        self.assertIn('"recent_speaker_errors": SpeakerErrorLog.shared.snapshot()', src)


class AndroidFeedbackTests(unittest.TestCase):
    def test_volume_rolls_back_and_toggles_report(self):
        src = code_only(read(KT_CONTROLLER))
        volume = body_of(src, "suspend fun setSonosVolume(")
        self.assertIn("if (!SonosUpnpClient.setVolume(", volume)
        self.assertIn("reportSonosFailure(", volume)
        for fn in ("adjustSonosVolume", "toggleSonosMute", "switchSonosOptical", "toggleSonosNight",
                   "toggleSonosSpeech", "toggleSonosLoudness", "applySonosPreset"):
            with self.subTest(fn=fn):
                self.assertIn("reportSonosFailure(", body_of(src, f"suspend fun {fn}("))

    def test_activity_shows_errors(self):
        src = code_only(read(KT_MAIN))
        self.assertIn("BeamController.addErrorListener(errorListener)", src)
        self.assertIn("BeamController.removeErrorListener(errorListener)", src)


if __name__ == "__main__":
    unittest.main()
