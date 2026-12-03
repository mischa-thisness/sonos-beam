"""
The macOS CLI (macos/cli/sonos-beam) finds the Mac's own output by CoreAudio transport type, not by the
literal name "MacBook Pro Speakers", so `speakers`, `toggle` and `output mac` work on every model and
in every system language (COR-3). CoreAudio is not touched: list_output_devices is replaced by a fake.
Run with:  python -m unittest discover -s tests
"""
from __future__ import annotations

import tempfile
import unittest
from pathlib import Path

import beamtesting as bt


def dev(name: str, transport: str) -> dict:
    return {"name": name, "transport": int.from_bytes(transport.encode("ascii"), "big"), "is_default": False}


class BuiltinSpeakersNameTests(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.mod = bt.load_script("cli", Path(self._tmp.name) / "cfg" / "config.json")

    def use(self, devices):
        self.mod.list_output_devices = lambda: list(devices)

    def test_built_in_device_wins_whatever_its_name(self):
        self.use([dev("BlackHole 2ch", "virt"), dev("USB SPDIF Adapter", "usb "), dev("iMac-Lautsprecher", "bltn")])
        self.assertEqual(self.mod.builtin_speakers_name(), "iMac-Lautsprecher")

    def test_falls_back_to_a_device_named_speakers(self):
        self.use([dev("BlackHole 2ch", "virt"), dev("Studio Display Speakers", "usb ")])
        self.assertEqual(self.mod.builtin_speakers_name(), "Studio Display Speakers")

    def test_last_resort_is_the_old_default_name(self):
        self.use([dev("BlackHole 2ch", "virt")])
        self.assertEqual(self.mod.builtin_speakers_name(), self.mod.DEFAULT_SPEAKERS_NAME)


if __name__ == "__main__":
    unittest.main()
