"""
TTS in the macOS CLI (macos/cli/sonos-beam): the spoken text must never reach /usr/bin/say as an argv
element, where text such as "--input-file=..." or "-o..." would be parsed as a say option (SEC-2).

Nothing here runs `say` or touches the network: subprocess and the speaker push are replaced by fakes.
Run with:  python -m unittest discover -s tests
"""
from __future__ import annotations

import contextlib
import io
import sys
import tempfile
import types
import unittest
from pathlib import Path
from unittest import mock

import beamtesting as bt

BEAM = {"ip": "192.0.2.50", "room": "Den", "model": "Sonos Beam", "rincon": "RINCON_000E58A1B2C301400"}


class CliTtsTests(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.mod = bt.load_script("cli", Path(self._tmp.name) / "cfg" / "config.json")
        self.calls = []
        self.pushed = []

        def fake_run(argv, **kwargs):
            self.calls.append((list(argv), kwargs))
            out = Path(argv[argv.index("-o") + 1])
            out.write_bytes(b"RIFF-placeholder")
            return types.SimpleNamespace(returncode=0, stdout="", stderr="")

        self.mod.subprocess = types.SimpleNamespace(run=fake_run)
        self.mod.resolve_beam = lambda **kw: dict(BEAM)
        self.mod._push_audio_to_beam = lambda beam, **kw: self.pushed.append(kw) or {"ok": True}

    def speak(self, *words):
        argv = ["sonos-beam", "--json", "tts", *words]
        with mock.patch.object(sys, "argv", argv), contextlib.redirect_stdout(io.StringIO()):
            self.mod.main()

    def test_text_goes_to_stdin_not_argv(self):
        hostile = "--input-file=/placeholder/secret.txt"
        self.speak("--", hostile)
        self.assertEqual(len(self.calls), 1)
        argv, kwargs = self.calls[0]
        self.assertEqual(argv[0], "/usr/bin/say")
        self.assertNotIn(hostile, argv)
        self.assertEqual(argv[-2:], ["-f", "-"])
        self.assertEqual(kwargs.get("input"), hostile)
        self.assertEqual(self.pushed[0]["data"], b"RIFF-placeholder")

    def test_uses_system_default_voice(self):
        # A hard-coded voice (-v Samantha) is missing on non-en_US installs and makes say fail.
        self.speak("hello")
        argv, _ = self.calls[0]
        self.assertNotIn("-v", argv)
        self.assertFalse(any(a.startswith("--voice") for a in argv))

    def test_output_file_is_removed(self):
        self.speak("hello", "world")
        argv, kwargs = self.calls[0]
        self.assertEqual(kwargs.get("input"), "hello world")
        out = Path(argv[argv.index("-o") + 1])
        self.assertFalse(out.exists())
        self.assertFalse(out.parent.exists())


if __name__ == "__main__":
    unittest.main()
