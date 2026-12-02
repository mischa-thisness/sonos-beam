"""
Speaker discovery in the macOS CLI (macos/cli/sonos-beam).

Nothing here touches the network or a real config: /sbin/ifconfig, sockets and the device
description fetch are replaced by fakes, and the config lives in a temporary directory.
Run with:  python -m unittest discover -s tests
"""
from __future__ import annotations

import contextlib
import io
import json
import socket as real_socket
import sys
import tempfile
import types
import unittest
from pathlib import Path
from unittest import mock

import beamtesting as bt

IFCONFIG = (
    "lo0: flags=8049<UP,LOOPBACK,RUNNING,MULTICAST> mtu 16384\n"
    "\tinet 127.0.0.1 netmask 0xff000000\n"
    "en0: flags=8863<UP,BROADCAST,SMART,RUNNING,SIMPLEX,MULTICAST> mtu 1500\n"
    "\tinet 192.0.2.20 netmask 0xffffff00 broadcast 192.0.2.255\n"
    "en7: flags=8863<UP,BROADCAST,SMART,RUNNING,SIMPLEX,MULTICAST> mtu 1500\n"
    "\tinet 198.51.100.5 netmask 255.255.255.252 broadcast 198.51.100.7\n"
    "utun3: flags=8051<UP,POINTOPOINT,RUNNING,MULTICAST> mtu 1280\n"
    "\tinet 203.0.113.9 --> 203.0.113.9 netmask 0xffffffff\n"
).encode("utf-8")

IFINDEX = {"en0": 4, "en7": 11}


class FakeNetwork:
    """Stands in for the `socket` module inside the CLI: no packet ever leaves the process."""

    def __init__(self, open_hosts=()):
        self.open_hosts = set(open_hosts)
        self.tcp_probes = []      # (ip, bound interface index or None)
        self.ssdp_sent = 0
        net = self

        class FakeSocket:
            def __init__(self, family=None, kind=None, proto=0):
                self.kind = kind
                self.bound_if = None

            def setsockopt(self, level, opt, value):
                if level == real_socket.IPPROTO_IP and opt == 25:
                    self.bound_if = value

            def settimeout(self, t):
                pass

            def bind(self, addr):
                pass

            def sendto(self, data, addr):
                net.ssdp_sent += 1

            def recvfrom(self, n):
                raise real_socket.timeout()

            def connect_ex(self, addr):
                net.tcp_probes.append((addr[0], self.bound_if))
                return 0 if addr[0] in net.open_hosts else 61

            def close(self):
                pass

        self.module = types.SimpleNamespace(
            socket=FakeSocket,
            if_nametoindex=lambda name: IFINDEX[name],
            **{k: getattr(real_socket, k) for k in (
                "AF_INET", "SOCK_DGRAM", "SOCK_STREAM", "IPPROTO_UDP", "IPPROTO_IP", "SOL_SOCKET",
                "SO_REUSEADDR", "IP_MULTICAST_IF", "inet_aton", "inet_ntoa", "timeout")},
        )


def speaker(ip, room, model, rincon):
    return {"ip": ip, "room": room, "model": model, "model_number": "S0", "rincon": rincon,
            "is_soundbar": "beam" in model.lower()}


class CliDiscoveryCase(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.path = Path(self._tmp.name) / "cfg" / "config.json"
        self.mod = bt.load_script("cli", self.path)
        self.ifconfig_calls = 0

        def fake_check_output(argv, **kwargs):
            self.assertEqual(argv, ["/sbin/ifconfig"])
            self.ifconfig_calls += 1
            return IFCONFIG

        self.mod.subprocess = types.SimpleNamespace(
            check_output=fake_check_output,
            DEVNULL=None,
            SubprocessError=Exception,
        )
        self.net = FakeNetwork()
        self.mod.socket = self.net.module
        self.described = {}       # ip -> device info returned by the fake description fetch
        self.mod.fetch_sonos_device_info = lambda ip, timeout=1.5: self.described.get(ip)


class InterfaceLookupTests(CliDiscoveryCase):
    def test_ifconfig_runs_once_per_process(self):
        for _ in range(50):
            self.assertEqual(self.mod._iface_for_ip("192.0.2.77"), "en0")
            self.assertEqual(self.mod._iface_for_ip("198.51.100.6"), "en7")
            self.assertIsNone(self.mod._iface_for_ip("203.0.113.200"))
            self.mod._get_lan_interfaces()
        self.assertEqual(self.ifconfig_calls, 1)

    def test_interfaces_are_parsed_with_hex_and_dotted_netmasks(self):
        self.assertEqual(self.mod._get_lan_interfaces(),
                         (("en0", "192.0.2.20", "255.255.255.0"), ("en7", "198.51.100.5", "255.255.255.252")))
        self.assertEqual(self.mod._ifindex_for_ip("192.0.2.1"), 4)
        self.assertEqual(self.mod._ifindex_for_ip("198.51.100.6"), 11)
        self.assertEqual(self.mod._ifindex_for_ip("203.0.113.1"), 0)
        self.assertEqual(self.mod._ifindex_for_ip("not-an-ip"), 0)

    def test_missing_ifconfig_means_no_interfaces_not_a_crash(self):
        def boom(argv, **kwargs):
            raise OSError("no such file")
        self.mod.subprocess.check_output = boom
        self.assertEqual(self.mod._get_lan_interfaces(), ())
        self.assertIsNone(self.mod._iface_for_ip("192.0.2.77"))


class SweepTests(CliDiscoveryCase):
    def test_sweep_binds_each_probe_without_another_ifconfig(self):
        self.net.open_hosts.add("192.0.2.50")
        self.described["192.0.2.50"] = speaker("192.0.2.50", "Den", "Sonos Beam", "RINCON_000E58A1B2C301400")

        found = self.mod.discover_sonos_speakers()

        self.assertEqual([s["ip"] for s in found], ["192.0.2.50"])
        self.assertEqual(self.ifconfig_calls, 1, "one ifconfig for SSDP plus the whole sweep")
        self.assertEqual(self.net.ssdp_sent, 2, "one M-SEARCH per LAN interface")
        probed = dict(self.net.tcp_probes)
        self.assertEqual(len(self.net.tcp_probes), 253 + 1, "/24 minus self, plus the /30 peer")
        self.assertNotIn("192.0.2.20", probed)
        self.assertEqual(probed["192.0.2.50"], 4)
        self.assertEqual(probed["198.51.100.6"], 11)

    def test_quick_discovery_never_sweeps(self):
        self.assertEqual(self.mod.discover_sonos_speakers(quick=True), [])
        self.assertEqual(self.net.ssdp_sent, 2)
        self.assertEqual(self.net.tcp_probes, [])

    def test_explicit_subnet_sweep_resolves_the_interface_per_target_from_the_cache(self):
        self.mod.discover_sonos_speakers(subnet_override="192.0.2.0/30")
        self.assertEqual(sorted(self.net.tcp_probes), [("192.0.2.1", 4), ("192.0.2.2", 4)])
        self.assertEqual(self.ifconfig_calls, 1)


DEN = speaker("192.0.2.50", "Den", "Sonos Beam", "RINCON_000E58A1B2C301400")
DEN_MOVED = speaker("192.0.2.77", "Den", "Sonos Beam", "RINCON_000E58A1B2C301400")
KITCHEN = speaker("192.0.2.60", "Kitchen", "Sonos One", "RINCON_PLACEHOLDER_KITCHEN")


class SpeakerSelectionTests(unittest.TestCase):
    """COR-4: rediscovery follows the configured speaker and never adopts another room."""

    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.cli = bt.load_script("cli", Path(self._tmp.name) / "a" / "config.json")
        self.mcp = bt.load_script("mcp", Path(self._tmp.name) / "b" / "config.json")

    def both(self):
        def cli(found, rincon, ip, pin=None):
            # The CLI expresses pin=False as `discover --list`, which never calls select_speaker.
            return None if pin is False else self.cli.select_speaker(found, rincon, ip, pin=bool(pin))
        yield "cli", cli
        yield "mcp", self.mcp.select_discovered_speaker

    def test_configured_speaker_is_followed_to_a_new_ip(self):
        for name, select in self.both():
            with self.subTest(name):
                self.assertIs(select([KITCHEN, DEN_MOVED], DEN["rincon"].lower(), DEN["ip"]), DEN_MOVED)

    def test_another_room_is_never_adopted_while_the_configured_one_is_offline(self):
        for name, select in self.both():
            with self.subTest(name):
                self.assertIsNone(select([KITCHEN], DEN["rincon"], DEN["ip"]))
                self.assertIsNone(select([], DEN["rincon"], DEN["ip"]))

    def test_first_run_pins_the_speaker_at_the_configured_ip_or_the_best_match(self):
        for name, select in self.both():
            with self.subTest(name):
                self.assertIs(select([DEN, KITCHEN], "", KITCHEN["ip"]), KITCHEN)
                self.assertIs(select([DEN, KITCHEN], "", ""), DEN)

    def test_explicit_pin_replaces_and_pin_false_lists_only(self):
        for name, select in self.both():
            with self.subTest(name):
                self.assertIs(select([KITCHEN], DEN["rincon"], DEN["ip"], True), KITCHEN)
                self.assertIsNone(select([DEN], "", "", False))


class CliRediscoveryTests(CliDiscoveryCase):
    def configure(self, **cfg):
        self.path.parent.mkdir(parents=True, exist_ok=True)
        self.path.write_text(json.dumps(cfg), encoding="utf-8")

    def saved(self):
        return json.loads(self.path.read_text(encoding="utf-8"))

    def run_discover(self, *extra):
        argv = ["sonos-beam", "--json", "discover", "--quick", *extra]
        out = io.StringIO()
        with mock.patch.object(sys, "argv", argv), contextlib.redirect_stdout(out):
            self.mod.main()
        return json.loads(out.getvalue())

    def test_resolve_beam_does_not_switch_to_another_room(self):
        self.configure(beam_ip=DEN["ip"], beam_rincon=DEN["rincon"], beam_room="Den")
        self.mod.discover_sonos_speakers = lambda **kw: [KITCHEN]
        self.assertIsNone(self.mod.resolve_beam())
        self.assertEqual(self.saved()["beam_rincon"], DEN["rincon"])

    def test_resolve_beam_follows_the_configured_speaker(self):
        self.configure(beam_ip=DEN["ip"], beam_rincon=DEN["rincon"], beam_room="Den")
        self.mod.discover_sonos_speakers = lambda **kw: [KITCHEN, DEN_MOVED]
        self.assertEqual(self.mod.resolve_beam()["ip"], DEN_MOVED["ip"])
        self.assertEqual(self.saved()["beam_ip"], DEN_MOVED["ip"])

    def test_discover_command_leaves_config_alone_when_only_other_rooms_answer(self):
        self.configure(beam_ip=DEN["ip"], beam_rincon=DEN["rincon"], beam_room="Den")
        self.mod.discover_sonos_speakers = lambda subnet_override=None, quick=False: [KITCHEN]
        res = self.run_discover()
        self.assertIsNone(res["pinned"])
        self.assertFalse(res["configured_speaker_found"])
        self.assertEqual(self.saved()["beam_rincon"], DEN["rincon"])

    def test_discover_pin_and_list_flags(self):
        self.configure(beam_ip=DEN["ip"], beam_rincon=DEN["rincon"], beam_room="Den")
        self.mod.discover_sonos_speakers = lambda subnet_override=None, quick=False: [KITCHEN]
        self.run_discover("--list")
        self.assertEqual(self.saved()["beam_rincon"], DEN["rincon"])
        res = self.run_discover("--pin")
        self.assertEqual(res["pinned"]["rincon"], KITCHEN["rincon"])
        self.assertEqual(self.saved()["beam_rincon"], KITCHEN["rincon"])


class McpDiscoverToolTests(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.path = Path(self._tmp.name) / "cfg" / "config.json"
        self.path.parent.mkdir(parents=True)
        self.path.write_text(json.dumps({"beam_ip": DEN["ip"], "beam_rincon": DEN["rincon"]}), encoding="utf-8")
        self.mod = bt.load_script("mcp", self.path)
        self.mod.discover_sonos_ssdp = lambda *a, **k: [dict(KITCHEN)]

    def saved_rincon(self):
        return json.loads(self.path.read_text(encoding="utf-8"))["beam_rincon"]

    def test_without_pin_the_configured_speaker_is_kept(self):
        ok, res = self.mod.execute_standalone_tool("beam_discover", {})
        self.assertTrue(ok)
        self.assertIsNone(res["pinned"])
        self.assertIn("hint", res)
        self.assertEqual(self.saved_rincon(), DEN["rincon"])

    def test_pin_false_as_string_lists_only(self):
        self.mod.execute_standalone_tool("beam_discover", {"pin": "false"})
        self.assertEqual(self.saved_rincon(), DEN["rincon"])

    def test_pin_true_switches(self):
        ok, res = self.mod.execute_standalone_tool("beam_discover", {"pin": True})
        self.assertEqual(res["pinned"]["rincon"], KITCHEN["rincon"])
        self.assertEqual(self.saved_rincon(), KITCHEN["rincon"])


if __name__ == "__main__":
    unittest.main()
