"""
The macOS CLI's keep-alive PID file (macos/cli/sonos-beam).

The PID file survives reboots and helper crashes, so the number in it may belong to an unrelated
process by now. The CLI must neither report such a process as the keep-alive nor send it SIGTERM.
No real process is signalled here: os.kill and the executable lookup are replaced by fakes, and
the config (and so the PID file) lives in a temporary directory.
Run with:  python -m unittest discover -s tests
"""
from __future__ import annotations

import signal
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import beamtesting as bt

HELPER_PID = 4242
OTHER_PID = 4343
UNREADABLE_PID = 4444
OTHER_USER_PID = 4545


class KeepAlivePidTests(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.path = Path(self._tmp.name) / "cfg" / "config.json"
        self.path.parent.mkdir(parents=True)
        self.mod = bt.load_script("cli", self.path)
        self.signals = []
        names = {
            HELPER_PID: self.mod.KEEPALIVE_BIN.name,
            OTHER_PID: "Safari",
            UNREADABLE_PID: None,
        }

        def fake_kill(pid, sig):
            if pid == OTHER_USER_PID:
                raise PermissionError(1, "Operation not permitted")
            if pid not in names:
                raise ProcessLookupError(3, "No such process")
            if sig != 0:
                self.signals.append((pid, sig))

        kill = mock.patch.object(self.mod.os, "kill", side_effect=fake_kill)
        kill.start()
        self.addCleanup(kill.stop)
        lookup = mock.patch.object(self.mod, "_process_exe_name", side_effect=lambda pid: names[pid])
        lookup.start()
        self.addCleanup(lookup.stop)

    def write_pid(self, pid):
        self.mod.KEEPALIVE_PID_FILE.write_text(str(pid))

    def test_live_helper_is_reported_and_stopped(self):
        self.write_pid(HELPER_PID)
        self.assertEqual(self.mod.keepalive_status(), {"running": True, "pid": HELPER_PID})
        self.assertTrue(self.mod.keepalive_stop()["ok"])
        self.assertEqual(self.signals, [(HELPER_PID, signal.SIGTERM)])
        self.assertFalse(self.mod.KEEPALIVE_PID_FILE.exists())

    def test_reused_pid_is_not_reported_or_signalled(self):
        self.write_pid(OTHER_PID)
        self.assertEqual(self.mod.keepalive_status(), {"running": False, "pid": None})
        self.assertFalse(self.mod.KEEPALIVE_PID_FILE.exists(), "a stale PID file is removed")
        self.write_pid(OTHER_PID)
        self.mod.keepalive_stop()
        self.assertEqual(self.signals, [])

    def test_dead_pid_is_stale(self):
        self.write_pid(9999)
        self.assertFalse(self.mod.keepalive_status()["running"])
        self.assertFalse(self.mod.KEEPALIVE_PID_FILE.exists())

    def test_other_users_process_is_not_ours(self):
        self.write_pid(OTHER_USER_PID)
        self.assertFalse(self.mod.keepalive_status()["running"])
        self.mod.keepalive_stop()
        self.assertEqual(self.signals, [])

    def test_unverifiable_process_is_not_signalled_and_file_kept(self):
        self.write_pid(UNREADABLE_PID)
        self.assertFalse(self.mod.keepalive_status()["running"])
        self.assertTrue(self.mod.KEEPALIVE_PID_FILE.exists())
        self.mod.keepalive_stop()
        self.assertEqual(self.signals, [])

    def test_garbage_pid_file_is_stale(self):
        self.mod.KEEPALIVE_PID_FILE.write_text("not a pid")
        self.assertFalse(self.mod.keepalive_status()["running"])
        self.assertFalse(self.mod.KEEPALIVE_PID_FILE.exists())


if __name__ == "__main__":
    unittest.main()
