import Foundation

// Checks for macos/BeamApp/SonosDiscovery.swift: device-description parsing, SSDP answer matching,
// sweep targets, ranking and the rule for which speaker may be written into config.json. Compiled
// together with SonosDiscovery.swift only (no AppKit, no app code) and run on CI:
//
//   swiftc -o discovery-tool macos/BeamApp/SonosDiscovery.swift macos/tests/discovery-tool/main.swift
//   ./discovery-tool
//
// Nothing here opens a socket. Addresses are from the documentation ranges (RFC 5737); the RINCON
// is the placeholder the repository's hygiene check allows.

var failures = 0
var checks = 0

func expect(_ condition: @autoclosure () -> Bool, _ what: String, line: Int = #line) {
    checks += 1
    if !condition() {
        failures += 1
        FileHandle.standardError.write(Data("FAIL (line \(line)): \(what)\n".utf8))
    }
}

func ip(_ text: String) -> UInt32 { SonosDiscovery.ipValue(text)! }

func speaker(_ ip: String, room: String, model: String, rincon: String) -> DiscoveredSonos {
    let low = model.lowercased()
    let bar = ["beam", "arc", "ray", "playbar", "playbase"].contains { low.contains($0) }
    return DiscoveredSonos(ip: ip, room: room, model: model, modelNumber: "", rincon: rincon, isSoundbar: bar)
}

// MARK: Address helpers

expect(SonosDiscovery.ipString(ip("192.0.2.20")) == "192.0.2.20", "ipValue / ipString round trip")
expect(SonosDiscovery.ipValue("192.0.2") == nil, "a partial address is rejected")
expect(SonosDiscovery.ipValue("example.invalid") == nil, "a host name is rejected")

expect(SonosDiscovery.isDiscoveryInterface(name: "en0", address: ip("192.0.2.20")), "en0 on a LAN address takes part")
expect(!SonosDiscovery.isDiscoveryInterface(name: "utun3", address: ip("192.0.2.20")), "VPN tunnels are skipped")
expect(!SonosDiscovery.isDiscoveryInterface(name: "en0", address: ip("169.254.10.1")), "link-local addresses are skipped")

// MARK: CIDR, direct link and on-link interface

expect(SonosDiscovery.cidrContains("192.0.2.0/24", ip: "192.0.2.77"), "an address inside the CIDR matches")
expect(!SonosDiscovery.cidrContains("192.0.2.0/24", ip: "198.51.100.7"), "an address outside the CIDR does not")
expect(SonosDiscovery.cidrContains("198.51.100.7", ip: "198.51.100.7"), "a bare address is a /32")
expect(!SonosDiscovery.cidrContains("", ip: "192.0.2.77"), "an empty direct_link_cidr matches nothing")
expect(!SonosDiscovery.cidrContains("192.0.2.0/33", ip: "192.0.2.77"), "a prefix over 32 is rejected")
expect(SonosDiscovery.cidrContains("0.0.0.0/0", ip: "203.0.113.9"), "/0 matches everything")
expect(SonosDiscovery.isDirectLink("169.254.3.4", directLinkCIDR: ""), "link-local is always a direct link")
expect(SonosDiscovery.isDirectLink("192.0.2.9", directLinkCIDR: "192.0.2.0/24"), "direct_link_cidr is a direct link")
expect(!SonosDiscovery.isDirectLink("192.0.2.9", directLinkCIDR: ""), "an ordinary LAN address is not")

let ifaces = [
    SonosDiscovery.LanInterface(name: "en0", index: 4, address: ip("198.51.100.20"), netmask: ip("255.255.255.0")),
    SonosDiscovery.LanInterface(name: "en7", index: 9, address: ip("192.0.2.1"), netmask: ip("255.255.255.0")),
    SonosDiscovery.LanInterface(name: "utun2", index: 12, address: ip("192.0.2.130"), netmask: ip("255.255.255.128")),
    SonosDiscovery.LanInterface(name: "en9", index: 14, address: ip("169.254.40.2"), netmask: ip("255.255.0.0")),
]
expect(SonosDiscovery.onLinkInterface(for: ip("192.0.2.10"), among: ifaces)?.name == "en7", "the speaker's own subnet picks the interface")
expect(SonosDiscovery.onLinkInterface(for: ip("192.0.2.200"), among: ifaces)?.name == "utun2", "the most specific subnet wins")
expect(SonosDiscovery.onLinkInterface(for: ip("198.51.100.30"), among: ifaces)?.name == "en0", "the LAN interface for a LAN speaker")
expect(SonosDiscovery.onLinkInterface(for: ip("169.254.40.9"), among: ifaces)?.name == "en9", "link-local reaches the link-local port")
expect(SonosDiscovery.onLinkInterface(for: ip("203.0.113.5"), among: ifaces) == nil, "a routed address is not bound")
expect(SonosDiscovery.onLinkInterface(for: ip("192.0.2.1"), among: ifaces) == nil, "an own address is not a speaker")
expect(!SonosDiscovery.isDiscoveryInterface(name: "en0", address: ip("100.64.0.10")), "CGNAT / Tailscale 100.64/10 is skipped")
expect(!SonosDiscovery.isDiscoveryInterface(name: "en0", address: ip("100.127.255.1")), "upper end of 100.64/10 is skipped")
expect(SonosDiscovery.isDiscoveryInterface(name: "en0", address: ip("100.128.0.1")), "100.128/16 is outside 100.64/10")

// MARK: Sweep targets

let slash24 = SonosDiscovery.LanInterface(name: "en0", index: 4, address: ip("192.0.2.20"), netmask: ip("255.255.255.0"))
let t24 = SonosDiscovery.sweepTargets([slash24])
expect(t24.count == 253, "a /24 sweeps 254 hosts minus the Mac itself (got \(t24.count))")
expect(!t24.contains { $0.ip == ip("192.0.2.20") }, "the Mac's own address is not probed")
expect(!t24.contains { $0.ip == ip("192.0.2.0") || $0.ip == ip("192.0.2.255") }, "network and broadcast addresses are not probed")
expect(t24.allSatisfy { $0.ifIndex == 4 }, "every probe is bound to its interface")

let slash22 = SonosDiscovery.LanInterface(name: "en0", index: 4, address: ip("10.20.1.5"), netmask: ip("255.255.252.0"))
expect(SonosDiscovery.sweepTargets([slash22]).count == 1021, "a /22 is swept whole (1022 hosts minus the Mac)")

let slash16 = SonosDiscovery.LanInterface(name: "en0", index: 4, address: ip("10.20.1.5"), netmask: ip("255.255.0.0"))
let t16 = SonosDiscovery.sweepTargets([slash16])
expect(t16.count == 253, "a subnet larger than a /22 sweeps only the /24 around the Mac")
expect(t16.allSatisfy { ($0.ip & 0xFFFF_FF00) == ip("10.20.1.0") }, "the fallback /24 is the Mac's own")

let slash30 = SonosDiscovery.LanInterface(name: "en7", index: 11, address: ip("198.51.100.5"), netmask: ip("255.255.255.252"))
let t30 = SonosDiscovery.sweepTargets([slash30])
expect(t30.map { $0.ip } == [ip("198.51.100.6")], "a /30 direct link probes its one peer")
expect(SonosDiscovery.sweepTargets([slash24, slash24]).count == 253, "a subnet seen on two interfaces is probed once")

// MARK: SSDP answers

let sonosAnswer = "HTTP/1.1 200 OK\r\nCACHE-CONTROL: max-age = 1800\r\nLOCATION: http://192.0.2.50:1400/xml/device_description.xml\r\nSERVER: Linux UPnP/1.0 Sonos/80.1-55014 (ZPS36)\r\nST: urn:schemas-upnp-org:device:ZonePlayer:1\r\n\r\n"
expect(SonosDiscovery.isSonosSSDPResponse(Data(sonosAnswer.utf8)), "a ZonePlayer answer is recognised")
let routerAnswer = "HTTP/1.1 200 OK\r\nSERVER: RouterOS UPnP/1.0\r\nST: upnp:rootdevice\r\n\r\n"
expect(!SonosDiscovery.isSonosSSDPResponse(Data(routerAnswer.utf8)), "other UPnP devices are ignored")

// MARK: Device description

let description = """
<?xml version="1.0" encoding="utf-8" ?>
<root xmlns="urn:schemas-upnp-org:device-1-0">
  <device>
    <manufacturer>Sonos, Inc.</manufacturer>
    <modelNumber>S31</modelNumber>
    <modelName>Sonos Beam</modelName>
    <roomName>Living Room</roomName>
    <UDN>uuid:RINCON_000E58A1B2C301400</UDN>
  </device>
</root>
"""
let beam = SonosDiscovery.parseDeviceDescription(ip: "192.0.2.50", xml: description)
expect(beam?.room == "Living Room", "room name is read")
expect(beam?.model == "Sonos Beam" && beam?.modelNumber == "S31", "model name and number are read")
expect(beam?.rincon == "RINCON_000E58A1B2C301400", "the uuid: prefix is removed from the UDN")
expect(beam?.isSoundbar == true, "a Beam is a soundbar")
expect(beam?.json["model_number"] as? String == "S31" && beam?.json["is_soundbar"] as? Bool == true,
       "JSON uses the CLI / BeamWin field names")

let sanitized = SonosDiscovery.parseDeviceDescription(ip: "192.0.2.50", xml: description, sanitize: { v, f in
    let cleaned = (v ?? "").replacingOccurrences(of: " ", with: "_")
    return cleaned.isEmpty ? f : cleaned
})
expect(sanitized?.room == "Living_Room", "LAN-controlled names go through the sanitizer")

let unnamed = "<root><device><manufacturer>Sonos, Inc.</manufacturer><UDN>uuid:RINCON_000E58A1B2C301400</UDN></device></root>"
let fallback = SonosDiscovery.parseDeviceDescription(ip: "192.0.2.51", xml: unnamed)
expect(fallback?.room == "beam" && fallback?.model == "Sonos", "missing names fall back like BeamWin")

let printer = "<root><device><manufacturer>Example Printers</manufacturer><modelName>LaserJet</modelName></device></root>"
expect(SonosDiscovery.parseDeviceDescription(ip: "192.0.2.60", xml: printer) == nil, "non-Sonos devices are dropped")

// MARK: Ranking

let kitchen = speaker("192.0.2.61", room: "Kitchen", model: "Sonos One", rincon: "RINCON_KITCHEN")
let den = speaker("192.0.2.62", room: "Den", model: "Sonos Arc", rincon: "RINCON_DEN")
let living = speaker("192.0.2.50", room: "Living Room", model: "Sonos Beam", rincon: "RINCON_000E58A1B2C301400")
let ranked = SonosDiscovery.rank([kitchen, den, living])
expect(ranked.map { $0.room } == ["Living Room", "Den", "Kitchen"], "Beam first, then soundbars, then the rest")

// MARK: Which speaker may be written into config.json

let all = ranked
expect(SonosDiscovery.selectSpeaker([], configuredRincon: nil, configuredIp: nil, pin: true) == nil, "nothing found: nothing chosen")
expect(SonosDiscovery.selectSpeaker(all, configuredRincon: "RINCON_KITCHEN", configuredIp: nil, pin: false) == nil,
       "pin=false only lists")
expect(SonosDiscovery.selectSpeaker(all, configuredRincon: "RINCON_KITCHEN", configuredIp: nil, pin: true) == living,
       "pin=true takes the best-ranked speaker")
expect(SonosDiscovery.selectSpeaker(all, configuredRincon: " rincon_kitchen ", configuredIp: "192.0.2.50", pin: nil) == kitchen,
       "the configured speaker is matched on its RINCON (trimmed, any case), wherever it moved")
expect(SonosDiscovery.selectSpeaker([kitchen, den], configuredRincon: "RINCON_000E58A1B2C301400", configuredIp: "192.0.2.50", pin: nil) == nil,
       "while the configured speaker is offline no other room is adopted")
expect(SonosDiscovery.selectSpeaker(all, configuredRincon: "", configuredIp: "192.0.2.62", pin: nil) == den,
       "first run: the speaker at the configured IP wins")
expect(SonosDiscovery.selectSpeaker(all, configuredRincon: nil, configuredIp: "192.0.2.99", pin: nil) == living,
       "first run with no answer at the configured IP: the best-ranked speaker")

if failures > 0 {
    FileHandle.standardError.write(Data("\(failures) of \(checks) discovery checks failed\n".utf8))
    exit(1)
}
print("discovery-tool: all \(checks) checks passed")
