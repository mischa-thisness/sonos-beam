"""
BeamCli.exe (windows/BeamCli) is the console front end for BeamWin.exe's CLI: it must relay stdout,
stderr and stdin and return BeamWin's exit code, which shells lose when they run the GUI-subsystem
BeamWin.exe directly.

Runs only when BEAMCLI_EXE and BEAMWIN_EXE point at built executables. Only config-file and
pure-classification commands are used, against a temporary config path; nothing reaches a speaker,
audio device or network.
"""
from __future__ import annotations

import json
import os
import subprocess
import tempfile
import unittest
from pathlib import Path
from typing import Optional

import beamtesting as bt


def beamcli_exe() -> Optional[Path]:
    value = os.environ.get("BEAMCLI_EXE", "").strip()
    return Path(value) if value and Path(value).is_file() else None


@unittest.skipUnless(beamcli_exe() and bt.beamwin_exe(),
                     "set BEAMCLI_EXE and BEAMWIN_EXE to built executables to run the BeamCli tests")
class BeamCliShimTests(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.config = Path(self._tmp.name) / "config.json"
        self.addCleanup(self._tmp.cleanup)

    def _run(self, args, stdin_text=None):
        env = dict(os.environ)
        env[bt.CONFIG_ENV] = str(self.config)
        env["BEAMWIN_EXE"] = str(bt.beamwin_exe())
        return subprocess.run([str(beamcli_exe())] + args, env=env, capture_output=True, timeout=60,
                              input=stdin_text, stdin=None if stdin_text is not None else subprocess.DEVNULL,
                              text=True, encoding="utf-8", errors="replace")

    def test_stdout_and_success_exit_code(self):
        r = self._run(["--config", "path"])
        self.assertEqual(r.returncode, 0, r.stderr)
        self.assertEqual(Path(r.stdout.strip()), self.config)

    def test_usage_error_exit_code_and_stderr(self):
        r = self._run(["--config", "no-such-subcommand"])
        self.assertEqual(r.returncode, 2)
        self.assertIn("Usage: --config", r.stderr)

    def test_corrupt_config_exit_code(self):
        self.config.write_text("{ not json", encoding="utf-8")
        r = self._run(["--config", "check"])
        self.assertEqual(r.returncode, 3, r.stdout + r.stderr)

    def test_stdin_is_relayed(self):
        payload = {"config": {}, "devices": [{"id": "dev-1", "name": "USB SPDIF Adapter"}]}
        r = self._run(["--devices", "classify"], stdin_text=json.dumps(payload))
        self.assertEqual(r.returncode, 0, r.stderr)
        self.assertEqual(json.loads(r.stdout), [{"id": "dev-1", "role": "spdif"}])

    def test_no_arguments_prints_help_instead_of_opening_the_window(self):
        r = self._run([])
        self.assertEqual(r.returncode, 0, r.stderr)
        self.assertIn("BeamWin CLI:", r.stdout)


if __name__ == "__main__":
    unittest.main()
