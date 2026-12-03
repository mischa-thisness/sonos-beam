"""
The macOS CLI (macos/cli/sonos-beam) and the Windows CLI (BeamWin.exe, BeamCliRunner.IsCliInvocation)
must offer the same commands. Both command lists are read from the sources (no build needed), so a
command added on one platform only fails here until it is added on the other or listed below with
the reason it is platform-specific.
"""
from __future__ import annotations

import re
import unittest

import beamtesting as bt

MAC_CLI = bt.PYTHON_SCRIPTS["cli"]
WIN_CLI = bt.ROOT / "windows" / "BeamWin" / "Services" / "BeamCliRunner.cs"

# macOS subcommand -> the BeamWin.exe flag that does the same.
MAC_TO_WINDOWS = {
    "status": "--status",
    "tv": "--optical",
    "speakers": "--output",       # --output speakers
    "headphones": "--output",     # --output headphones
    "toggle": "--toggle",
    "devices": "--devices",
    "output": "--output",
    "link": "--beamlink",
    "pixel": "--pixel-audio",
    "chime": "--chime",
    "tts": "--tts",
    "push": "--push",
    "vol": "--vol",
    "mute": "--mute",
    "night": "--night",
    "speech": "--speech",
    "dialog": "--dialog",
    "autoplay": "--autoplay",
    "ungroup": "--ungroup",
    "discover": "--discover",
    "set-ip": "--set-ip",
    "keepalive": "--keepalive",
    "rename": "--rename",
    "bass": "--bass",
    "treble": "--treble",
    "height": "--height",
    "loudness": "--loudness",
    "preset": "--preset",
    "led": "--led",
    "buttons": "--buttons",
    "ir": "--ir",
    "ramp": "--ramp",
    "sleep": "--sleep",
    "mcp-config": "--mcp-config",
    "scene": "--scene",
    "doctor": "--doctor",
    "config": "--config",
}

# BeamWin.exe flags with no macOS subcommand, and why.
WINDOWS_ONLY = {
    "--mcp": "stdio MCP server built into BeamWin.exe; on macOS it is mcp/sonos_beam_mcp.py",
    "--help": "argparse provides -h/--help on macOS",
    "-h": "argparse provides -h/--help on macOS",
    "--version": "argparse provides --version on macOS",
    "--volume": "alias of --vol (macOS: alias `volume`)",
    "--tv": "alias of --optical (macOS: `tv`)",
    "--pixel": "alias of --pixel-audio (macOS: `pixel`)",
    "--link": "alias of --beamlink (macOS: `link`)",
}


def mac_commands() -> set:
    text = MAC_CLI.read_text(encoding="utf-8")
    return set(re.findall(r'sub\.add_parser\(\s*"([a-z][a-z-]*)"', text))


def windows_flags() -> set:
    text = WIN_CLI.read_text(encoding="utf-8")
    m = re.search(r"public static bool IsCliInvocation\(string\[\] args\)\s*\{(.*?)\n    \}", text, re.S)
    if not m:
        raise AssertionError("IsCliInvocation not found in BeamCliRunner.cs")
    return set(re.findall(r'"(-{1,2}[a-z][a-z-]*)"', m.group(1)))


class CliParityTests(unittest.TestCase):
    def test_lists_are_read(self):
        self.assertGreater(len(mac_commands()), 20)
        self.assertGreater(len(windows_flags()), 20)

    def test_every_macos_command_exists_on_windows(self):
        mac = mac_commands()
        win = windows_flags()
        unmapped = sorted(mac - set(MAC_TO_WINDOWS))
        self.assertEqual(unmapped, [], "macOS commands with no Windows mapping in tests/test_cli_parity.py")
        missing = sorted(f"{c} -> {MAC_TO_WINDOWS[c]}" for c in mac if MAC_TO_WINDOWS[c] not in win)
        self.assertEqual(missing, [], "macOS commands whose BeamWin.exe flag is not in IsCliInvocation")

    def test_every_windows_flag_exists_on_macos(self):
        mac = mac_commands()
        covered = {MAC_TO_WINDOWS[c] for c in mac if c in MAC_TO_WINDOWS}
        extra = sorted(windows_flags() - covered - set(WINDOWS_ONLY))
        self.assertEqual(extra, [], "BeamWin.exe flags with no macOS subcommand (add one, or list it in WINDOWS_ONLY)")

    def test_mapping_has_no_stale_entries(self):
        self.assertEqual(sorted(set(MAC_TO_WINDOWS) - mac_commands()), [])
        self.assertEqual(sorted(set(WINDOWS_ONLY) & {MAC_TO_WINDOWS[c] for c in MAC_TO_WINDOWS}), [])


if __name__ == "__main__":
    unittest.main()
