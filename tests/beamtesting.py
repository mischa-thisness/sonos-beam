"""
Shared helpers for the config tests.

Every helper works on a temporary directory and points the code under test at it through the
SONOS_BEAM_CONFIG environment variable. Nothing here may ever touch the real
~/.config/sonos-beam/config.json.
"""
from __future__ import annotations

import importlib.machinery
import importlib.util
import os
import subprocess
import sys
from pathlib import Path
from typing import Any, Dict, List, Optional

sys.dont_write_bytecode = True  # do not leave __pycache__ next to the extensionless CLI

ROOT = Path(__file__).resolve().parents[1]
CONFIG_ENV = "SONOS_BEAM_CONFIG"

PYTHON_SCRIPTS = {
    "mcp": ROOT / "mcp" / "sonos_beam_mcp.py",
    "cli": ROOT / "macos" / "cli" / "sonos-beam",
}

_counter = 0


def load_script(kind: str, config_path: Path):
    """Import a fresh copy of one of the Python scripts with its config path set to `config_path`."""
    global _counter
    _counter += 1
    os.environ[CONFIG_ENV] = str(config_path)
    try:
        name = f"_beam_{kind}_{_counter}"
        loader = importlib.machinery.SourceFileLoader(name, str(PYTHON_SCRIPTS[kind]))
        spec = importlib.util.spec_from_loader(name, loader)
        module = importlib.util.module_from_spec(spec)
        loader.exec_module(module)
    finally:
        del os.environ[CONFIG_ENV]
    resolved = getattr(module, "CONFIG_PATH", None) or getattr(module, "CONFIG_FILE")
    if Path(resolved) != Path(os.path.abspath(str(config_path))):
        raise AssertionError(f"{kind} script ignored {CONFIG_ENV}: {resolved}")
    return module


def beamwin_exe() -> Optional[Path]:
    """BeamWin.exe to test, from BEAMWIN_EXE. Unset means the C# tests are skipped."""
    value = os.environ.get("BEAMWIN_EXE", "").strip()
    return Path(value) if value and Path(value).is_file() else None


def swift_config_tool() -> Optional[Path]:
    """Compiled macos/tests/config-tool, from BEAM_SWIFT_CONFIG_TOOL. Unset means the Swift tests are skipped."""
    value = os.environ.get("BEAM_SWIFT_CONFIG_TOOL", "").strip()
    return Path(value) if value and Path(value).is_file() else None


def run_tool(argv: List[str], config_path: Path, timeout: float = 60.0) -> "subprocess.CompletedProcess[str]":
    """Run an external writer (BeamWin.exe --config ..., the Swift config tool) against `config_path`."""
    env = dict(os.environ)
    env[CONFIG_ENV] = str(config_path)
    return subprocess.run(argv, env=env, capture_output=True, text=True, timeout=timeout,
                          stdin=subprocess.DEVNULL, encoding="utf-8", errors="replace")


def corrupt_backups(config_path: Path) -> List[Path]:
    return sorted(config_path.parent.glob(config_path.name + ".corrupt-*"))


def leftovers(config_path: Path) -> List[str]:
    """Files in the config directory other than the config, its lock file and corrupt backups."""
    allowed = {config_path.name, config_path.name + ".lock"}
    return sorted(p.name for p in config_path.parent.iterdir()
                  if p.name not in allowed and ".corrupt-" not in p.name)


def sample_config() -> Dict[str, Any]:
    """A config with user data worth losing. Placeholder values only (documentation IP ranges)."""
    return {
        "beam_ip": "192.0.2.10",
        "beam_rincon": "RINCON_000E58A1B2C301400",
        "beam_room": "Den",
        "link_peer_ips": ["192.0.2.20", "198.51.100.20"],
        "pixel_allowed_ips": ["192.0.2.30"],
        "pixel_control_token": "test-pixel-token",
        "agent_mcp_enabled": False,
        "agent_max_volume": 35,
        "agent_remote_token": "test-agent-token",
    }
