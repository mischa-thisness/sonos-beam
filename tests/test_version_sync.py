"""
The version has one source: the VERSION file at the repository root. Components that read it at build
time (windows/Directory.Build.props, android/BeamPixel/app/build.gradle.kts, macos/BeamApp/build.sh)
must not carry their own literal; the copies that cannot read it at run time must equal it. Reads the
sources only (no build needed).
"""
from __future__ import annotations

import plistlib
import re
import subprocess
import sys
import unittest

import beamtesting as bt

ROOT = bt.ROOT
SEMVER = re.compile(r"^(\d+)\.(\d+)\.(\d+)$")


def read(rel: str) -> str:
    return (ROOT / rel).read_text(encoding="utf-8")


def repo_version() -> str:
    return read("VERSION").strip()


class VersionSyncTests(unittest.TestCase):
    def test_version_file_is_semver(self):
        m = SEMVER.match(repo_version())
        self.assertIsNotNone(m, "VERSION must be MAJOR.MINOR.PATCH")
        # BeamPixel's versionCode is MAJOR * 10000 + MINOR * 100 + PATCH.
        self.assertLess(int(m.group(2)), 100)
        self.assertLess(int(m.group(3)), 100)

    def test_runtime_copies_match(self):
        v = repo_version()
        copies = {
            "mcp": r'^SERVER_VERSION = "([^"]+)"',
            "cli": r'^VERSION = "([^"]+)"',
        }
        for kind, rx in copies.items():
            rel = bt.PYTHON_SCRIPTS[kind].relative_to(ROOT).as_posix()
            m = re.search(rx, bt.PYTHON_SCRIPTS[kind].read_text(encoding="utf-8"), re.M)
            self.assertIsNotNone(m, f"{rel}: version literal not found")
            self.assertEqual(m.group(1), v, f"{rel} does not match VERSION")
        with open(ROOT / "macos" / "BeamApp" / "Info.plist", "rb") as f:
            self.assertEqual(plistlib.load(f)["CFBundleShortVersionString"], v, "Info.plist does not match VERSION")

    def test_document_headers_match(self):
        v = repo_version()
        for rel in ("README.md", "llms.txt", "docs/ARCHITECTURE.md", "mcp/README.md", "windows/BeamWin/README.md"):
            title = next((ln for ln in read(rel).splitlines() if ln.startswith("# ")), "")
            m = re.search(r"\bv(\d+\.\d+\.\d+)\b", title)
            self.assertIsNotNone(m, f"{rel}: no vX.Y.Z in the '# ' title")
            self.assertEqual(m.group(1), v, f"{rel} title does not match VERSION")
        doc = bt.PYTHON_SCRIPTS["mcp"].read_text(encoding="utf-8")
        m = re.search(r"Android Audio \(v(\d+\.\d+\.\d+)\)", doc)
        self.assertIsNotNone(m)
        self.assertEqual(m.group(1), v, "stdio MCP server docstring does not match VERSION")

    def test_build_files_read_version_file(self):
        props = read("windows/Directory.Build.props")
        self.assertIn("VERSION", props)
        self.assertIn("<Version>$([System.IO.File]::ReadAllText(", props)
        for rel in ("windows/BeamWin/BeamWin.csproj", "windows/BeamCli/BeamCli.csproj"):
            self.assertNotRegex(read(rel), r"<(Version|AssemblyVersion|FileVersion)>", f"{rel} overrides the VERSION file")
        self.assertNotIn('ServerVersion = "', read("windows/BeamWin/Services/BeamAgentServer.cs"))
        self.assertNotRegex(read("macos/BeamApp/BeamAgentServer.swift"), r'serverVersion\s*=\s*"\d')
        gradle = read("android/BeamPixel/app/build.gradle.kts")
        self.assertIn('rootProject.file("../../VERSION")', gradle)
        self.assertNotRegex(gradle, r'versionName\s*=\s*"', "build.gradle.kts hard-codes versionName")
        self.assertNotRegex(gradle, r"versionCode\s*=\s*\d", "build.gradle.kts hard-codes versionCode")
        self.assertNotRegex(read("android/BeamPixel/app/src/main/res/layout/activity_main.xml"), r"BeamPixel v\d")
        self.assertIn("CFBundleShortVersionString", read("macos/BeamApp/build.sh"))

    def test_changelog_has_section_for_version(self):
        self.assertRegex(read("CHANGELOG.md"), r"(?m)^## \[" + re.escape(repo_version()) + r"\]")

    def test_python_version_flags(self):
        v = repo_version()
        for kind in ("mcp", "cli"):
            r = subprocess.run([sys.executable, str(bt.PYTHON_SCRIPTS[kind]), "--version"],
                               capture_output=True, text=True, timeout=60, stdin=subprocess.DEVNULL)
            self.assertEqual(r.returncode, 0, r.stderr)
            self.assertTrue(r.stdout.strip().endswith(" " + v), r.stdout)

    def test_beamwin_version_flag(self):
        exe = bt.beamwin_exe()
        if exe is None:
            self.skipTest("BEAMWIN_EXE not set")
        r = subprocess.run([str(exe), "--version"], capture_output=True, text=True, timeout=60,
                           stdin=subprocess.DEVNULL, encoding="utf-8", errors="replace")
        self.assertEqual(r.returncode, 0, r.stderr)
        self.assertRegex(r.stdout.strip(), r"^BeamWin " + re.escape(repo_version()) + r"(\+[0-9a-f]+)?$")


if __name__ == "__main__":
    unittest.main()
