import Darwin
import Foundation

// MARK: - Native Sonos speaker discovery (SSDP + TCP :1400 sweep)
//
// Beam.app finds the speaker by itself; it no longer runs the optional Python CLI for this.
// Mirrors windows/BeamWin/Services/SonosDiscovery.cs and discover_sonos_speakers / select_speaker in
// macos/cli/sonos-beam:
//   1. SSDP M-SEARCH for ZonePlayer on every active en* IPv4 interface, bound to that interface
//      (IP_BOUND_IF), so a VPN such as Tailscale cannot take the multicast.
//   2. Only when SSDP found nothing and a sweep is allowed: a TCP :1400 connect sweep of each
//      interface's subnet (capped at a /22, otherwise the /24 around the Mac's address).
//   3. /xml/device_description.xml of every candidate; only Sonos devices are kept.
//
// This file uses Foundation and Darwin only, so macos/tests/discovery-tool can compile it on its own
// and check the parsing and selection rules on CI. The app-side wrapper that writes config.json is
// SpeakerDiscovery in BeamApp.swift.

struct DiscoveredSonos: Equatable {
    let ip: String
    let room: String
    let model: String
    let modelNumber: String
    let rincon: String
    let isSoundbar: Bool

    /// Same field names as the CLI's `discover --json` and BeamWin's beam_discover.
    var json: [String: Any] {
        ["ip": ip, "room": room, "model": model, "model_number": modelNumber, "rincon": rincon, "is_soundbar": isSoundbar]
    }
}

enum SonosDiscovery {
    struct LanInterface: Equatable {
        let name: String
        let index: UInt32
        /// IPv4 address and netmask in host byte order.
        let address: UInt32
        let netmask: UInt32
    }

    static let ssdpSearchMessage =
        "M-SEARCH * HTTP/1.1\r\n" +
        "HOST: 239.255.255.250:1900\r\n" +
        "MAN: \"ssdp:discover\"\r\n" +
        "MX: 1\r\n" +
        "ST: urn:schemas-upnp-org:device:ZonePlayer:1\r\n\r\n"
    static let ssdpWindowSeconds: TimeInterval = 1.5
    static let sweepConnectTimeoutMs = 250
    /// Sockets open at once during the sweep. GUI apps start with a soft limit of 256 descriptors,
    /// which the HTTP listener, SSE clients and audio also use.
    static let sweepBatchSize = 128
    /// Largest subnet swept per interface (a /22); bigger ones sweep the /24 around the Mac instead.
    static let maxSweepHosts: UInt32 = 1024

    // MARK: Pure helpers (no I/O)

    static func ipString(_ v: UInt32) -> String {
        "\((v >> 24) & 0xFF).\((v >> 16) & 0xFF).\((v >> 8) & 0xFF).\(v & 0xFF)"
    }

    static func ipValue(_ text: String) -> UInt32? {
        var a = in_addr()
        guard inet_pton(AF_INET, text, &a) == 1 else { return nil }
        return UInt32(bigEndian: a.s_addr)
    }

    /// Parses "a.b.c.d/n" (n 0...32; a bare address means /32) into network and mask, host byte order.
    static func parseCIDR(_ text: String) -> (network: UInt32, mask: UInt32)? {
        let parts = text.trimmingCharacters(in: .whitespacesAndNewlines).split(separator: "/", omittingEmptySubsequences: false)
        guard parts.count == 1 || parts.count == 2, let addr = ipValue(String(parts[0])) else { return nil }
        var bits = 32
        if parts.count == 2 {
            guard let b = Int(parts[1]), (0...32).contains(b), parts[1].allSatisfy({ $0.isASCII && $0.isNumber }) else { return nil }
            bits = b
        }
        let mask: UInt32 = bits == 0 ? 0 : UInt32.max << UInt32(32 - bits)
        return (addr & mask, mask)
    }

    /// Whether `ip` lies in `cidr` (false when either does not parse, so an empty direct_link_cidr matches nothing).
    static func cidrContains(_ cidr: String, ip: String) -> Bool {
        guard let net = parseCIDR(cidr), let addr = ipValue(ip) else { return false }
        return (addr & net.mask) == net.network
    }

    /// "Direct Ethernet": inside direct_link_cidr, or IPv4 link-local (169.254.0.0/16). Same rule as
    /// NetRoutes.IsDirectLink in BeamWin.
    static func isDirectLink(_ ip: String, directLinkCIDR: String) -> Bool {
        if let addr = ipValue(ip), (addr >> 16) == 0xA9FE { return true }
        return cidrContains(directLinkCIDR, ip: ip)
    }

    /// The interface whose own subnet contains `ip` (the most specific one; en* wins a tie), or nil
    /// when the address is only reachable through a router. Sonos requests are bound to it with
    /// IP_BOUND_IF, so a speaker on a second network port (a direct cable, a separate VLAN) is
    /// reached there even when a VPN or the primary interface would otherwise take the route. Same
    /// idea as _ifindex_for_ip in macos/cli/sonos-beam.
    static func onLinkInterface(for ip: UInt32, among ifaces: [LanInterface]) -> LanInterface? {
        var best: LanInterface?
        for i in ifaces where i.netmask != 0 && i.netmask != UInt32.max && (ip & i.netmask) == (i.address & i.netmask) && ip != i.address {
            guard let b = best else { best = i; continue }
            if i.netmask > b.netmask || (i.netmask == b.netmask && i.name.hasPrefix("en") && !b.name.hasPrefix("en")) {
                best = i
            }
        }
        return best
    }

    /// Ethernet / Wi-Fi (en*) addresses only; link-local 169.254/16 and CGNAT 100.64/10 (Tailscale)
    /// are skipped, as in the CLI and BeamWin.
    static func isDiscoveryInterface(name: String, address: UInt32) -> Bool {
        guard name.hasPrefix("en") else { return false }
        if (address >> 16) == 0xA9FE { return false }          // 169.254.0.0/16
        if (address >> 22) == ((100 << 2) | 1) { return false } // 100.64.0.0/10
        return address != 0
    }

    /// TCP :1400 sweep targets: every host of each interface's subnet except the Mac itself and the
    /// broadcast address, at most a /22 per interface (larger or /32 masks sweep the /24 around the
    /// Mac). Each target carries the interface index to bind to.
    static func sweepTargets(_ ifaces: [LanInterface]) -> [(ip: UInt32, ifIndex: UInt32)] {
        var out: [(ip: UInt32, ifIndex: UInt32)] = []
        var seen = Set<UInt32>()
        for iface in ifaces {
            var mask = iface.netmask
            var hostCount = ~mask
            if hostCount > maxSweepHosts || hostCount == 0 {
                mask = 0xFFFF_FF00
                hostCount = 255
            }
            let network = iface.address & mask
            var h: UInt32 = 1
            while h < hostCount {
                let candidate = network &+ h
                if candidate != iface.address && seen.insert(candidate).inserted {
                    out.append((ip: candidate, ifIndex: iface.index))
                }
                h += 1
            }
        }
        return out
    }

    /// True for an SSDP answer from a Sonos ZonePlayer.
    static func isSonosSSDPResponse(_ data: Data) -> Bool {
        let text = String(decoding: data, as: UTF8.self).lowercased()
        return text.contains("sonos") || text.contains("zoneplayer")
    }

    static func xmlTag(_ tag: String, in xml: String) -> String? {
        guard let s = xml.range(of: "<\(tag)>"),
              let e = xml.range(of: "</\(tag)>", range: s.upperBound..<xml.endIndex) else {
            return nil
        }
        return String(xml[s.upperBound..<e.lowerBound]).trimmingCharacters(in: .whitespacesAndNewlines)
    }

    /// The speaker described by a /xml/device_description.xml body, or nil when it is not a Sonos
    /// device. `sanitize(value, fallback)` cleans LAN-controlled names (LanText.sanitize in the app).
    static func parseDeviceDescription(ip: String, xml: String,
                                       sanitize: (String?, String) -> String = { v, f in (v?.isEmpty ?? true) ? f : v! }) -> DiscoveredSonos? {
        guard xml.range(of: "Sonos", options: .caseInsensitive) != nil else { return nil }
        let room = sanitize(xmlTag("roomName", in: xml), "beam")
        let model = sanitize(xmlTag("modelName", in: xml), "Sonos")
        let modelNumber = xmlTag("modelNumber", in: xml) ?? ""
        let udn = xmlTag("UDN", in: xml) ?? ""
        let rincon = udn.lowercased().hasPrefix("uuid:") ? String(udn.dropFirst(5)) : udn
        let low = model.lowercased()
        let isBar = ["beam", "arc", "ray", "playbar", "playbase"].contains { low.contains($0) }
        return DiscoveredSonos(ip: ip, room: room, model: model, modelNumber: modelNumber, rincon: rincon, isSoundbar: isBar)
    }

    /// Beam first, then other soundbars, then the rest; by room name within each group.
    static func rank(_ found: [DiscoveredSonos]) -> [DiscoveredSonos] {
        func group(_ d: DiscoveredSonos) -> Int {
            if d.model.lowercased().contains("beam") { return 0 }
            return d.isSoundbar ? 1 : 2
        }
        return found.sorted { a, b in
            let ga = group(a), gb = group(b)
            if ga != gb { return ga < gb }
            let byRoom = a.room.caseInsensitiveCompare(b.room)
            if byRoom != .orderedSame { return byRoom == .orderedAscending }
            return a.ip < b.ip
        }
    }

    /// Which discovered speaker may be written into config.json, or nil to leave config alone.
    /// `pin` true (explicit request): the best-ranked speaker. false: none (list only). nil
    /// (automatic rediscovery, Rescan, agent without pin): only the configured speaker, matched on
    /// its RINCON, so it is followed to a new IP but never replaced by another room while it is
    /// offline. With no RINCON configured yet (first run): the speaker at the configured IP if it
    /// answered, otherwise the best-ranked one. Mirrors SonosDiscovery.SelectSpeaker (C#) and
    /// select_speaker (Python CLI).
    static func selectSpeaker(_ found: [DiscoveredSonos], configuredRincon: String?, configuredIp: String?,
                              pin: Bool?) -> DiscoveredSonos? {
        if found.isEmpty || pin == false { return nil }
        if pin == true { return found[0] }
        let want = (configuredRincon ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        if !want.isEmpty {
            return found.first {
                $0.rincon.trimmingCharacters(in: .whitespacesAndNewlines).caseInsensitiveCompare(want) == .orderedSame
            }
        }
        let ip = (configuredIp ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        if !ip.isEmpty, let atIp = found.first(where: { $0.ip == ip }) { return atIp }
        return found[0]
    }

    // MARK: Network

    /// Active en* IPv4 interfaces that take part in discovery.
    static func lanInterfaces() -> [LanInterface] {
        var head: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&head) == 0, let first = head else { return [] }
        defer { freeifaddrs(head) }
        var out: [LanInterface] = []
        var cur: UnsafeMutablePointer<ifaddrs>? = first
        while let p = cur {
            let ifa = p.pointee
            cur = ifa.ifa_next
            guard (ifa.ifa_flags & UInt32(IFF_UP)) != 0, (ifa.ifa_flags & UInt32(IFF_LOOPBACK)) == 0,
                  let addr = ifa.ifa_addr, addr.pointee.sa_family == sa_family_t(AF_INET),
                  let mask = ifa.ifa_netmask else { continue }
            let name = String(cString: ifa.ifa_name)
            let local = addr.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { UInt32(bigEndian: $0.pointee.sin_addr.s_addr) }
            let m = mask.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { UInt32(bigEndian: $0.pointee.sin_addr.s_addr) }
            guard isDiscoveryInterface(name: name, address: local) else { continue }
            out.append(LanInterface(name: name, index: UInt32(if_nametoindex(name)), address: local, netmask: m))
        }
        return out
    }

    /// Every interface that is up with an IPv4 address (loopback excluded, link-local and VPNs
    /// included), for `onLinkInterface`.
    static func ipv4Interfaces() -> [LanInterface] {
        var head: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&head) == 0, let first = head else { return [] }
        defer { freeifaddrs(head) }
        var out: [LanInterface] = []
        var cur: UnsafeMutablePointer<ifaddrs>? = first
        while let p = cur {
            let ifa = p.pointee
            cur = ifa.ifa_next
            guard (ifa.ifa_flags & UInt32(IFF_UP)) != 0, (ifa.ifa_flags & UInt32(IFF_LOOPBACK)) == 0,
                  let addr = ifa.ifa_addr, addr.pointee.sa_family == sa_family_t(AF_INET),
                  let mask = ifa.ifa_netmask else { continue }
            let name = String(cString: ifa.ifa_name)
            let local = addr.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { UInt32(bigEndian: $0.pointee.sin_addr.s_addr) }
            let m = mask.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { UInt32(bigEndian: $0.pointee.sin_addr.s_addr) }
            out.append(LanInterface(name: name, index: UInt32(if_nametoindex(name)), address: local, netmask: m))
        }
        return out
    }

    /// Sends one M-SEARCH per interface (in parallel) and collects the addresses of Sonos answers
    /// received within ssdpWindowSeconds.
    static func ssdpSearch(_ ifaces: [LanInterface]) -> Set<String> {
        guard !ifaces.isEmpty else { return [] }
        let lock = NSLock()
        var found = Set<String>()
        DispatchQueue.concurrentPerform(iterations: ifaces.count) { i in
            let hits = ssdpSearch(on: ifaces[i])
            lock.lock()
            found.formUnion(hits)
            lock.unlock()
        }
        return found
    }

    private static func ssdpSearch(on iface: LanInterface) -> Set<String> {
        let fd = Darwin.socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP)
        guard fd >= 0 else { return [] }
        defer { Darwin.close(fd) }

        var one: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &one, socklen_t(MemoryLayout<Int32>.size))
        var ifIndex = iface.index
        if ifIndex != 0 {
            setsockopt(fd, IPPROTO_IP, 25 /* IP_BOUND_IF */, &ifIndex, socklen_t(MemoryLayout<UInt32>.size))
        }
        var multicastIf = in_addr(s_addr: iface.address.bigEndian)
        setsockopt(fd, IPPROTO_IP, IP_MULTICAST_IF, &multicastIf, socklen_t(MemoryLayout<in_addr>.size))

        var local = sockaddr_in()
        local.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        local.sin_family = sa_family_t(AF_INET)
        local.sin_port = 0
        local.sin_addr.s_addr = 0  // INADDR_ANY
        let bound = withUnsafePointer(to: &local) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { Darwin.bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) }
        }
        guard bound == 0 else { return [] }

        var dest = sockaddr_in()
        dest.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        dest.sin_family = sa_family_t(AF_INET)
        dest.sin_port = UInt16(1900).bigEndian
        guard inet_pton(AF_INET, "239.255.255.250", &dest.sin_addr) == 1 else { return [] }
        let message = Array(ssdpSearchMessage.utf8)
        let sent = withUnsafePointer(to: &dest) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.sendto(fd, message, message.count, 0, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        guard sent == message.count else { return [] }

        var found = Set<String>()
        var buf = [UInt8](repeating: 0, count: 4096)
        let bufCapacity = buf.count
        let deadline = Date().addingTimeInterval(ssdpWindowSeconds)
        while true {
            let remainingMs = Int(deadline.timeIntervalSinceNow * 1000)
            if remainingMs <= 0 { break }
            var pfd = pollfd(fd: fd, events: Int16(POLLIN), revents: 0)
            let ready = Darwin.poll(&pfd, 1, Int32(remainingMs))
            if ready < 0 {
                if errno == EINTR { continue }
                break
            }
            if ready == 0 { break }
            var from = sockaddr_in()
            var fromLen = socklen_t(MemoryLayout<sockaddr_in>.size)
            let n = withUnsafeMutablePointer(to: &from) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    Darwin.recvfrom(fd, &buf, bufCapacity, 0, $0, &fromLen)
                }
            }
            if n < 0 {
                if errno == EINTR { continue }
                break
            }
            if n > 0 && isSonosSSDPResponse(Data(buf[0..<n])) {
                found.insert(ipString(UInt32(bigEndian: from.sin_addr.s_addr)))
            }
        }
        return found
    }

    /// Hosts that accept a TCP connection on :1400, probed with non-blocking connects in batches of
    /// sweepBatchSize (each batch waits at most sweepConnectTimeoutMs).
    static func sweep1400(_ targets: [(ip: UInt32, ifIndex: UInt32)]) -> Set<String> {
        var hits = Set<String>()
        var start = 0
        while start < targets.count {
            let batch = targets[start..<min(start + sweepBatchSize, targets.count)]
            start += sweepBatchSize
            var pfds: [pollfd] = []
            var ips: [UInt32] = []
            for target in batch {
                let fd = Darwin.socket(AF_INET, SOCK_STREAM, 0)
                guard fd >= 0 else { continue }
                var noSigPipe: Int32 = 1
                setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &noSigPipe, socklen_t(MemoryLayout<Int32>.size))
                var ifIndex = target.ifIndex
                if ifIndex != 0 {
                    setsockopt(fd, IPPROTO_IP, 25 /* IP_BOUND_IF */, &ifIndex, socklen_t(MemoryLayout<UInt32>.size))
                }
                let flags = fcntl(fd, F_GETFL, 0)
                _ = fcntl(fd, F_SETFL, flags | O_NONBLOCK)
                var addr = sockaddr_in()
                addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
                addr.sin_family = sa_family_t(AF_INET)
                addr.sin_port = UInt16(1400).bigEndian
                addr.sin_addr.s_addr = target.ip.bigEndian
                let rc = withUnsafePointer(to: &addr) {
                    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { Darwin.connect(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) }
                }
                if rc == 0 {
                    hits.insert(ipString(target.ip))
                    Darwin.close(fd)
                } else if errno == EINPROGRESS {
                    pfds.append(pollfd(fd: fd, events: Int16(POLLOUT), revents: 0))
                    ips.append(target.ip)
                } else {
                    Darwin.close(fd)
                }
            }

            var pending = pfds.count
            let pollCount = nfds_t(pfds.count)
            let deadline = Date().addingTimeInterval(Double(sweepConnectTimeoutMs) / 1000.0)
            while pending > 0 {
                let remainingMs = Int(deadline.timeIntervalSinceNow * 1000)
                if remainingMs <= 0 { break }
                let ready = Darwin.poll(&pfds, pollCount, Int32(remainingMs))
                if ready < 0 {
                    if errno == EINTR { continue }
                    break
                }
                if ready == 0 { break }
                for i in pfds.indices where pfds[i].fd >= 0 && pfds[i].revents != 0 {
                    var soError: Int32 = 0
                    var len = socklen_t(MemoryLayout<Int32>.size)
                    if (pfds[i].revents & Int16(POLLOUT)) != 0,
                       getsockopt(pfds[i].fd, SOL_SOCKET, SO_ERROR, &soError, &len) == 0, soError == 0 {
                        hits.insert(ipString(ips[i]))
                    }
                    Darwin.close(pfds[i].fd)
                    pfds[i].fd = -1  // poll() skips negative descriptors
                    pending -= 1
                }
            }
            for p in pfds where p.fd >= 0 { Darwin.close(p.fd) }
        }
        return hits
    }

    /// Finds Sonos speakers on the LAN, best match first. `allowSweep` false (automatic offline
    /// retries) uses SSDP only. `fetchDescription(ip)` returns /xml/device_description.xml or nil.
    static func discover(allowSweep: Bool,
                         fetchDescription: @escaping (String) -> String?,
                         sanitize: @escaping (String?, String) -> String) -> [DiscoveredSonos] {
        let ifaces = lanInterfaces()
        var candidates = ssdpSearch(ifaces)
        if candidates.isEmpty && allowSweep {
            candidates = sweep1400(sweepTargets(ifaces))
        }
        let ips = candidates.sorted()
        guard !ips.isEmpty else { return [] }
        let lock = NSLock()
        var found: [DiscoveredSonos] = []
        DispatchQueue.concurrentPerform(iterations: ips.count) { i in
            guard let xml = fetchDescription(ips[i]),
                  let info = parseDeviceDescription(ip: ips[i], xml: xml, sanitize: sanitize) else { return }
            lock.lock()
            found.append(info)
            lock.unlock()
        }
        return rank(found)
    }
}
