"""
The stdio MCP client configs printed by the generators must work from any working directory and any
clone location: an absolute interpreter (or a launcher on PATH) and an absolute path to
mcp/sonos_beam_mcp.py that exists.

Generators: mcp/sonos_beam_mcp.py --print-config stdio and macos/cli/sonos-beam mcp-config claude
(always), BeamWin.exe --mcp-config python when BEAMWIN_EXE is set. Every run uses a temporary config
path and a temporary working directory; nothing contacts the network.
"""
from __future__ import annotations

import json
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

import beamtesting as bt

SCRIPT = (bt.ROOT / "mcp" / "sonos_beam_mcp.py").resolve()


class McpConfigPathTests(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.tmp = Path(self._tmp.name)
        self.addCleanup(self._tmp.cleanup)

    def _run(self, argv, extra_env=None):
        env = dict(os.environ)
        env[bt.CONFIG_ENV] = str(self.tmp / "config.json")
        env.pop("SONOS_BEAM_MCP_SCRIPT", None)
        env.update(extra_env or {})
        r = subprocess.run(argv, cwd=self.tmp, env=env, capture_output=True, text=True, timeout=60,
                           stdin=subprocess.DEVNULL, encoding="utf-8", errors="replace")
        self.assertEqual(r.returncode, 0, r.stderr)
        return json.loads(r.stdout), r.stderr

    def _assert_absolute_script(self, server):
        script = Path(server["args"][-1])
        self.assertTrue(script.is_absolute(), server)
        self.assertTrue(script.is_file(), server)
        self.assertEqual(script.resolve(), SCRIPT)

    def test_python_server_prints_absolute_interpreter_and_script(self):
        cfg, _ = self._run([sys.executable, str(SCRIPT), "--print-config", "stdio"])
        server = cfg["mcpServers"]["sonos-beam"]
        self.assertTrue(Path(server["command"]).is_absolute(), server)
        self._assert_absolute_script(server)

    def test_macos_cli_finds_the_script_in_its_own_checkout(self):
        cfg, stderr = self._run([sys.executable, str(bt.PYTHON_SCRIPTS["cli"]), "mcp-config", "claude"])
        server = cfg["mcpServers"]["sonos-beam"]
        self.assertTrue(Path(server["command"]).is_absolute(), server)
        self._assert_absolute_script(server)
        self.assertNotIn("Warning", stderr)

    def test_macos_cli_honours_the_script_override(self):
        copy = self.tmp / "elsewhere" / "sonos_beam_mcp.py"
        copy.parent.mkdir()
        copy.write_text("# placeholder\n", encoding="utf-8")
        cfg, _ = self._run([sys.executable, str(bt.PYTHON_SCRIPTS["cli"]), "mcp-config", "stdio"],
                           {"SONOS_BEAM_MCP_SCRIPT": str(copy)})
        self.assertEqual(Path(cfg["mcpServers"]["sonos-beam"]["args"][-1]), copy.resolve())

    @unittest.skipUnless(bt.beamwin_exe(), "set BEAMWIN_EXE to a built BeamWin.exe to run the C# config test")
    def test_beamwin_python_config_is_absolute(self):
        cfg, _ = self._run([str(bt.beamwin_exe()), "--mcp-config", "python"])
        server = cfg["mcpServers"]["sonos-beam"]
        self.assertIn(server["command"], ("py", "python"))
        script = Path(server["args"][-1])
        self.assertTrue(script.is_absolute(), server)
        self.assertTrue(script.is_file(), server)
        self.assertEqual(script.name, "sonos_beam_mcp.py")

    @unittest.skipUnless(bt.beamwin_exe(), "set BEAMWIN_EXE to a built BeamWin.exe to run the C# config test")
    def test_beamwin_stdio_config_is_the_exe_itself(self):
        cfg, _ = self._run([str(bt.beamwin_exe()), "--mcp-config", "stdio"])
        server = cfg["mcpServers"]["sonos-beam"]
        self.assertTrue(Path(server["command"]).is_absolute(), server)
        self.assertEqual(server["args"], ["--mcp"])


if __name__ == "__main__":
    unittest.main()
