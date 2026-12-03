import AppKit
import SwiftUI
import CoreAudio
import Darwin
import Foundation
import Network
import ServiceManagement
import UniformTypeIdentifiers
import UserNotifications

// MARK: - Low-Latency UPnP Client (IP_BOUND_IF -> the interface on the speaker's subnet)

/// A speaker command that did not happen: the speaker answered with an HTTP error, usually a UPnP
/// SOAP fault (HTTP 500 with an errorCode such as 402 invalid args), or it did not answer in time.
struct SonosSOAPError: Error, LocalizedError {
    let action: String
    /// nil when the speaker did not answer at all (timeout, connection refused).
    let httpStatus: Int?
    let upnpErrorCode: Int?
    let upnpErrorDescription: String?
    let detail: String

    var errorDescription: String? {
        guard let status = httpStatus else { return "Sonos did not answer \(action): \(detail)" }
        var msg = "Sonos rejected \(action): HTTP \(status)"
        if let code = upnpErrorCode { msg += ", UPnP error \(code)" }
        if let desc = upnpErrorDescription, !desc.isEmpty { msg += " (\(desc))" }
        return msg
    }

    /// The ok=false tool result for this failure (same fields as BeamWin and the Python server).
    func payload(tool: String) -> [String: Any] {
        guard let status = httpStatus else {
            return ["ok": false, "error": "sonos_unreachable", "tool": tool, "action": action, "detail": errorDescription ?? detail,
                    "hint": "The speaker did not answer. Check that it is powered on and on this network, or run beam_discover."]
        }
        return ["ok": false, "error": "sonos_soap_failed", "tool": tool, "action": action, "http_status": status,
                "upnp_error": upnpErrorCode.map { $0 as Any } ?? NSNull(),
                "upnp_error_description": upnpErrorDescription.map { $0 as Any } ?? NSNull(),
                "hint": "The speaker refused this command, so nothing changed for this step. Check the value, or call beam_status to see the current state."]
    }
}

/// The last `maxEntries` speaker commands that failed (window, menu bar or agent), in memory only.
/// beam_status and beam://status include them, so a diagnosis sees what the speaker refused.
final class SpeakerErrorLog: @unchecked Sendable {
    static let shared = SpeakerErrorLog()
    static let maxEntries = 20

    private let lock = NSLock()
    private var entries: [(date: Date, what: String, reason: String)] = []

    /// Records a failure and returns its short reason ("UPnP error 402", "timeout", ...).
    @discardableResult
    func record(_ what: String, _ error: Error) -> String {
        let reason = Self.describe(error)
        lock.lock()
        entries.append((Date(), what, reason))
        if entries.count > Self.maxEntries { entries.removeFirst(entries.count - Self.maxEntries) }
        lock.unlock()
        return reason
    }

    /// Entries shaped for JSON, newest last.
    func snapshot() -> [[String: Any]] {
        lock.lock()
        defer { lock.unlock() }
        let fmt = ISO8601DateFormatter()
        return entries.map { ["utc": fmt.string(from: $0.date), "what": $0.what, "reason": $0.reason] }
    }

    static func describe(_ error: Error) -> String {
        if let e = error as? SonosSOAPError {
            if e.httpStatus == nil { return e.detail.contains("within") || e.detail.contains("longer") ? "timeout" : "speaker unreachable" }
            if let code = e.upnpErrorCode {
                if let desc = e.upnpErrorDescription, !desc.isEmpty { return "UPnP error \(code) (\(desc))" }
                return "UPnP error \(code)"
            }
            return "HTTP \(e.httpStatus ?? 0)"
        }
        return error.localizedDescription
    }
}

final class SonosUPnPClient: @unchecked Sendable {
    // The main thread (discovery, IP entry, agent beam_discover), the poll queue (rincon sync) and
    // agent handler threads all read and write these, and a Swift String is not safe to assign
    // while another thread reads it. Every access goes through `stateLock`; sendHTTP takes one
    // snapshot per request so a concurrent change never mixes two addresses in one exchange.
    private let stateLock = NSLock()
    private var ipValue: String
    private var rinconValue: String

    var ip: String {
        get { stateLock.lock(); defer { stateLock.unlock() }; return ipValue }
        set { stateLock.lock(); ipValue = newValue; stateLock.unlock() }
    }
    var rincon: String {
        get { stateLock.lock(); defer { stateLock.unlock() }; return rinconValue }
        set { stateLock.lock(); rinconValue = newValue; stateLock.unlock() }
    }

    init(ip: String = "", rincon: String = "") {
        self.ipValue = ip
        self.rinconValue = rincon
    }

    /// Interface index to bind requests for an address to (0: let routing decide), cached for a few
    /// seconds per address so a poll burst does not walk getifaddrs for every request.
    private static let bindLock = NSLock()
    private static var bindCache: [String: (index: UInt32, at: Date)] = [:]

    /// The interface whose own subnet holds the speaker (a direct cable, link-local or the LAN
    /// port), so a VPN or a second default route cannot carry Sonos traffic elsewhere. Addresses
    /// that are only reachable through a router are not bound.
    static func boundInterfaceIndex(for ip: String) -> UInt32 {
        bindLock.lock()
        if let hit = bindCache[ip], Date().timeIntervalSince(hit.at) < 5 { bindLock.unlock(); return hit.index }
        bindLock.unlock()
        var index: UInt32 = 0
        if let value = SonosDiscovery.ipValue(ip),
           let iface = SonosDiscovery.onLinkInterface(for: value, among: SonosDiscovery.ipv4Interfaces()) {
            index = iface.index
        }
        bindLock.lock()
        if bindCache.count > 32 { bindCache.removeAll() }
        bindCache[ip] = (index, Date())
        bindLock.unlock()
        return index
    }

    /// Largest speaker response accepted (headers and body). Anything on the LAN can answer on
    /// :1400, so reads are capped in size and in total time instead of buffering whatever is sent
    /// until the peer stops (SO_RCVTIMEO alone lets a slow trickle run forever).
    static let maxResponseBytes = 1024 * 1024

    /// The status poll (BeamViewModel.refresh) runs on its own serial queue, and its parallel SOAP
    /// queries on a pool capped at 8, so a slow or unreachable speaker never parks a pile of
    /// threads from the shared GCD pool.
    static let pollQueue = DispatchQueue(label: "beam.sonos.poll", qos: .userInitiated)
    static let pollQueryQueue: OperationQueue = {
        let q = OperationQueue()
        q.name = "beam.sonos.poll-queries"
        q.maxConcurrentOperationCount = 8
        q.qualityOfService = .userInitiated
        return q
    }()

    private func sendHTTP(method: String, path: String, headers: [(String, String)], body: Data?, timeoutSec: Int = 2, action: String? = nil) throws -> String {
        let what = action ?? "\(method) \(path)"
        // One consistent snapshot for the whole exchange (see stateLock).
        let ip = self.ip
        func unreachable(_ detail: String) -> SonosSOAPError {
            SonosSOAPError(action: what, httpStatus: nil, upnpErrorCode: nil, upnpErrorDescription: nil, detail: detail)
        }
        let fd = Darwin.socket(AF_INET, SOCK_STREAM, 0)
        guard fd >= 0 else { throw NSError(domain: "SonosSocket", code: Int(errno)) }
        defer { Darwin.close(fd) }

        var tv = timeval(tv_sec: timeoutSec, tv_usec: 0)
        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
        setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

        var noSigPipe: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &noSigPipe, socklen_t(MemoryLayout<Int32>.size))

        var ifidx = Self.boundInterfaceIndex(for: ip)
        if ifidx != 0 {
            setsockopt(fd, IPPROTO_IP, 25 /* IP_BOUND_IF */, &ifidx, socklen_t(MemoryLayout<UInt32>.size))
        }

        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = UInt16(1400).bigEndian
        guard inet_pton(AF_INET, ip, &addr.sin_addr) == 1 else {
            throw NSError(domain: "SonosSocket", code: -1)
        }

        // SO_SNDTIMEO does not bound connect() on Darwin: a powered-off speaker or a routed path that
        // drops SYNs would block here until TCP gives up (up to about 75 s). Connect non-blocking and
        // wait in poll() for at most timeoutSec, then go back to blocking I/O for send/recv, which the
        // SO_RCVTIMEO/SO_SNDTIMEO values above do bound.
        let flags = fcntl(fd, F_GETFL, 0)
        _ = fcntl(fd, F_SETFL, flags | O_NONBLOCK)
        let cres = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.connect(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        if cres != 0 {
            let cerr = errno
            guard cerr == EINPROGRESS || cerr == EINTR else {
                throw unreachable("connect to \(ip):1400 failed: \(String(cString: strerror(cerr)))")
            }
            let connectDeadline = Date().addingTimeInterval(TimeInterval(max(1, timeoutSec)))
            var pfd = pollfd(fd: fd, events: Int16(POLLOUT), revents: 0)
            var ready: Int32 = 0
            while true {
                let remainingMs = Int32(max(0, connectDeadline.timeIntervalSinceNow * 1000))
                pfd.revents = 0
                ready = Darwin.poll(&pfd, 1, remainingMs)
                if ready < 0 && errno == EINTR && connectDeadline.timeIntervalSinceNow > 0 { continue }
                break
            }
            if ready == 0 || (ready < 0 && errno == EINTR) {
                throw unreachable("connect to \(ip):1400 did not complete within \(max(1, timeoutSec)) s")
            }
            if ready < 0 {
                throw unreachable("connect to \(ip):1400 failed: \(String(cString: strerror(errno)))")
            }
            var soErr: Int32 = 0
            var soLen = socklen_t(MemoryLayout<Int32>.size)
            if getsockopt(fd, SOL_SOCKET, SO_ERROR, &soErr, &soLen) != 0 { soErr = errno }
            guard soErr == 0 else {
                throw unreachable("connect to \(ip):1400 failed: \(String(cString: strerror(soErr)))")
            }
        }
        _ = fcntl(fd, F_SETFL, flags)

        var req = "\(method) \(path) HTTP/1.1\r\nHost: \(ip):1400\r\nConnection: close\r\n"
        for (k, v) in headers {
            req += "\(k): \(v)\r\n"
        }
        if let body = body {
            req += "Content-Length: \(body.count)\r\n"
        }
        req += "\r\n"

        var wire = Data(req.utf8)
        if let body = body { wire.append(body) }

        try wire.withUnsafeBytes { raw in
            guard let base = raw.baseAddress else { return }
            var sent = 0
            while sent < wire.count {
                let n = Darwin.send(fd, base.advanced(by: sent), wire.count - sent, 0)
                if n <= 0 { throw unreachable("send failed: \(String(cString: strerror(errno)))") }
                sent += n
            }
        }

        var resp = Data()
        var buf = [UInt8](repeating: 0, count: 4096)
        let readDeadline = Date().addingTimeInterval(TimeInterval(max(1, timeoutSec) * 2))
        while true {
            let n = Darwin.recv(fd, &buf, buf.count, 0)
            if n > 0 {
                if resp.count + n > Self.maxResponseBytes {
                    throw NSError(domain: "SonosSocket", code: Int(EMSGSIZE),
                                  userInfo: [NSLocalizedDescriptionKey: "Sonos response exceeds \(Self.maxResponseBytes / 1024) KB"])
                }
                resp.append(contentsOf: buf[0..<n])
                if Date() > readDeadline {
                    throw unreachable("response took longer than \(max(1, timeoutSec) * 2) s")
                }
                if Self.responseComplete(resp) { break }
            } else if n == 0 {
                break
            } else if errno == EINTR {
                continue
            } else {
                // SO_RCVTIMEO expired (EAGAIN) or the connection failed: a cut-off body must never be
                // mistaken for a full reply.
                throw unreachable("no complete response within \(timeoutSec) s (\(String(cString: strerror(errno))))")
            }
        }

        let sep = Data([0x0D, 0x0A, 0x0D, 0x0A])
        guard let sepRange = resp.range(of: sep) else {
            throw unreachable("incomplete HTTP response (\(resp.count) bytes)")
        }
        let headerText = String(data: resp[..<sepRange.lowerBound], encoding: .ascii) ?? ""
        var bodyData = Data(resp[sepRange.upperBound...])
        if headerText.lowercased().contains("transfer-encoding:") && headerText.lowercased().contains("chunked") {
            bodyData = Self.decodeChunkedBytes(bodyData)
        }
        let text = String(data: bodyData, encoding: .utf8) ?? String(data: bodyData, encoding: .isoLatin1) ?? ""
        let statusParts = (headerText.components(separatedBy: "\r\n").first ?? "").split(separator: " ", maxSplits: 2)
        guard statusParts.count >= 2, statusParts[0].hasPrefix("HTTP/"), let status = Int(statusParts[1]) else {
            throw unreachable("malformed HTTP status line")
        }
        if !(200...299).contains(status) {
            let code = Self.xmlTag("errorCode", in: text).flatMap { Int($0) }
            let desc = Self.xmlTag("errorDescription", in: text).map { LanText.sanitize($0, maxLength: 200) }
            throw SonosSOAPError(action: what, httpStatus: status, upnpErrorCode: code,
                                 upnpErrorDescription: (desc?.isEmpty ?? true) ? nil : desc, detail: "")
        }
        return text
    }

    /// True once `data` holds the headers plus Content-Length body bytes, or the last chunk of a
    /// chunked body, so a speaker that keeps the connection open does not run into the timeout.
    private static func responseComplete(_ data: Data) -> Bool {
        guard let sepRange = data.range(of: Data([0x0D, 0x0A, 0x0D, 0x0A])) else { return false }
        let headerText = (String(data: data[..<sepRange.lowerBound], encoding: .ascii) ?? "").lowercased()
        let bodyCount = data.endIndex - sepRange.upperBound
        for line in headerText.components(separatedBy: "\r\n") {
            if line.hasPrefix("content-length:"),
               let length = Int(line.dropFirst("content-length:".count).trimmingCharacters(in: .whitespaces)) {
                return bodyCount >= length
            }
            if line.hasPrefix("transfer-encoding:") && line.contains("chunked") {
                return bodyCount >= 5 && data.suffix(5) == Data([0x30, 0x0D, 0x0A, 0x0D, 0x0A])
                    && (bodyCount == 5 || data[data.endIndex - 6] == 0x0A)
            }
        }
        return false
    }

    private static func decodeChunkedBytes(_ data: Data) -> Data {
        let crlf = Data([0x0D, 0x0A])
        var out = Data(capacity: data.count)
        var pos = data.startIndex
        while pos < data.endIndex {
            guard let lineRange = data.range(of: crlf, options: [], in: pos..<data.endIndex) else { break }
            var sizeStr = (String(data: data[pos..<lineRange.lowerBound], encoding: .ascii) ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            if let semi = sizeStr.firstIndex(of: ";") {
                sizeStr = String(sizeStr[..<semi]).trimmingCharacters(in: .whitespaces)
            }
            guard let chunkLen = Int(sizeStr, radix: 16) else { return data }
            if chunkLen == 0 { break }
            let chunkStart = lineRange.upperBound
            let avail = min(chunkLen, max(0, data.endIndex - chunkStart))
            if avail > 0 {
                out.append(data[chunkStart..<(chunkStart + avail)])
            }
            pos = chunkStart + avail
            if pos + 2 <= data.endIndex && data[pos] == 0x0D && data[pos + 1] == 0x0A {
                pos += 2
            }
        }
        return out.isEmpty ? data : out
    }

    @discardableResult
    func soap(path: String, service: String, action: String, body: String = "") throws -> String {
        let xml = """
        <?xml version="1.0" encoding="utf-8"?>
        <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/" s:encodingStyle="http://schemas.xmlsoap.org/soap/encoding/">
          <s:Body>
            <u:\(action) xmlns:u="urn:schemas-upnp-org:service:\(service):1">\(body)</u:\(action)>
          </s:Body>
        </s:Envelope>
        """
        return try sendHTTP(
            method: "POST",
            path: path,
            headers: [
                ("Content-Type", "text/xml; charset=\"utf-8\""),
                ("SOAPACTION", "\"urn:schemas-upnp-org:service:\(service):1#\(action)\""),
            ],
            body: Data(xml.utf8),
            action: action
        )
    }

    func get(path: String) throws -> String {
        try sendHTTP(method: "GET", path: path, headers: [], body: nil)
    }

    /// Escapes a value for a SOAP or DIDL body. Every value interpolated into a SOAP body goes
    /// through this, including the speaker's RINCON, which comes from the LAN or config.json.
    static func xmlEscape(_ s: String) -> String {
        s.replacingOccurrences(of: "&", with: "&amp;")
         .replacingOccurrences(of: "<", with: "&lt;")
         .replacingOccurrences(of: ">", with: "&gt;")
         .replacingOccurrences(of: "\"", with: "&quot;")
         .replacingOccurrences(of: "'", with: "&apos;")
    }

    /// The optical (TV) input URI of the speaker `rincon`, already XML-escaped for a SOAP body.
    static func opticalURI(_ rincon: String) -> String {
        xmlEscape("x-sonos-htastream:\(rincon):spdif")
    }

    /// The shared "online" test: /status/zp answered with a Sonos status document. Any other
    /// answer on :1400 (another device, an error page) is not a speaker. Same rule as BeamWin,
    /// BeamPixel and the MCP server (docs/ARCHITECTURE.md, shared predicates).
    static func isZonePlayerStatus(_ zp: String?) -> Bool {
        guard let zp = zp else { return false }
        return zp.range(of: "<ZPSupportInfo", options: .caseInsensitive) != nil
    }

    static func xmlTag(_ tag: String, in xml: String) -> String? {
        guard let s = xml.range(of: "<\(tag)>"),
              let e = xml.range(of: "</\(tag)>", range: s.upperBound..<xml.endIndex) else {
            return nil
        }
        return String(xml[s.upperBound..<e.lowerBound]).trimmingCharacters(in: .whitespacesAndNewlines)
    }

    static func decodeHTAudioIn(_ code: Int) -> String {
        switch code {
        case 0: return "No Signal"
        case 2: return "Stereo PCM 2.0"
        case 7: return "Dolby 2.0"
        case 18: return "Dolby 5.1"
        case 21: return "Other Source"
        case 22: return "Silence"
        case 33554434: return "Stereo PCM 2.0"
        case 33554450: return "Dolby 5.1"
        case 33554454: return "Silence"
        case 50331650: return "LPCM 5.1"
        case 50331654: return "LPCM 7.1"
        case 83886098, 117440530, 150994962: return "Dolby Atmos"
        default: return "Code \(code)"
        }
    }
}

// MARK: - Built-in Local Lossless HTTP Stream Server (Port 18420 — works over Ethernet & Wi-Fi)

final class LocalLosslessStreamServer: @unchecked Sendable {
    let port: UInt16
    private var listenFD: Int32 = -1
    private var running = false
    private let lock = NSLock()
    // Media published for the speaker. Keys are 128-bit random, entries are bound to the
    // speaker they were registered for, and expire (see registerFile / registerData).
    private struct MediaEntry {
        var url: URL?
        var data: Data?
        var mime: String
        var peerIP: String
        var seq: Int
        var ttl: TimeInterval
        var expires: Date
    }
    private static let maxFileEntries = 4
    private static let maxDataEntries = 8
    private static let fileTTL: TimeInterval = 4 * 3600
    private static let dataTTL: TimeInterval = 600
    private var media: [String: MediaEntry] = [:]
    private var mediaSeq: Int = 0
    var statusProvider: (() -> Data)?
    var beamLinkHandler: ((String, String) -> (Int, Data))?
    var pixelAudioHandler: ((String, String) -> (Int, Data))?
    var pixelControlAuthorizer: ((String, String?) -> Bool)?
    var agentControlAuthorizer: ((String, String?) -> Bool)?
    var agentHttpHandler: ((String, String, Data) -> (Int, String, Data, [String: String]))?
    var sseInitialStatusProvider: (() -> String)?
    // SSE subscribers are owned by sseQueue (serial): every write to them (events and pings) and
    // every change to this state happens there, so frames never interleave and a socket is closed
    // exactly once, by its read source's cancel handler. No thread is held per subscriber: a read
    // source notices the disconnect and one timer pings all of them.
    private let sseQueue = DispatchQueue(label: "beam.http.sse", qos: .utility)
    private var sseClients: [Int32] = []
    private var sseReadSources: [Int32: DispatchSourceRead] = [:]
    private var ssePingTimer: DispatchSourceTimer?
    private static let maxSseClients = 16
    private static let ssePingSeconds = 20
    /// Called (on a background queue) whenever `bindError` changes.
    var onBindErrorChanged: ((String?) -> Void)?
    private var bindErrorValue: String?
    /// Why the listener is not running on `port` (for example another program holds it), or nil while it
    /// is listening. Every client uses the fixed port, so the server never moves; it keeps retrying.
    var bindError: String? {
        lock.lock()
        defer { lock.unlock() }
        return bindErrorValue
    }

    private static let bindRetrySeconds = 5
    // Deadlines per connection: the whole request must arrive within requestReadSeconds, and each send
    // must make progress within its timeout, so idle, slow-drip or half-open clients are dropped.
    private static let requestReadSeconds: TimeInterval = 15
    private static let sendTimeoutSeconds = 15
    private static let mediaSendTimeoutSeconds = 600 // a paused speaker stops reading for a while
    private static let sseSendTimeoutSeconds = 5
    // Size and concurrency caps against unauthenticated LAN clients. Each connection is served by a
    // blocking thread, so the caps also keep slow clients from pinning the shared GCD thread pool.
    // Loopback is exempt from the per-IP cap (local tools) but counts toward the global one. SSE subscribers
    // leave these counts once handed to the SSE queue and are capped separately (maxSseClients).
    // The last loopbackReservedConnections slots are for loopback only, so a few LAN hosts holding slow
    // connections cannot lock out local clients.
    private static let maxHeaderBytes = 16_384
    private static let maxBodyBytes = 262_144
    private static let maxConnections = 48
    private static let loopbackReservedConnections = 12
    private static let maxConnectionsPerIP = 16
    private let connLock = NSLock()
    private var activeConnections = 0
    private var connectionsPerIP: [String: Int] = [:]
    private let clientQueue = DispatchQueue(label: "beam.http.clients", qos: .userInitiated, attributes: .concurrent)

    init(port: UInt16 = 18420) {
        self.port = port
    }

    static func localIP(forPeer peerIP: String) -> String {
        var ifaddr: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&ifaddr) == 0, let first = ifaddr else { return "127.0.0.1" }
        defer { freeifaddrs(ifaddr) }

        var fallbackIP: String?
        var prefix2Match: String?
        let peerParts = peerIP.split(separator: ".")
        var ptr: UnsafeMutablePointer<ifaddrs>? = first
        while let cur = ptr {
            let sa = cur.pointee.ifa_addr
            if sa != nil && sa!.pointee.sa_family == UInt8(AF_INET) {
                let name = String(cString: cur.pointee.ifa_name)
                if name.hasPrefix("en") {
                    var host = [CChar](repeating: 0, count: Int(NI_MAXHOST))
                    if getnameinfo(sa, socklen_t(sa!.pointee.sa_len), &host, socklen_t(host.count), nil, 0, NI_NUMERICHOST) == 0 {
                        let ip = String(cString: host)
                        if !ip.hasPrefix("169.254.") {
                            let ipParts = ip.split(separator: ".")
                            if peerParts.count == 4 && ipParts.prefix(3) == peerParts.prefix(3) {
                                return ip
                            }
                            if peerParts.count >= 2 && ipParts.prefix(2) == peerParts.prefix(2) {
                                prefix2Match = ip
                            }
                            if name == "en0" { fallbackIP = ip }
                            else if fallbackIP == nil { fallbackIP = ip }
                        }
                    }
                }
            }
            ptr = cur.pointee.ifa_next
        }
        return prefix2Match ?? fallbackIP ?? "127.0.0.1"
    }

    func start() {
        lock.lock()
        if running { lock.unlock(); return }
        running = true
        lock.unlock()

        // Control routes require the per-install local secret even from loopback (see BeamHTTPGuard).
        BeamHTTPGuard.ensureLocalToken()

        // The accept loop blocks for the life of the app: a dedicated thread, not a GCD worker.
        let acceptThread = Thread { [weak self] in
            self?.serveLoop()
        }
        acceptThread.name = "beam.http.accept"
        acceptThread.qualityOfService = .utility
        acceptThread.start()
    }

    /// MIME type for the audio extensions the push feature accepts, or nil.
    static func audioMime(forExtension ext: String) -> String? {
        switch ext.lowercased() {
        case "flac": return "audio/flac"
        case "wav": return "audio/wav"
        case "aif", "aiff": return "audio/aiff"
        case "m4a", "alac", "aac": return "audio/mp4"
        case "mp3": return "audio/mpeg"
        case "ogg": return "audio/ogg"
        default: return nil
        }
    }

    /// Publishes a local audio file for the speaker at `peerIP` and returns its URL, or nil when the
    /// file is missing or is not one of the supported audio types. The URL carries a random 128-bit
    /// key, is answered only for that speaker and loopback, and stops working after `fileTTL`
    /// without requests or after `revokeAllMedia()`.
    func registerFile(url: URL, peerIP: String) -> String? {
        let ext = url.pathExtension.lowercased()
        guard let mime = Self.audioMime(forExtension: ext) else { return nil }
        var isDir: ObjCBool = false
        guard FileManager.default.fileExists(atPath: url.path, isDirectory: &isDir), !isDir.boolValue else { return nil }
        let hostIP = Self.localIP(forPeer: peerIP)
        let key = addMedia(url: url.standardizedFileURL, data: nil, mime: mime, ttl: Self.fileTTL, peerIP: peerIP, ext: ext)
        return "http://\(hostIP):\(port)/\(key)"
    }

    /// Publishes in-memory audio (chime, TTS) for the speaker at `peerIP`.
    func registerData(_ data: Data, peerIP: String, ext: String = "wav", mime: String = "audio/wav") -> String {
        let hostIP = Self.localIP(forPeer: peerIP)
        let key = addMedia(url: nil, data: data, mime: mime, ttl: Self.dataTTL, peerIP: peerIP, ext: ext)
        return "http://\(hostIP):\(port)/\(key)"
    }

    /// Stops serving everything registered so far (playback finished or was stopped).
    func revokeAllMedia() {
        lock.lock()
        media.removeAll()
        lock.unlock()
    }

    private func addMedia(url: URL?, data: Data?, mime: String, ttl: TimeInterval, peerIP: String, ext: String) -> String {
        // SystemRandomNumberGenerator is cryptographically secure on Apple platforms.
        var rng = SystemRandomNumberGenerator()
        var token = ""
        for _ in 0..<16 {
            token += String(format: "%02x", Int(UInt8.random(in: UInt8.min...UInt8.max, using: &rng)))
        }
        let safeExt = String(ext.lowercased().filter { $0.isASCII && ($0.isLetter || $0.isNumber) }.prefix(8))
        let key = "media/\(token).\(safeExt.isEmpty ? "wav" : safeExt)"
        let now = Date()
        lock.lock()
        mediaSeq += 1
        media[key] = MediaEntry(url: url, data: data, mime: mime,
                                peerIP: peerIP.trimmingCharacters(in: .whitespacesAndNewlines),
                                seq: mediaSeq, ttl: ttl, expires: now.addingTimeInterval(ttl))
        for (k, e) in media where e.expires <= now { media.removeValue(forKey: k) }
        for wantFile in [true, false] {
            let cap = wantFile ? Self.maxFileEntries : Self.maxDataEntries
            let newestFirst = media.filter { ($0.value.url != nil) == wantFile }
                .sorted { $0.value.seq > $1.value.seq }
                .map { $0.key }
            for old in newestFirst.dropFirst(cap) { media.removeValue(forKey: old) }
        }
        lock.unlock()
        return key
    }

    /// Looks up a media key for a request from `remoteIP`. Returns nil (served as 404) for unknown or
    /// expired keys and for any client other than loopback or the speaker the entry was registered
    /// for. A successful lookup extends the entry's lifetime, so long playback keeps working.
    private func lookupMedia(_ key: String, remoteIP: String, isLoopback: Bool) -> MediaEntry? {
        let now = Date()
        lock.lock()
        defer { lock.unlock() }
        guard var entry = media[key] else { return nil }
        if entry.expires <= now {
            media.removeValue(forKey: key)
            return nil
        }
        guard isLoopback || (!entry.peerIP.isEmpty && remoteIP == entry.peerIP) else { return nil }
        entry.expires = now.addingTimeInterval(entry.ttl)
        media[key] = entry
        return entry
    }

    private func setBindError(_ error: String?) {
        lock.lock()
        let changed = bindErrorValue != error
        bindErrorValue = error
        let callback = onBindErrorChanged
        lock.unlock()
        guard changed else { return }
        if let error = error { NSLog("LocalLosslessStreamServer: %@", error) }
        callback?(error)
    }

    /// Binds and listens on `port`, or records why it could not and returns nil.
    private func bindListener() -> Int32? {
        let fd = Darwin.socket(AF_INET, SOCK_STREAM, 0)
        guard fd >= 0 else {
            setBindError("Could not create the :\(port) listener socket (errno \(errno)), so MCP, REST, phone control and media push are off. Beam keeps retrying.")
            return nil
        }

        // SO_REUSEADDR only lets a restart bind while old connections sit in TIME_WAIT. No SO_REUSEPORT:
        // it would let another process co-bind the port and split or capture requests, tokens and media.
        var yes: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &yes, socklen_t(MemoryLayout<Int32>.size))

        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = port.bigEndian
        addr.sin_addr.s_addr = INADDR_ANY

        let bres = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        let listening = bres == 0 && Darwin.listen(fd, 16) == 0
        let err = errno
        guard listening else {
            Darwin.close(fd)
            if err == EADDRINUSE {
                setBindError("Port \(port) is in use by another program, so MCP, REST, phone control and media push are off. Find it with: lsof -nP -iTCP:\(port) -sTCP:LISTEN. Beam keeps retrying.")
            } else {
                setBindError("Could not listen on port \(port) (\(String(cString: strerror(err)))), so MCP, REST, phone control and media push are off. Beam keeps retrying.")
            }
            return nil
        }
        setBindError(nil)
        return fd
    }

    private static func setSendTimeout(_ fd: Int32, seconds: Int) {
        var tv = timeval(tv_sec: seconds, tv_usec: 0)
        setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
    }

    private func serveLoop() {
        // Port taken (or still in TIME_WAIT after a restart): keep retrying, and say so meanwhile.
        var bound: Int32? = nil
        while running {
            bound = bindListener()
            if bound != nil { break }
            for _ in 0..<Self.bindRetrySeconds {
                if !running { return }
                usleep(1_000_000)
            }
        }
        guard let fd = bound else { return }
        listenFD = fd

        var acceptFailures = 0
        while running {
            var cli = sockaddr_in()
            var cliLen = socklen_t(MemoryLayout<sockaddr_in>.size)
            let cfd = withUnsafeMutablePointer(to: &cli) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    Darwin.accept(fd, $0, &cliLen)
                }
            }
            if cfd < 0 {
                let err = errno
                if err == EINTR || err == ECONNABORTED { continue }
                // Persistent errors (EMFILE, ENFILE, ENOBUFS): back off instead of spinning a core.
                acceptFailures += 1
                usleep(useconds_t(min(2_000_000, 50_000 * acceptFailures)))
                continue
            }
            acceptFailures = 0
            var addrCopy = cli.sin_addr
            var ipBuf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
            let remoteIP = inet_ntop(AF_INET, &addrCopy, &ipBuf, socklen_t(INET_ADDRSTRLEN)).map { String(cString: $0) } ?? ""
            let isLoopback = (remoteIP == "127.0.0.1")
            guard admit(remoteIP, isLoopback: isLoopback) else {
                // Over the cap: drop the connection at once instead of queueing work for it.
                Darwin.close(cfd)
                continue
            }
            clientQueue.async { [weak self] in
                guard let self = self else { Darwin.close(cfd); return }
                defer { self.releaseAdmission(remoteIP) }
                self.handleClient(cfd, remoteIP: remoteIP, isLoopback: isLoopback)
            }
        }
    }

    private func admit(_ ip: String, isLoopback: Bool) -> Bool {
        connLock.lock()
        defer { connLock.unlock() }
        let perIP = connectionsPerIP[ip, default: 0]
        let limit = isLoopback ? Self.maxConnections : Self.maxConnections - Self.loopbackReservedConnections
        guard activeConnections < limit, isLoopback || perIP < Self.maxConnectionsPerIP else { return false }
        activeConnections += 1
        connectionsPerIP[ip] = perIP + 1
        return true
    }

    private func releaseAdmission(_ ip: String) {
        connLock.lock()
        activeConnections -= 1
        let left = connectionsPerIP[ip, default: 1] - 1
        if left <= 0 { connectionsPerIP.removeValue(forKey: ip) } else { connectionsPerIP[ip] = left }
        connLock.unlock()
    }

    private func sendAll(_ fd: Int32, _ data: Data) -> Bool {
        data.withUnsafeBytes { raw in
            guard let base = raw.baseAddress else { return false }
            var sent = 0
            while sent < data.count {
                let n = Darwin.send(fd, base.advanced(by: sent), data.count - sent, 0)
                if n <= 0 { return false }
                sent += n
            }
            return true
        }
    }

    private func sendJSON(_ fd: Int32, status: String, body: Data, method: String) {
        let hdr = "HTTP/1.1 \(status)\r\nContent-Type: application/json\r\nCache-Control: no-store\r\nContent-Length: \(body.count)\r\nConnection: close\r\n\r\n"
        _ = sendAll(fd, Data(hdr.utf8))
        if method != "HEAD" { _ = sendAll(fd, body) }
    }

    private static let localTokenRequiredJSON =
        "{\"ok\":false,\"error\":\"local_token_required\",\"hint\":\"Send Authorization: Bearer <contents of local-token next to config.json, e.g. ~/.config/sonos-beam/local-token>. The sonos-beam CLI and mcp/sonos_beam_mcp.py read it automatically.\"}"

    private static let lanTokenRefusedJSON =
        "{\"ok\":false,\"error\":\"token_refused_on_lan\",\"hint\":\"Tokens travel in cleartext over plain-LAN HTTP, so they are accepted only from loopback and Tailscale (100.64.0.0/10). Connect over Tailscale, or set allow_lan_tokens: true in config.json to accept them on the LAN anyway.\"}"

    /// Sends one event to every SSE subscriber. Safe from any thread; the writes run on sseQueue.
    func broadcastSseEvent(_ eventName: String, jsonData: String) {
        let singleLine = jsonData.replacingOccurrences(of: "\r", with: "").replacingOccurrences(of: "\n", with: " ")
        let payload = Data("event: \(eventName)\ndata: \(singleLine)\n\n".utf8)
        sseQueue.async { [weak self] in
            self?.sendToSseClients(payload)
        }
    }

    /// sseQueue only. A subscriber that cannot take the bytes within sseSendTimeoutSeconds is dropped.
    private func sendToSseClients(_ payload: Data) {
        for fd in sseClients where !sendAll(fd, payload) {
            dropSseClient(fd)
        }
    }

    /// sseQueue only. Forgets `fd`; cancelling its read source closes the socket. Only a registered
    /// subscriber is closed, so a repeated drop never closes a descriptor that has reused the number.
    private func dropSseClient(_ fd: Int32) {
        guard let source = sseReadSources.removeValue(forKey: fd) else { return }
        sseClients.removeAll { $0 == fd }
        source.cancel()
    }

    /// Takes over `fd` as an SSE subscriber. Returns true when the stream now owns the socket (it is
    /// closed when the subscriber goes away), false when the caller still owns it and must close it.
    private func handleSseClient(_ fd: Int32) -> Bool {
        // Events go to every client from one queue: a stalled client must fail fast.
        Self.setSendTimeout(fd, seconds: Self.sseSendTimeoutSeconds)
        let tooMany = sseQueue.sync { sseClients.count >= Self.maxSseClients }
        if tooMany {
            sendJSON(fd, status: "503 Service Unavailable", body: Data("{\"ok\":false,\"error\":\"too_many_sse_clients\"}".utf8), method: "GET")
            return false
        }

        // Not registered yet, so nothing else writes to fd while the header and first status go out.
        let hdr = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream; charset=utf-8\r\nCache-Control: no-cache, no-transform\r\nConnection: keep-alive\r\nX-Accel-Buffering: no\r\n\r\n"
        guard sendAll(fd, Data(hdr.utf8)) else { return false }
        if let initial = sseInitialStatusProvider?() {
            let line = initial.replacingOccurrences(of: "\r", with: "").replacingOccurrences(of: "\n", with: " ")
            guard sendAll(fd, Data("event: status\ndata: \(line)\n\n".utf8)) else { return false }
        }

        return sseQueue.sync { () -> Bool in
            // Re-checked here: other subscribers may have registered while this one was set up.
            guard running, sseClients.count < Self.maxSseClients else { return false }
            sseClients.append(fd)
            let source = DispatchSource.makeReadSource(fileDescriptor: fd, queue: sseQueue)
            source.setEventHandler { [weak self] in
                // Subscribers send nothing after the request, so readable means EOF or an error;
                // anything else they send is drained and ignored.
                var scratch = [UInt8](repeating: 0, count: 512)
                let n = Darwin.recv(fd, &scratch, scratch.count, MSG_DONTWAIT)
                if n == 0 || (n < 0 && errno != EAGAIN && errno != EWOULDBLOCK && errno != EINTR) {
                    self?.dropSseClient(fd)
                }
            }
            source.setCancelHandler { Darwin.close(fd) }
            sseReadSources[fd] = source
            source.resume()
            startSsePingTimerIfNeeded()
            return true
        }
    }

    /// sseQueue only. One timer keeps every SSE connection alive through proxies and idle timeouts.
    private func startSsePingTimerIfNeeded() {
        guard ssePingTimer == nil else { return }
        let ping = Data(": ping\n\n".utf8)
        let timer = DispatchSource.makeTimerSource(queue: sseQueue)
        timer.schedule(deadline: .now() + .seconds(Self.ssePingSeconds), repeating: .seconds(Self.ssePingSeconds))
        timer.setEventHandler { [weak self] in
            self?.sendToSseClients(ping)
        }
        ssePingTimer = timer
        timer.resume()
    }

    private func handleClient(_ fd: Int32, remoteIP: String, isLoopback: Bool) {
        // An SSE subscription takes the socket over (handleSseClient); everything else closes it here.
        var handedOff = false
        defer { if !handedOff { Darwin.close(fd) } }
        var noSigPipe: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &noSigPipe, socklen_t(MemoryLayout<Int32>.size))
        var tv = timeval(tv_sec: 5, tv_usec: 0)
        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
        Self.setSendTimeout(fd, seconds: Self.sendTimeoutSeconds)
        let readDeadline = Date().addingTimeInterval(Self.requestReadSeconds)

        // Read HTTP headers (at most maxHeaderBytes) + the full Content-Length body (at most maxBodyBytes)
        let maxRequestBytes = Self.maxHeaderBytes + 4 + Self.maxBodyBytes
        let sep = Data([0x0D, 0x0A, 0x0D, 0x0A])
        var rawReq = Data()
        var chunk = [UInt8](repeating: 0, count: 8192)
        var headerEndOffset: Int? = nil
        var contentLength = 0

        while rawReq.count < maxRequestBytes {
            // SO_RCVTIMEO bounds each recv(); this bounds the whole request against slow-drip clients.
            if Date() > readDeadline { return }
            let n = Darwin.recv(fd, &chunk, chunk.count, 0)
            if n <= 0 { break }
            rawReq.append(contentsOf: chunk[0..<n])
            if headerEndOffset == nil {
                guard let range = rawReq.range(of: sep) else {
                    if rawReq.count > Self.maxHeaderBytes {
                        sendJSON(fd, status: "431 Request Header Fields Too Large", body: Data("{\"ok\":false,\"error\":\"headers_too_large\"}".utf8), method: "GET")
                        return
                    }
                    continue
                }
                if range.lowerBound > Self.maxHeaderBytes {
                    sendJSON(fd, status: "431 Request Header Fields Too Large", body: Data("{\"ok\":false,\"error\":\"headers_too_large\"}".utf8), method: "GET")
                    return
                }
                headerEndOffset = range.lowerBound
                if let hdrStr = String(data: rawReq[0..<range.lowerBound], encoding: .utf8) {
                    for ln in hdrStr.components(separatedBy: "\r\n").dropFirst() {
                        guard ln.lowercased().hasPrefix("content-length:") else { continue }
                        let rawCL = ln.dropFirst("content-length:".count).trimmingCharacters(in: .whitespaces)
                        guard let cl = Int(rawCL), cl >= 0 else {
                            sendJSON(fd, status: "400 Bad Request", body: Data("{\"ok\":false,\"error\":\"bad_content_length\"}".utf8), method: "GET")
                            return
                        }
                        guard cl <= Self.maxBodyBytes else {
                            sendJSON(fd, status: "413 Content Too Large", body: Data("{\"ok\":false,\"error\":\"body_too_large\"}".utf8), method: "GET")
                            return
                        }
                        contentLength = cl
                        break
                    }
                }
            }
            if let hEnd = headerEndOffset, rawReq.count >= hEnd + 4 + contentLength {
                break
            }
        }

        guard let hEnd = headerEndOffset,
              let headerStr = String(data: rawReq[0..<hEnd], encoding: .utf8) else { return }
        let bodyStart = hEnd + 4
        let bodyEnd = min(rawReq.count, bodyStart + contentLength)
        let reqBody = (contentLength > 0 && bodyEnd > bodyStart) ? rawReq.subdata(in: bodyStart..<bodyEnd) : Data()

        let lines = headerStr.components(separatedBy: "\r\n")
        guard let first = lines.first else { return }
        let parts = first.split(separator: " ")
        guard parts.count >= 2 else { return }
        let method = String(parts[0]).uppercased()
        let rawPath = String(parts[1])
        let key = rawPath.trimmingCharacters(in: CharacterSet(charactersIn: "/")).components(separatedBy: "?").first ?? ""
        let routeKey = key.lowercased()

        // Parse security headers (CSRF Origin check + optional X-Beam-Token / Authorization Bearer)
        var hasOrigin = false
        var hostHeader: String? = nil
        var fetchSite: String? = nil
        // Tokens are accepted in headers only (never ?token=, which leaks into logs and history), and
        // each header carries one kind: X-Beam-Token the phone's pixel_control_token, Authorization:
        // Bearer the local secret or agent_remote_token.
        var authToken: String? = nil
        var bearerToken: String? = nil
        var challenge: String? = nil
        for line in lines.dropFirst() {
            if line.isEmpty { break }
            let low = line.lowercased()
            if low.hasPrefix("x-beam-challenge:") {
                challenge = line.dropFirst("x-beam-challenge:".count).trimmingCharacters(in: .whitespaces)
            } else if low.hasPrefix("origin:") {
                hasOrigin = true
            } else if low.hasPrefix("host:") {
                hostHeader = line.dropFirst("host:".count).trimmingCharacters(in: .whitespaces)
            } else if low.hasPrefix("sec-fetch-site:") {
                fetchSite = line.dropFirst("sec-fetch-site:".count).trimmingCharacters(in: .whitespaces)
            } else if low.hasPrefix("x-beam-token:") {
                let val = line.dropFirst("x-beam-token:".count).trimmingCharacters(in: .whitespaces)
                if !val.isEmpty { authToken = val }
            } else if low.hasPrefix("authorization:") {
                let val = line.dropFirst("authorization:".count).trimmingCharacters(in: .whitespaces)
                if val.lowercased().hasPrefix("bearer ") {
                    let b = String(val.dropFirst(7)).trimmingCharacters(in: .whitespaces)
                    if !b.isEmpty { bearerToken = b }
                }
            }
        }

        // DNS-rebinding and cross-site defence for every route, media included: the Host must name
        // this machine and a browser must not mark the request as coming from another site.
        if !BeamHTTPGuard.isAllowedHost(hostHeader) {
            sendJSON(fd, status: "403 Forbidden", body: Data("{\"ok\":false,\"error\":\"host_not_allowed\"}".utf8), method: method)
            return
        }
        if BeamHTTPGuard.isCrossSiteBrowserRequest(fetchSite) {
            sendJSON(fd, status: "403 Forbidden", body: Data("{\"ok\":false,\"error\":\"cross_site_forbidden\"}".utf8), method: method)
            return
        }

        // Server proof for local clients (see BeamHTTPGuard.computeServerProof). Answered only on a
        // loopback-to-loopback connection, so a socket on a LAN address cannot be used to relay it.
        if routeKey == BeamHTTPGuard.serverProofRoute {
            var local = sockaddr_in()
            var localLen = socklen_t(MemoryLayout<sockaddr_in>.size)
            let gotLocal = withUnsafeMutablePointer(to: &local) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { getsockname(fd, $0, &localLen) }
            } == 0
            let localIsLoopback = gotLocal && UInt32(bigEndian: local.sin_addr.s_addr) >> 24 == 127
            let allowed = isLoopback && localIsLoopback && !hasOrigin && (method == "GET" || method == "HEAD")
            if allowed, let proof = BeamHTTPGuard.computeServerProof(challenge) {
                sendJSON(fd, status: "200 OK", body: Data("{\"ok\":true,\"proof\":\"\(proof)\"}".utf8), method: method)
            } else if allowed {
                sendJSON(fd, status: "400 Bad Request", body: Data("{\"ok\":false,\"error\":\"bad_challenge\"}".utf8), method: method)
            } else {
                sendJSON(fd, status: "403 Forbidden", body: Data("{\"ok\":false,\"error\":\"loopback_only\"}".utf8), method: method)
            }
            return
        }

        // Loopback is not trusted on its own: other local users, tools and container port proxies arrive
        // from 127.0.0.1 too. Local callers prove themselves with the per-install secret from
        // ~/.config/sonos-beam/local-token (Authorization: Bearer <secret>).
        let localAuthorized = isLoopback && BeamHTTPGuard.matchesLocalToken(bearerToken)
        let localTokenRequired = Data(Self.localTokenRequiredJSON.utf8)

        // Plain HTTP on the LAN exposes tokens to any on-path observer: by default they count only from
        // loopback and Tailscale (allow_lan_tokens: true restores LAN use).
        let remoteTokensAllowed = isLoopback || BeamHTTPGuard.isTailscaleAddress(remoteIP)
            || ((MacAudioHelper.loadConfig()["allow_lan_tokens"] as? Bool) ?? false)
        let pixelToken = remoteTokensAllowed ? authToken : nil
        let agentToken = remoteTokensAllowed ? bearerToken : nil
        let lanTokenRefused = !remoteTokensAllowed && (authToken != nil || bearerToken != nil)
        let remoteDenied = lanTokenRefused ? Data(Self.lanTokenRefusedJSON.utf8) : nil

        // Embedded AI Agent & MCP routes: /mcp, /api/v1/*, /openapi.json, /.well-known/agent.json
        let isAgentRoute = (routeKey == "mcp" || routeKey == "openapi.json" || routeKey == ".well-known/agent.json" || routeKey.hasPrefix("api/v1/"))
        if isAgentRoute, let handler = agentHttpHandler {
            if hasOrigin {
                sendJSON(fd, status: "403 Forbidden", body: Data("{\"ok\":false,\"error\":\"browser_origin_forbidden\"}".utf8), method: method)
                return
            }
            // The static discovery documents stay readable from loopback without the secret.
            let isDiscoveryDoc = (routeKey == "openapi.json" || routeKey == ".well-known/agent.json")
            let authorized = localAuthorized || (isLoopback && isDiscoveryDoc)
                || (agentControlAuthorizer?(remoteIP, agentToken) ?? false)
            guard authorized else {
                if isLoopback {
                    sendJSON(fd, status: "401 Unauthorized", body: localTokenRequired, method: method)
                } else {
                    sendJSON(fd, status: "403 Forbidden", body: remoteDenied ?? Data("{\"ok\":false,\"error\":\"loopback_or_token_required\"}".utf8), method: method)
                }
                return
            }
            if routeKey == "api/v1/events" && method == "GET" {
                guard BeamAgentServer.isAgentMcpEnabled() else {
                    sendJSON(fd, status: "503 Service Unavailable", body: Data("{\"ok\":false,\"error\":\"agent_mcp_disabled\"}".utf8), method: method)
                    return
                }
                handedOff = handleSseClient(fd)
                return
            }
            let (code, ctype, respBody, extra) = handler(method, routeKey, reqBody)
            let statusText: String
            switch code {
            case 200: statusText = "200 OK"
            case 202: statusText = "202 Accepted"
            case 204: statusText = "204 No Content"
            case 400: statusText = "400 Bad Request"
            case 403: statusText = "403 Forbidden"
            case 404: statusText = "404 Not Found"
            case 405: statusText = "405 Method Not Allowed"
            case 503: statusText = "503 Service Unavailable"
            default: statusText = "500 Internal Server Error"
            }
            var hdr = "HTTP/1.1 \(statusText)\r\n"
            if !ctype.isEmpty { hdr += "Content-Type: \(ctype)\r\n" }
            hdr += "Cache-Control: no-store\r\n"
            for (hk, hv) in extra { hdr += "\(hk): \(hv)\r\n" }
            hdr += "Content-Length: \(respBody.count)\r\nConnection: close\r\n\r\n"
            _ = sendAll(fd, Data(hdr.utf8))
            if method != "HEAD" && !respBody.isEmpty { _ = sendAll(fd, respBody) }
            return
        }

        if routeKey == "beamlink", let provider = statusProvider {
            // Telemetry (peer names, peer and phone IPs, playback activity): only for loopback with the
            // local secret, the allowlisted phone (same check as /pixel-audio) or an agent token holder.
            if hasOrigin {
                sendJSON(fd, status: "403 Forbidden", body: Data("{\"ok\":false,\"error\":\"browser_origin_forbidden\"}".utf8), method: method)
                return
            }
            // Agent tokens lose this route too while the agent kill switch is off.
            let authorized = localAuthorized
                || (pixelControlAuthorizer?(remoteIP, pixelToken) ?? false)
                || (BeamAgentServer.isAgentMcpEnabled() && (agentControlAuthorizer?(remoteIP, agentToken) ?? false))
            guard authorized else {
                if isLoopback {
                    sendJSON(fd, status: "401 Unauthorized", body: localTokenRequired, method: method)
                } else {
                    sendJSON(fd, status: "403 Forbidden", body: remoteDenied ?? Data("{\"ok\":false,\"error\":\"unauthorized\"}".utf8), method: method)
                }
                return
            }
            let body = provider()
            sendJSON(fd, status: "200 OK", body: body, method: method)
            return
        }

        if routeKey.hasPrefix("beamlink/") {
            if hasOrigin {
                sendJSON(fd, status: "403 Forbidden", body: Data("{\"ok\":false,\"error\":\"browser_origin_forbidden\"}".utf8), method: method)
                return
            }
            // Role control: loopback callers holding the local secret only. Agent and phone tokens never
            // reach these routes.
            guard localAuthorized else {
                if isLoopback {
                    sendJSON(fd, status: "401 Unauthorized", body: localTokenRequired, method: method)
                } else {
                    sendJSON(fd, status: "403 Forbidden", body: Data("{\"ok\":false,\"error\":\"loopback_only\"}".utf8), method: method)
                }
                return
            }
            if let handler = beamLinkHandler {
                let (code, body) = handler(method, routeKey)
                let statusText = (code == 200) ? "200 OK" : (code == 405 ? "405 Method Not Allowed" : "400 Bad Request")
                sendJSON(fd, status: statusText, body: body, method: method)
                return
            }
        }

        if routeKey == "pixel-audio" || routeKey.hasPrefix("pixel-audio/") {
            if hasOrigin {
                sendJSON(fd, status: "403 Forbidden", body: Data("{\"ok\":false,\"error\":\"browser_origin_forbidden\"}".utf8), method: method)
                return
            }
            let authorized = localAuthorized || (pixelControlAuthorizer?(remoteIP, pixelToken) ?? false)
            guard authorized else {
                if isLoopback {
                    sendJSON(fd, status: "401 Unauthorized", body: localTokenRequired, method: method)
                } else {
                    sendJSON(fd, status: "403 Forbidden", body: remoteDenied ?? Data("{\"ok\":false,\"error\":\"unauthorized\"}".utf8), method: method)
                }
                return
            }
            if let handler = pixelAudioHandler {
                let (code, body) = handler(method, routeKey)
                let statusText = (code == 200) ? "200 OK" : (code == 405 ? "405 Method Not Allowed" : "400 Bad Request")
                sendJSON(fd, status: statusText, body: body, method: method)
                return
            }
        }

        // Range header (Sonos uses Range requests for FLAC/WAV/M4A seeking); resolved per item below.
        var rangeHeader: String? = nil
        for line in lines.dropFirst() where rangeHeader == nil {
            if line.lowercased().hasPrefix("range:") {
                rangeHeader = String(line.dropFirst(6))
            }
        }

        let mediaEntry = lookupMedia(key, remoteIP: remoteIP, isLoopback: isLoopback)
        if mediaEntry != nil {
            // Media sends may pause while the speaker's buffer is full, so they get a long timeout.
            Self.setSendTimeout(fd, seconds: Self.mediaSendTimeoutSeconds)
        }
        let fileEntry: (url: URL, mime: String)? = mediaEntry.flatMap { e in e.url.map { (url: $0, mime: e.mime) } }
        let memEntry: (data: Data, mime: String)? = mediaEntry.flatMap { e in e.data.map { (data: $0, mime: e.mime) } }

        if let mem = memEntry {
            let total = mem.data.count
            let range = Self.resolveByteRange(rangeHeader, total: total)
            if range == .unsatisfiable {
                _ = sendAll(fd, Data(Self.rangeNotSatisfiableHeader(total: total).utf8))
                return
            }
            var start = 0, end = total - 1, isRange = false
            if case let .partial(s, e) = range { start = s; end = e; isRange = true }
            let len = max(0, end - start + 1)
            let statusLine = isRange ? "HTTP/1.1 206 Partial Content" : "HTTP/1.1 200 OK"
            var hdr = "\(statusLine)\r\nContent-Type: \(mem.mime)\r\nAccept-Ranges: bytes\r\nContent-Length: \(len)\r\n"
            if isRange { hdr += "Content-Range: bytes \(start)-\(end)/\(total)\r\n" }
            hdr += "Connection: close\r\n\r\n"
            _ = sendAll(fd, Data(hdr.utf8))
            if method != "HEAD" && len > 0 {
                _ = sendAll(fd, mem.data.subdata(in: start..<(start + len)))
            }
            return
        }

        if let f = fileEntry, let fh = try? FileHandle(forReadingFrom: f.url) {
            defer { try? fh.close() }
            let attrs = try? FileManager.default.attributesOfItem(atPath: f.url.path)
            let total = (attrs?[.size] as? NSNumber)?.intValue ?? 0
            let range = Self.resolveByteRange(rangeHeader, total: total)
            if range == .unsatisfiable {
                _ = sendAll(fd, Data(Self.rangeNotSatisfiableHeader(total: total).utf8))
                return
            }
            var start = 0, end = total - 1, isRange = false
            if case let .partial(s, e) = range { start = s; end = e; isRange = true }
            let len = max(0, end - start + 1)
            let statusLine = isRange ? "HTTP/1.1 206 Partial Content" : "HTTP/1.1 200 OK"
            var hdr = "\(statusLine)\r\nContent-Type: \(f.mime)\r\nAccept-Ranges: bytes\r\nContent-Length: \(len)\r\n"
            if isRange { hdr += "Content-Range: bytes \(start)-\(end)/\(total)\r\n" }
            hdr += "Connection: close\r\n\r\n"
            _ = sendAll(fd, Data(hdr.utf8))
            if method != "HEAD" && len > 0 {
                try? fh.seek(toOffset: UInt64(start))
                var remaining = len
                while remaining > 0 {
                    let chunk = (try? fh.read(upToCount: min(65536, remaining))) ?? Data()
                    if chunk.isEmpty { break }
                    if !sendAll(fd, chunk) { break }
                    remaining -= chunk.count
                }
            }
            return
        }

        _ = sendAll(fd, Data("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n".utf8))
    }

    enum ByteRange: Equatable {
        case full
        case partial(start: Int, end: Int)
        case unsatisfiable
    }

    /// Resolves a Range header value (after "Range:") against a body of `total` bytes, per RFC 9110
    /// section 14: "N-M", open-ended "N-" and suffix "-N" byte ranges. A first byte at or past the end
    /// (or a zero-length suffix) is unsatisfiable (416). A missing, malformed or non-bytes header and
    /// multi-range requests get the full body (200); RFC 9110 lets a server ignore Range.
    /// Mirrors LocalLosslessStreamServer.ResolveByteRange in BeamWin.
    static func resolveByteRange(_ header: String?, total: Int) -> ByteRange {
        let value = (header ?? "").trimmingCharacters(in: .whitespaces)
        guard value.lowercased().hasPrefix("bytes=") else { return .full }
        let set = String(value.dropFirst(6)).trimmingCharacters(in: .whitespaces)
        if set.firstIndex(of: ",") != nil { return .full }
        guard let dash = set.firstIndex(of: "-") else { return .full }
        let first = String(set[..<dash]).trimmingCharacters(in: .whitespaces)
        let last = String(set[set.index(after: dash)...]).trimmingCharacters(in: .whitespaces)
        func digits(_ s: String) -> Int? {
            guard !s.isEmpty, s.utf8.allSatisfy({ $0 >= 48 && $0 <= 57 }) else { return nil }
            return Int(s) // nil on overflow
        }
        if first.isEmpty {
            guard let suffix = digits(last) else { return .full }
            if suffix == 0 || total == 0 { return .unsatisfiable }
            return .partial(start: max(0, total - suffix), end: total - 1)
        }
        guard let start = digits(first) else { return .full }
        var end = total - 1
        if !last.isEmpty {
            guard let e = digits(last), e >= start else { return .full }
            end = e
        }
        if start >= total { return .unsatisfiable }
        return .partial(start: start, end: min(end, total - 1))
    }

    static func rangeNotSatisfiableHeader(total: Int) -> String {
        return "HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */\(total)\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
    }

    static func synthesizeChimeWAV() -> Data {
        // Warm 0.75s two-tone harmonic chime (C5 523.25Hz -> G5 783.99Hz) @ 48 kHz 16-bit stereo PCM
        let sr = 48000
        let nSamples = Int(Double(sr) * 0.75)
        var pcm = Data(capacity: nSamples * 4)
        for i in 0..<nSamples {
            let t = Double(i) / Double(sr)
            var s = 0.0
            if t < 0.35 {
                let env = sin(min(1.0, t / 0.015) * .pi / 2) * exp(-t * 6.5)
                s += 0.35 * env * (sin(2 * .pi * 523.25 * t) + 0.3 * sin(2 * .pi * 1046.5 * t))
            }
            if t >= 0.16 {
                let t2 = t - 0.16
                let env2 = sin(min(1.0, t2 / 0.015) * .pi / 2) * exp(-t2 * 5.2)
                s += 0.38 * env2 * (sin(2 * .pi * 783.99 * t2) + 0.25 * sin(2 * .pi * 1567.98 * t2))
            }
            let v = Int16(max(-32767, min(32767, Int(s * 32767.0))))
            var le = v.littleEndian
            withUnsafeBytes(of: &le) { bytes in
                pcm.append(contentsOf: bytes)
                pcm.append(contentsOf: bytes)
            }
        }
        var wav = Data()
        func appendU32(_ v: UInt32) { var x = v.littleEndian; withUnsafeBytes(of: &x) { wav.append(contentsOf: $0) } }
        func appendU16(_ v: UInt16) { var x = v.littleEndian; withUnsafeBytes(of: &x) { wav.append(contentsOf: $0) } }
        wav.append(Data("RIFF".utf8))
        appendU32(UInt32(36 + pcm.count))
        wav.append(Data("WAVEfmt ".utf8))
        appendU32(16)
        appendU16(1) // PCM
        appendU16(2) // stereo
        appendU32(UInt32(sr))
        appendU32(UInt32(sr * 4))
        appendU16(4)
        appendU16(16)
        wav.append(Data("data".utf8))
        appendU32(UInt32(pcm.count))
        wav.append(pcm)
        return wav
    }
}

// MARK: - Unified Cross-Platform Beam Theme Palette (1:1 Match with Windows BeamWindow.xaml)

enum BeamTheme {
    static let accent        = Color(red: 0x00 / 255.0, green: 0x78 / 255.0, blue: 0xD4 / 255.0)
    static let accentLight   = Color(red: 0x60 / 255.0, green: 0xCD / 255.0, blue: 0xFF / 255.0)
    static let accentSoft    = Color(red: 0x60 / 255.0, green: 0xCD / 255.0, blue: 0xFF / 255.0, opacity: 0.19)
    static let cardBg        = Color.white.opacity(0.085)
    static let pillBg        = Color.white.opacity(0.105)
    static let activeTabBg   = Color.white.opacity(0.16)
    static let textPrimary   = Color(red: 0xF5 / 255.0, green: 0xF7 / 255.0, blue: 0xFA / 255.0)
    static let textSecondary = Color(red: 0xA6 / 255.0, green: 0xB0 / 255.0, blue: 0xBE / 255.0)
    static let danger        = Color(red: 0xFF / 255.0, green: 0x6B / 255.0, blue: 0x6B / 255.0)
    static let dangerSoft    = Color(red: 0xFF / 255.0, green: 0x6B / 255.0, blue: 0x6B / 255.0, opacity: 0.20)
    static let green         = Color(red: 0x4C / 255.0, green: 0xDF / 255.0, blue: 0x7A / 255.0)
    static let greenSoft     = Color(red: 0x4C / 255.0, green: 0xDF / 255.0, blue: 0x7A / 255.0, opacity: 0.20)
    static let cyan          = Color(red: 0x38 / 255.0, green: 0xD9 / 255.0, blue: 0xF5 / 255.0)
    static let cyanSoft      = Color(red: 0x38 / 255.0, green: 0xD9 / 255.0, blue: 0xF5 / 255.0, opacity: 0.20)
    static let orange        = Color(red: 0xFF / 255.0, green: 0xB3 / 255.0, blue: 0x47 / 255.0)
    static let panelSurface  = Color(red: 0x18 / 255.0, green: 0x1B / 255.0, blue: 0x23 / 255.0, opacity: 0.95)
    static let panelBorder   = Color.white.opacity(0.18)
}

// MARK: - CoreAudio macOS Output Inspection & Volume Control

struct MacAudioDeviceInfo: Equatable, Identifiable {
    let id: AudioDeviceID
    /// CoreAudio UID (what device_role_* pins).
    let uid: String
    let name: String
    let shortName: String
    let isDefault: Bool
    let isSpdif: Bool
    let isHeadphones: Bool
    let isSpeakers: Bool
    let isVirtual: Bool
}

struct MacAudioState: Equatable {
    var defaultOutputId: AudioDeviceID = 0
    var defaultOutputName: String = "Unknown"
    var defaultVolumePercent: Int = 50
    var defaultMuted: Bool = false
    var spdifConnected: Bool = false
    var spdifDeviceName: String = ""
    /// CoreAudio UID of the S/PDIF adapter (the optical keep-alive plays to it by UID).
    var spdifDeviceUID: String = ""
    var spdifSampleRate: Int = 48000
    var spdifBits: Int = 24
    var spdifHwLatencyMs: Double = 2.08
    var speakersDeviceName: String = ""
    var speakersDeviceUID: String = ""
    var hasHeadphones: Bool = false
    var headphonesDeviceName: String = ""
    var keepAliveRunning: Bool = false
    var outputDevices: [MacAudioDeviceInfo] = []

    // Role checks for a device known only by name: pinned devices and patterns from DeviceRoles.
    static func isVirtualName(_ name: String) -> Bool { DeviceRolePolicy.isVirtualName(name) }

    static func isHeadphoneName(_ name: String) -> Bool { DeviceRoles.roleOfName(name) == DeviceRolePolicy.headphones }

    static func isSpeakerName(_ name: String) -> Bool { DeviceRoles.roleOfName(name) == DeviceRolePolicy.speakers }

    var isBeamSelected: Bool { BeamLinkEngine.isSpdifName(defaultOutputName) }
    var isBlackHoleSelected: Bool { defaultOutputName.lowercased().contains("blackhole") }
    var isSpeakersSelected: Bool {
        !isBeamSelected && !isHeadphonesSelected && !isBlackHoleSelected &&
        ((!speakersDeviceName.isEmpty && defaultOutputName == speakersDeviceName) || Self.isSpeakerName(defaultOutputName))
    }
    var isHeadphonesSelected: Bool {
        (!headphonesDeviceName.isEmpty && defaultOutputName == headphonesDeviceName) ||
        Self.isHeadphoneName(defaultOutputName)
    }
    var defaultShortName: String { BeamLinkEngine.shortenDeviceName(defaultOutputName) }
}

enum MacAudioHelper {
    static var configPath: String { BeamConfigStore.path }
    static let launchAgentPath = NSString(string: "~/Library/LaunchAgents/us.thisness.beam.plist").expandingTildeInPath

    private static func getStringProp(_ obj: AudioObjectID, _ sel: AudioObjectPropertySelector, _ scope: AudioObjectPropertyScope = kAudioObjectPropertyScopeGlobal) -> String? {
        var addr = AudioObjectPropertyAddress(mSelector: sel, mScope: scope, mElement: kAudioObjectPropertyElementMain)
        var cfStr: Unmanaged<CFString>?
        var size = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
        let status = AudioObjectGetPropertyData(obj, &addr, 0, nil, &size, &cfStr)
        guard status == noErr, let s = cfStr?.takeRetainedValue() else { return nil }
        return s as String
    }

    private static func getUInt32Prop(_ obj: AudioObjectID, _ sel: AudioObjectPropertySelector, _ scope: AudioObjectPropertyScope, _ elem: AudioObjectPropertyElement = kAudioObjectPropertyElementMain) -> UInt32? {
        var addr = AudioObjectPropertyAddress(mSelector: sel, mScope: scope, mElement: elem)
        var val: UInt32 = 0
        var size = UInt32(MemoryLayout<UInt32>.size)
        guard AudioObjectGetPropertyData(obj, &addr, 0, nil, &size, &val) == noErr else { return nil }
        return val
    }

    private static func getFloatProp(_ obj: AudioObjectID, _ sel: AudioObjectPropertySelector, _ scope: AudioObjectPropertyScope, _ elem: AudioObjectPropertyElement = kAudioObjectPropertyElementMain) -> Float32? {
        var addr = AudioObjectPropertyAddress(mSelector: sel, mScope: scope, mElement: elem)
        var val: Float32 = 0
        var size = UInt32(MemoryLayout<Float32>.size)
        guard AudioObjectGetPropertyData(obj, &addr, 0, nil, &size, &val) == noErr else { return nil }
        return val
    }

    private static func getDoubleProp(_ obj: AudioObjectID, _ sel: AudioObjectPropertySelector, _ scope: AudioObjectPropertyScope = kAudioObjectPropertyScopeGlobal) -> Double? {
        var addr = AudioObjectPropertyAddress(mSelector: sel, mScope: scope, mElement: kAudioObjectPropertyElementMain)
        var val: Double = 0
        var size = UInt32(MemoryLayout<Double>.size)
        guard AudioObjectGetPropertyData(obj, &addr, 0, nil, &size, &val) == noErr else { return nil }
        return val
    }

    static func readDeviceVolumeAndMute(_ dev: AudioDeviceID) -> (percent: Int, muted: Bool) {
        guard dev != 0 else { return (50, false) }
        // Try kAudioHardwareServiceDeviceProperty_VirtualMainVolume ('vmvc') first, then scalar channel 0 / 1
        let vmvc = AudioObjectPropertySelector(0x766D7663) // 'vmvc'
        var scalar: Float32 = 0.5
        if let v = getFloatProp(dev, vmvc, kAudioDevicePropertyScopeOutput, 0) {
            scalar = v
        } else if let v = getFloatProp(dev, kAudioDevicePropertyVolumeScalar, kAudioDevicePropertyScopeOutput, 0) {
            scalar = v
        } else if let v = getFloatProp(dev, kAudioDevicePropertyVolumeScalar, kAudioDevicePropertyScopeOutput, 1) {
            scalar = v
        }
        let mutedU32 = getUInt32Prop(dev, kAudioDevicePropertyMute, kAudioDevicePropertyScopeOutput, 0)
            ?? getUInt32Prop(dev, kAudioDevicePropertyMute, kAudioDevicePropertyScopeOutput, 1)
            ?? 0
        let pct = max(0, min(100, Int((scalar * 100.0).rounded())))
        return (pct, mutedU32 != 0)
    }

    static func setDefaultOutputVolume(_ percent: Int) {
        let defID = getUInt32Prop(AudioObjectID(kAudioObjectSystemObject), kAudioHardwarePropertyDefaultOutputDevice, kAudioObjectPropertyScopeGlobal) ?? 0
        guard defID != 0 else { return }
        var scalar = Float32(max(0, min(100, percent))) / 100.0
        let vmvc = AudioObjectPropertySelector(0x766D7663) // 'vmvc'
        var addr = AudioObjectPropertyAddress(mSelector: vmvc, mScope: kAudioDevicePropertyScopeOutput, mElement: 0)
        if AudioObjectHasProperty(defID, &addr) && AudioObjectSetPropertyData(defID, &addr, 0, nil, 4, &scalar) == noErr {
            return
        }
        for elem: UInt32 in [0, 1, 2] {
            var va = AudioObjectPropertyAddress(mSelector: kAudioDevicePropertyVolumeScalar, mScope: kAudioDevicePropertyScopeOutput, mElement: elem)
            if AudioObjectHasProperty(defID, &va) {
                _ = AudioObjectSetPropertyData(defID, &va, 0, nil, 4, &scalar)
            }
        }
    }

    static func setDefaultOutputMute(_ muted: Bool) {
        let defID = getUInt32Prop(AudioObjectID(kAudioObjectSystemObject), kAudioHardwarePropertyDefaultOutputDevice, kAudioObjectPropertyScopeGlobal) ?? 0
        guard defID != 0 else { return }
        var val: UInt32 = muted ? 1 : 0
        for elem: UInt32 in [0, 1, 2] {
            var ma = AudioObjectPropertyAddress(mSelector: kAudioDevicePropertyMute, mScope: kAudioDevicePropertyScopeOutput, mElement: elem)
            if AudioObjectHasProperty(defID, &ma) {
                _ = AudioObjectSetPropertyData(defID, &ma, 0, nil, 4, &val)
            }
        }
    }

    static func switchMacOutput(_ name: String, unmuteIfSafe: Bool = false) {
        BeamLinkEngine.switchMacOutput(name)
        if unmuteIfSafe {
            let defID = getUInt32Prop(AudioObjectID(kAudioObjectSystemObject), kAudioHardwarePropertyDefaultOutputDevice, kAudioObjectPropertyScopeGlobal) ?? 0
            if defID != 0 {
                let (pct, isMuted) = readDeviceVolumeAndMute(defID)
                if isMuted && pct <= 75 {
                    setDefaultOutputMute(false)
                }
            }
        }
    }

    enum LaunchAtLoginState { case enabled, requiresApproval, disabled }

    /// What actually starts Beam at login: the SMAppService login item, or a LaunchAgent copied by hand
    /// from macos/launchagents (older setups).
    static func launchAtLoginState() -> LaunchAtLoginState {
        switch SMAppService.mainApp.status {
        case .enabled: return .enabled
        case .requiresApproval: return .requiresApproval
        default: return FileManager.default.fileExists(atPath: launchAgentPath) ? .enabled : .disabled
        }
    }

    /// Registers or removes Beam.app as a login item. Returns an error message when macOS refuses.
    /// Either way a hand-copied LaunchAgent is parked as `.disabled`, so Beam never starts twice and
    /// switching off really switches off.
    @discardableResult
    static func setLaunchAtLogin(_ enabled: Bool) -> String? {
        let service = SMAppService.mainApp
        do {
            if enabled {
                if service.status != .enabled && service.status != .requiresApproval {
                    try service.register()
                }
            } else if service.status == .enabled || service.status == .requiresApproval {
                try service.unregister()
            }
        } catch {
            // Keep a working legacy LaunchAgent when the login item could not be registered.
            if !enabled { parkLegacyLaunchAgent() }
            return error.localizedDescription
        }
        parkLegacyLaunchAgent()
        return nil
    }

    private static func parkLegacyLaunchAgent() {
        let fm = FileManager.default
        guard fm.fileExists(atPath: launchAgentPath) else { return }
        let parked = launchAgentPath + ".disabled"
        try? fm.removeItem(atPath: parked)
        try? fm.moveItem(atPath: launchAgentPath, toPath: parked)
    }

    static func openLoginItemsSettings() {
        SMAppService.openSystemSettingsLoginItems()
    }

    static func inspect() -> MacAudioState {
        var st = MacAudioState()
        let defID = getUInt32Prop(AudioObjectID(kAudioObjectSystemObject), kAudioHardwarePropertyDefaultOutputDevice, kAudioObjectPropertyScopeGlobal) ?? 0
        st.defaultOutputId = defID
        let (volPct, isMuted) = readDeviceVolumeAndMute(defID)
        st.defaultVolumePercent = volPct
        st.defaultMuted = isMuted

        var addr = AudioObjectPropertyAddress(mSelector: kAudioHardwarePropertyDevices, mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
        var dataSize: UInt32 = 0
        var devList: [MacAudioDeviceInfo] = []
        let roles = deviceRoles()
        var pinnedNames: [String: String] = [:]
        var headphonesPicked = false
        if AudioObjectGetPropertyDataSize(AudioObjectID(kAudioObjectSystemObject), &addr, 0, nil, &dataSize) == noErr {
            let count = Int(dataSize) / MemoryLayout<AudioObjectID>.size
            var devices = [AudioObjectID](repeating: 0, count: count)
            if AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &addr, 0, nil, &dataSize, &devices) == noErr {
                for d in devices {
                    var outAddr = AudioObjectPropertyAddress(mSelector: kAudioDevicePropertyStreams, mScope: kAudioDevicePropertyScopeOutput, mElement: kAudioObjectPropertyElementMain)
                    var outSz: UInt32 = 0
                    let hasOutput = AudioObjectGetPropertyDataSize(d, &outAddr, 0, nil, &outSz) == noErr && outSz > 0
                    let name = getStringProp(d, kAudioObjectPropertyName) ?? ""
                    if d == defID { st.defaultOutputName = name }
                    guard hasOutput && !name.isEmpty else { continue }

                    let uid = getStringProp(d, kAudioDevicePropertyDeviceUID) ?? ""
                    let role = roles.classify(name: name, uid: uid)
                    if let pinned = roles.pinnedRole(uid: uid) { pinnedNames[name.lowercased()] = pinned }
                    let isSpdif = role == DeviceRolePolicy.spdif
                    let isVirt = role == DeviceRolePolicy.virtual
                    let isHp = role == DeviceRolePolicy.headphones
                    let isSpk = role == DeviceRolePolicy.speakers
                    devList.append(MacAudioDeviceInfo(
                        id: d,
                        uid: uid,
                        name: name,
                        shortName: isSpdif ? "Beam" : BeamLinkEngine.shortenDeviceName(name),
                        isDefault: d == defID,
                        isSpdif: isSpdif,
                        isHeadphones: isHp,
                        isSpeakers: isSpk,
                        isVirtual: isVirt
                    ))

                    if isHp {
                        st.hasHeadphones = true
                        // The selected pair first, then pinned headphones, then the first match.
                        let pinnedHp = roles.pinnedRole(uid: uid) != nil
                        if st.headphonesDeviceName.isEmpty || d == defID || (pinnedHp && !headphonesPicked) {
                            st.headphonesDeviceName = name
                            headphonesPicked = d == defID || pinnedHp
                        }
                    }
                    if isSpk && st.speakersDeviceName.isEmpty {
                        st.speakersDeviceName = name
                        st.speakersDeviceUID = uid
                    }
                    if isSpdif && !st.spdifConnected {
                        st.spdifConnected = true
                        st.spdifDeviceName = name
                        st.spdifDeviceUID = uid
                        let sr = getDoubleProp(d, kAudioDevicePropertyNominalSampleRate) ?? 48000.0
                        st.spdifSampleRate = Int(sr)
                        let dLat = getUInt32Prop(d, kAudioDevicePropertyLatency, kAudioDevicePropertyScopeOutput) ?? 0
                        let sOff = getUInt32Prop(d, kAudioDevicePropertySafetyOffset, kAudioDevicePropertyScopeOutput) ?? 0
                        st.spdifHwLatencyMs = (Double(dLat + sOff) / sr * 1000.0 * 100).rounded() / 100.0
                        if outSz >= 4 {
                            var stms = [AudioStreamID](repeating: 0, count: Int(outSz) / 4)
                            if AudioObjectGetPropertyData(d, &outAddr, 0, nil, &outSz, &stms) == noErr {
                                var pfmt = AudioStreamBasicDescription()
                                var psz = UInt32(MemoryLayout<AudioStreamBasicDescription>.size)
                                var paddr = AudioObjectPropertyAddress(mSelector: kAudioStreamPropertyPhysicalFormat, mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
                                if AudioObjectGetPropertyData(stms[0], &paddr, 0, nil, &psz, &pfmt) == noErr {
                                    st.spdifBits = Int(pfmt.mBitsPerChannel)
                                }
                            }
                        }
                    }
                }
            }
        }
        DeviceRoles.notePinnedNames(pinnedNames)
        // No output named like speakers (other models, other system languages): use the built-in
        // device, unless the user pinned a speakers device that is not connected right now.
        if st.speakersDeviceName.isEmpty, roles.pinnedSpeakers.isEmpty,
           let builtIn = BeamLinkEngine.builtInOutputDevice(),
           let builtInName = BeamLinkEngine.deviceName(builtIn), !builtInName.isEmpty {
            st.speakersDeviceName = builtInName
            st.speakersDeviceUID = BeamLinkEngine.deviceUID(builtIn) ?? ""
        }
        st.outputDevices = devList.sorted { a, b in
            let ra = a.isSpdif ? 0 : (a.isHeadphones ? 1 : (a.isSpeakers ? 2 : (a.isVirtual ? 4 : 3)))
            let rb = b.isSpdif ? 0 : (b.isHeadphones ? 1 : (b.isSpeakers ? 2 : (b.isVirtual ? 4 : 3)))
            if ra != rb { return ra < rb }
            return a.name.localizedCaseInsensitiveCompare(b.name) == .orderedAscending
        }

        // Follows the adapter being unplugged, replugged or replaced while the keep-alive is on.
        let keepAlive = OpticalKeepAlive.shared
        keepAlive.reconcile(spdifDeviceUID: st.spdifConnected && !st.spdifDeviceUID.isEmpty ? st.spdifDeviceUID : nil)
        st.keepAliveRunning = keepAlive.isActive
        return st
    }

    /// The output-device role policy, re-read when config.json changed (DeviceRoles.swift).
    static func deviceRoles() -> DeviceRolePolicy {
        DeviceRoles.policy(configPath: BeamConfigStore.path, load: { BeamConfigStore.load() })
    }

    // config.json access lives in BeamConfigStore: a file that cannot be parsed is never
    // overwritten, writes are atomic and serialized, and unknown keys are kept.
    static func loadConfig() -> [String: Any] {
        return BeamConfigStore.load()
    }

    /// Returns false (nothing written) while config.json is corrupt or unreadable.
    @discardableResult
    static func updateConfig(_ mutate: (inout [String: Any]) -> Void) -> Bool {
        return BeamConfigStore.update(mutate)
    }
}

/// Speaker discovery for the window, the menu bar and beam_discover: SonosDiscovery (native SSDP +
/// :1400 sweep) plus the rule for what may be written into config.json. Beam.app needs no CLI for it.
enum SpeakerDiscovery {
    /// Runs discovery and writes the speaker SonosDiscovery.selectSpeaker picks (`pin` as in
    /// beam_discover) into config.json. `allowSweep` false is SSDP only (automatic offline retries).
    /// The result has the fields of the CLI's `discover --json` and BeamWin's beam_discover.
    static func run(pin: Bool?, allowSweep: Bool) -> [String: Any] {
        let found = SonosDiscovery.discover(
            allowSweep: allowSweep,
            fetchDescription: { ip in try? SonosUPnPClient(ip: ip).get(path: "/xml/device_description.xml") },
            sanitize: { value, fallback in LanText.sanitize(value, fallback: fallback) })
        let cfg = BeamConfigStore.load()
        let configuredRincon = ((cfg["beam_rincon"] as? String) ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        let chosen = SonosDiscovery.selectSpeaker(found, configuredRincon: configuredRincon,
                                                  configuredIp: cfg["beam_ip"] as? String, pin: pin)
        var pinned: DiscoveredSonos?
        var saveFailed = false
        if let c = chosen {
            let saved = BeamConfigStore.update { cfg in
                cfg["beam_ip"] = c.ip
                if !c.rincon.isEmpty { cfg["beam_rincon"] = c.rincon }
                cfg["beam_room"] = c.room
                cfg["beam_model"] = c.model
            }
            if saved { pinned = c } else { saveFailed = true }
        }
        var configuredFound: Any = NSNull()
        if !configuredRincon.isEmpty {
            configuredFound = found.contains {
                $0.rincon.trimmingCharacters(in: .whitespacesAndNewlines).caseInsensitiveCompare(configuredRincon) == .orderedSame
            }
        }
        var res: [String: Any] = [
            "ok": !saveFailed,
            "count": found.count,
            "speakers": found.map { $0.json },
            "pinned": pinned.map { $0.json as Any } ?? NSNull(),
            "configured_speaker_found": configuredFound,
            "untrusted_text": LanText.agentNote,
        ]
        if saveFailed {
            res["error"] = "config_not_saved"
            res["hint"] = "config.json could not be written (it is unreadable or not valid JSON), so nothing was changed."
        } else if found.isEmpty {
            res["hint"] = allowSweep
                ? "No Sonos speakers answered SSDP or the LAN :1400 scan. Pass set_ip if the speaker is on another subnet or VLAN."
                : "No Sonos speakers answered SSDP."
        } else if chosen == nil && pin == nil {
            res["hint"] = "The configured speaker did not answer; other Sonos speakers did. Nothing was changed. Pass pin=true or set_ip to switch to another speaker."
        }
        return res
    }
}

// MARK: - ViewModel

enum BeamTab: String, CaseIterable {
    case dsp = "DSP & EQ"
    case link = "Link"
    case push = "Push"
    case hardware = "Hardware"
}

struct EQPreset: Identifiable {
    let id: String
    let name: String
    let icon: String
    let bass: Int
    let treble: Int
    let height: Int
    let loudness: Bool
    let night: Bool
    let speech: Bool
}

private final class SonosPollBox: @unchecked Sendable {
    private let lock = NSLock()
    var isOnline = false
    var room = "beam"
    var fw = "98.0-82170"
    var dsp = "0.25.3"
    var tState = "STOPPED"
    var htLabel = "Offline"
    var isTV = false
    var uri = ""
    var vol = 0
    var isMuted = false
    var bass = 0
    var treble = 0
    var height = 0
    var dialogSync = 0
    var loudness = false
    var night = false
    var speech = false
    var led = false
    var btnLock = false
    var irRep = false
    var irLed = false
    var autoplay = false
    var sleepRem = ""

    func update(_ body: (SonosPollBox) -> Void) {
        lock.lock()
        body(self)
        lock.unlock()
    }
}

@MainActor
final class BeamViewModel: ObservableObject {
    @Published var selectedTab: BeamTab = .dsp
    @Published var online: Bool = false
    @Published var roomName: String = "Beam"
    @Published var ip: String = ""
    @Published var firmware: String = ""
    @Published var dspVersion: String = ""
    @Published var transportState: String = "PLAYING"
    @Published var audioInLabel: String = "Stereo PCM 2.0"
    @Published var isTVSource: Bool = true
    @Published var currentURI: String = ""

    @Published var volume: Double = 2
    @Published var muted: Bool = false
    @Published var localVolume: Double = 50
    @Published var localMuted: Bool = false
    @Published var bass: Double = 0
    @Published var treble: Double = 5
    @Published var heightLevel: Double = 10
    @Published var dialogSync: Int = 0
    @Published var loudness: Bool = false
    @Published var nightMode: Bool = false
    @Published var speechEnhancement: Bool = true

    @Published var ledOn: Bool = false
    @Published var buttonsLocked: Bool = true
    @Published var irRepeaterOn: Bool = false
    @Published var irLedFeedbackOn: Bool = false
    @Published var tvAutoplay: Bool = true
    @Published var sleepTimer: String = ""
    @Published var autoMuteOnSleep: Bool = false
    @Published var captureVolumeKeys: Bool = true
    /// True while "Capture Volume Keys" is on but macOS has not granted Beam.app Accessibility access.
    @Published var volumeKeysNeedAccess: Bool = false
    @Published var launchAtLogin: Bool = false
    /// Non-empty when Launch at Login needs the user (approval in System Settings, or a refusal from macOS).
    @Published var launchAtLoginNote: String = ""
    @Published var agentMcpEnabled: Bool = true
    @Published var agentMaxVolume: Double = 50
    @Published var copyMcpButtonText: String = "Copy MCP Config"

    // Local Lossless Ethernet Stream Push (AVTransport)
    @Published var pushedTitle: String = ""
    @Published var pushedFormat: String = ""
    @Published var isPushActive: Bool = false
    @Published var autoReturnToOptical: Bool = true
    @Published var ttsText: String = ""
    @Published var isDropTargeted: Bool = false
    @Published var pushStatusNote: String = ""

    @Published var macAudio = MacAudioState()
    @Published var link = BeamLinkSnapshot()
    @Published var pixelAudio = PixelAudioSnapshot()
    @Published var autoPullHeadphones: Bool = false
    @Published var autoPixelOnHeadphones: Bool = false
    @Published var statusNote: String = ""
    /// Non-empty while config.json cannot be parsed or read (settings are not saved then).
    @Published var configProblem: String = ""
    /// Non-empty while the :18420 listener cannot bind its port (another program holds it).
    @Published var listenerProblem: String = ""
    /// Short note after the speaker refused or missed a command from the window or menu bar
    /// ("Beam didn't accept Status LED: timeout"); the control is put back and the note clears after 8 s.
    @Published var speakerError: String = ""
    private var speakerErrorToken = 0
    @Published var isRenaming: Bool = false
    @Published var renameDraft: String = ""
    @Published var isEditingIp: Bool = false
    @Published var ipDraft: String = ""
    /// direct_link_cidr from config.json, read at start ("" = only link-local counts as Direct Ethernet).
    private var directLinkCIDR = ""

    let client = SonosUPnPClient()
    let streamServer = LocalLosslessStreamServer()
    let linkEngine = BeamLinkEngine()
    let pixelAudioBridge: BeamPixelAudioBridge
    var agentServer: BeamAgentServer?
    private var lastSseBroadcastKey: String = ""
    var isPanelOpen: Bool = false

    private var pollTimer: Timer?
    private var meterTimer: Timer?
    private var pushReturnWatcher: Timer?
    private var idlePollTick: Int = 0
    private var lastAutoDiscover: Date = .distantPast
    /// Discovery attempts since the speaker was last online, the network last changed, or the user
    /// last asked for a rescan. Drives the backoff in `autoDiscoverGap`.
    private var autoDiscoverAttempts: Int = 0
    private let pathMonitor = NWPathMonitor()
    private var pathMonitorPrimed: Bool = false
    private var lastUserAdjust: Date = .distantPast
    private var isDiscovering: Bool = false
    /// Single-flight guard for refresh() (like BeamViewModel.RefreshAsync's _isRefreshing on
    /// Windows): one poll at a time. Requests that arrive while one runs fold into a single
    /// follow-up poll, which is full if any of them asked for a full one.
    private var refreshInFlight: Bool = false
    private var pendingRefreshFull: Bool? = nil
    private var wasHeadphonesSelected: Bool = false
    private var autoPulledHeadphones: Bool = false
    private var modeBeforeAutoPull: BeamLinkMode = .auto
    private var hostOutputBeforeAutoPull: String = "follow"
    private var autoPullConsumedForCurrentPlug: Bool = false
    private var suppressAutoPullUntilHeadphoneChange: Bool = false
    private var autoStartedPixelForHeadphones: Bool = false
    private var autoPixelAttemptedThisSession: Bool = false
    private var suppressAutoPixelUntilHeadphoneChange: Bool = false
    private var volumeDebounce: DispatchWorkItem?
    private var localVolumeDebounce: DispatchWorkItem?
    private var bassDebounce: DispatchWorkItem?
    private var trebleDebounce: DispatchWorkItem?
    private var heightDebounce: DispatchWorkItem?
    let volumeKeyTap: VolumeKeyTap
    /// Set when Auto-Mute on Sleep muted the Beam, so wake/unlock unmutes only what it muted itself.
    private var mutedBySleep: Bool = false
    private var screenLocked: Bool = false
    private var sleepWakeObservers: [(NotificationCenter, NSObjectProtocol)] = []

    var onStatusBarNeedsUpdate: (() -> Void)?
    var onLayoutSizeChanged: (() -> Void)?
    var onBeginFileDialog: (() -> Void)?
    var onEndFileDialog: (() -> Void)?
    var onOpenOutputPicker: (() -> Void)?

    let presets: [EQPreset] = [
        EQPreset(id: "flat",   name: "Flat",   icon: "slider.horizontal.3", bass: 0,  treble: 0, height: 0, loudness: false, night: false, speech: false),
        EQPreset(id: "music",  name: "Music",  icon: "music.note",          bass: 2,  treble: 2, height: 0, loudness: true,  night: false, speech: false),
        EQPreset(id: "cinema", name: "Cinema", icon: "film",                bass: 3,  treble: 2, height: 4, loudness: true,  night: false, speech: true),
        EQPreset(id: "night",  name: "Night",  icon: "moon.stars.fill",     bass: -2, treble: 0, height: 0, loudness: false, night: true,  speech: true),
        EQPreset(id: "voice",  name: "Voice",  icon: "waveform",            bass: -2, treble: 3, height: 0, loudness: false, night: false, speech: true),
    ]

    nonisolated private static func constantTimeEquals(_ a: String, _ b: String) -> Bool {
        let ab = Array(a.utf8)
        let bb = Array(b.utf8)
        guard ab.count == bb.count, !ab.isEmpty else { return false }
        var diff: UInt8 = 0
        for i in 0..<ab.count {
            diff |= ab[i] ^ bb[i]
        }
        return diff == 0
    }

    init(startEngines: Bool = true) {
        self.pixelAudioBridge = BeamPixelAudioBridge(linkEngine: linkEngine)
        self.volumeKeyTap = VolumeKeyTap()
        let cfg = MacAudioHelper.loadConfig()
        self.directLinkCIDR = ((cfg["direct_link_cidr"] as? String) ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        if let bip = cfg["beam_ip"] as? String, !bip.isEmpty {
            self.ip = bip
            self.client.ip = bip
        }
        if let br = cfg["beam_rincon"] as? String, !br.isEmpty {
            self.client.rincon = br
        }
        if let rn = cfg["beam_room"] as? String, !rn.isEmpty {
            self.roomName = LanText.sanitize(rn, fallback: self.roomName)
        }
        self.autoMuteOnSleep = (cfg["auto_mute_on_sleep"] as? Bool) ?? false
        self.captureVolumeKeys = (cfg["capture_volume_keys"] as? Bool) ?? true
        self.autoReturnToOptical = (cfg["auto_return_optical"] as? Bool) ?? true
        self.autoPullHeadphones = (cfg["link_auto_pull_headphones"] as? Bool) ?? false
        self.autoPixelOnHeadphones = (cfg["pixel_auto_on_headphones"] as? Bool) ?? false
        let loginState = MacAudioHelper.launchAtLoginState()
        self.launchAtLogin = loginState != .disabled
        self.launchAtLoginNote = loginState == .requiresApproval ? Self.loginApprovalNote : ""
        self.agentMcpEnabled = BeamAgentServer.isAgentMcpEnabled(cfg: cfg)
        self.agentMaxVolume = Double(BeamAgentServer.agentMaxVolume(cfg: cfg))
        self.configProblem = BeamConfigStore.problem ?? ""

        // An earlier run that was killed or crashed while Secondary may have left the Mac on BlackHole.
        // Not for --render-preview (startEngines false): a running Beam.app may be Secondary right now.
        if startEngines { BeamLinkEngine.restoreOutputLeftByPreviousRun() }
        let initialMac = MacAudioHelper.inspect()
        self.macAudio = initialMac
        self.wasHeadphonesSelected = initialMac.isHeadphonesSelected
        self.localVolume = Double(initialMac.defaultVolumePercent)
        self.localMuted = initialMac.defaultMuted

        guard startEngines else {
            self.link = linkEngine.snapshot()
            self.pixelAudio = pixelAudioBridge.snapshot()
            return
        }

        BeamConfigStore.onProblemChanged = { [weak self] problem in
            DispatchQueue.main.async { self?.configProblem = problem ?? "" }
        }

        let agentSrv = BeamAgentServer(vm: self)
        self.agentServer = agentSrv
        streamServer.agentControlAuthorizer = { remoteIP, token in
            BeamAgentServer.authorizeAgentRequest(remoteIP: remoteIP, token: token)
        }
        streamServer.agentHttpHandler = { method, routeKey, body in
            agentSrv.handleHTTP(method: method, routeKey: routeKey, body: body)
        }
        streamServer.sseInitialStatusProvider = {
            agentSrv.buildSseStatusJSON()
        }

        streamServer.statusProvider = { [weak self] in
            self?.linkEngine.statusJSON() ?? Data("{}".utf8)
        }
        streamServer.pixelControlAuthorizer = { [weak self] remoteIP, token in
            guard let self = self else { return false }
            let cfg = MacAudioHelper.loadConfig()
            let expectedToken = (cfg["pixel_control_token"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
            if !expectedToken.isEmpty {
                guard let provided = token, Self.constantTimeEquals(provided, expectedToken) else { return false }
                return true
            }
            // Loopback callers must use the per-install local secret instead, so the pixel IP allowlist never
            // authorizes them (even if a user lists 127.0.0.1 in pixel_allowed_ips).
            return remoteIP != "127.0.0.1" && self.linkEngine.isAllowedPixelIP(remoteIP)
        }
        streamServer.beamLinkHandler = { [weak self] method, key in
            guard let self = self else { return (500, Data("{\"ok\":false}".utf8)) }
            // Every /beamlink/* route changes state: POST only, so a cross-site <img> or link cannot trigger it.
            guard method == "POST" else {
                return (405, Data("{\"ok\":false,\"error\":\"method_not_allowed\"}".utf8))
            }
            if key == "beamlink/swap" {
                self.linkEngine.swapRoles()
                return (200, self.linkEngine.statusJSON())
            }
            if key.hasPrefix("beamlink/mode/") {
                let raw = String(key.dropFirst("beamlink/mode/".count))
                if let parsed = BeamLinkMode(rawValue: raw) {
                    self.linkEngine.setMode(parsed, syncPeer: true)
                    return (200, self.linkEngine.statusJSON())
                }
                return (400, Data("{\"ok\":false,\"error\":\"invalid_mode\"}".utf8))
            }
            if key.hasPrefix("beamlink/output/") {
                let raw = String(key.dropFirst("beamlink/output/".count))
                if raw == "follow" || raw == "spdif" || raw == "beam" {
                    self.linkEngine.setHostOutputMode(raw == "beam" ? "spdif" : raw)
                    return (200, self.linkEngine.statusJSON())
                }
                return (400, Data("{\"ok\":false,\"error\":\"invalid_output_mode\"}".utf8))
            }
            return (400, Data("{\"ok\":false,\"error\":\"unknown_route\"}".utf8))
        }
        streamServer.pixelAudioHandler = { [weak self] method, key in
            guard let self = self else { return (500, Data("{\"ok\":false}".utf8)) }
            let bridge = self.pixelAudioBridge
            // Status is a read (GET/HEAD); every other /pixel-audio/* route changes state and is POST only.
            if key == "pixel-audio" {
                guard method == "GET" || method == "HEAD" else {
                    return (405, Data("{\"ok\":false,\"error\":\"method_not_allowed\"}".utf8))
                }
            } else if method != "POST" {
                return (405, Data("{\"ok\":false,\"error\":\"method_not_allowed\"}".utf8))
            }
            switch key {
            case "pixel-audio":
                return (200, bridge.statusJSON())
            case "pixel-audio/start":
                if method == "POST" {
                    Task { @MainActor [weak self] in self?.suppressAutoPixelUntilHeadphoneChange = false }
                    bridge.start()
                    return (200, bridge.statusJSON())
                }
                return (405, Data("{\"ok\":false,\"error\":\"method_not_allowed\"}".utf8))
            case "pixel-audio/beam":
                if method == "POST" {
                    let liveMac = MacAudioHelper.inspect()
                    let linkSnap = self.linkEngine.snapshot()
                    // Guard: never yank audio off active Headphones onto Sonos Beam when HostOutputMode is Follow Selected
                    let keepHeadphones = (linkSnap.hostOutputMode == "follow" && liveMac.isHeadphonesSelected)
                    if !keepHeadphones && liveMac.spdifConnected {
                        self.linkEngine.setHostOutputMode("spdif")
                        Task { @MainActor [weak self] in
                            guard let self = self else { return }
                            if self.online && !self.isTVSource {
                                self.returnToOpticalTV()
                            }
                        }
                    }
                    Task { @MainActor [weak self] in self?.suppressAutoPixelUntilHeadphoneChange = false }
                    bridge.start()
                    return (200, bridge.statusJSON())
                }
                return (405, Data("{\"ok\":false,\"error\":\"method_not_allowed\"}".utf8))
            case "pixel-audio/stop":
                if method == "POST" {
                    Task { @MainActor [weak self] in
                        guard let self = self else { return }
                        self.autoStartedPixelForHeadphones = false
                        if self.wasHeadphonesSelected { self.suppressAutoPixelUntilHeadphoneChange = true }
                    }
                    bridge.stop()
                    return (200, bridge.statusJSON())
                }
                return (405, Data("{\"ok\":false,\"error\":\"method_not_allowed\"}".utf8))
            case "pixel-audio/toggle":
                if method == "POST" {
                    let stopping = bridge.snapshot().isStreaming || bridge.snapshot().isConnecting
                    Task { @MainActor [weak self] in
                        guard let self = self else { return }
                        if stopping {
                            self.autoStartedPixelForHeadphones = false
                            if self.wasHeadphonesSelected { self.suppressAutoPixelUntilHeadphoneChange = true }
                        } else {
                            self.suppressAutoPixelUntilHeadphoneChange = false
                        }
                    }
                    bridge.toggle()
                    return (200, bridge.statusJSON())
                }
                return (405, Data("{\"ok\":false,\"error\":\"method_not_allowed\"}".utf8))
            default:
                if key.hasPrefix("pixel-audio/gain/"), let rawG = Double(key.dropFirst("pixel-audio/gain/".count)) {
                    let g = rawG > 1.5 ? rawG / 100.0 : rawG
                    bridge.setGain(g)
                    return (200, bridge.statusJSON())
                }
                if key.hasPrefix("pixel-audio/mute/") {
                    let arg = String(key.dropFirst("pixel-audio/mute/".count)).lowercased()
                    if arg == "toggle" { bridge.setMuted(!bridge.snapshot().muted) }
                    else if arg == "on" || arg == "1" || arg == "true" { bridge.setMuted(true) }
                    else if arg == "off" || arg == "0" || arg == "false" { bridge.setMuted(false) }
                    else { return (400, Data("{\"ok\":false,\"error\":\"invalid_mute\"}".utf8)) }
                    return (200, bridge.statusJSON())
                }
                if key.hasPrefix("pixel-audio/buffer/"), let ms = Int(key.dropFirst("pixel-audio/buffer/".count)) {
                    guard [35, 50, 80].contains(ms) else {
                        return (400, Data("{\"ok\":false,\"error\":\"invalid_buffer\"}".utf8))
                    }
                    bridge.setTargetBufferMs(ms)
                    return (200, bridge.statusJSON())
                }
                if key.hasPrefix("pixel-audio/dup/") {
                    let arg = String(key.dropFirst("pixel-audio/dup/".count)).lowercased()
                    if arg == "toggle" { bridge.setDuplicateOnPixel(!bridge.snapshot().duplicateOnPixel) }
                    else if arg == "on" || arg == "1" || arg == "true" { bridge.setDuplicateOnPixel(true) }
                    else if arg == "off" || arg == "0" || arg == "false" { bridge.setDuplicateOnPixel(false) }
                    else { return (400, Data("{\"ok\":false,\"error\":\"invalid_dup\"}".utf8)) }
                    return (200, bridge.statusJSON())
                }
                return (400, Data("{\"ok\":false,\"error\":\"unknown_route\"}".utf8))
            }
        }
        streamServer.onBindErrorChanged = { [weak self] err in
            DispatchQueue.main.async { self?.listenerProblem = err ?? "" }
        }
        streamServer.start()

        linkEngine.onStateChanged = { [weak self] snap in
            guard let self = self else { return }
            self.link = snap
            if self.isPanelOpen {
                self.pixelAudio = self.pixelAudioBridge.snapshot()
            }
            if self.wasHeadphonesSelected && self.autoPullHeadphones && !self.autoPullConsumedForCurrentPlug && snap.peerOnline {
                self.evaluateHeadphoneAutomation(isTransition: false)
            }
            self.onStatusBarNeedsUpdate?()
        }
        linkEngine.onAudioDeviceChanged = { [weak self] in
            guard let self = self else { return }
            let fresh = MacAudioHelper.inspect()
            if self.macAudio != fresh { self.macAudio = fresh }
            self.handleHeadphoneStateChange(fresh.isHeadphonesSelected)
            if Date().timeIntervalSince(self.lastUserAdjust) > 1.2 {
                self.localVolume = Double(fresh.defaultVolumePercent)
                self.localMuted = fresh.defaultMuted
            }
            self.link = self.linkEngine.snapshot()
            if self.isPanelOpen {
                self.pixelAudio = self.pixelAudioBridge.snapshot()
            }
            self.onStatusBarNeedsUpdate?()
        }
        pixelAudioBridge.onStateChanged = { [weak self] snap in
            guard let self = self else { return }
            self.pixelAudio = snap
            self.onStatusBarNeedsUpdate?()
            if self.isPanelOpen {
                self.onLayoutSizeChanged?()
            }
        }
        pixelAudioBridge.onStreamStarted = { [weak self] in
            guard let self = self else { return }
            // Only switch Sonos Beam to Optical TV when actually routing to USB SPDIF (never hijack Beam when on Headphones!)
            if self.linkEngine.isRoutingToSpdif && self.online && !self.isTVSource && !(self.isPushActive && self.transportState == "PLAYING") {
                self.returnToOpticalTV()
            }
        }
        linkEngine.notifyLocalHardware(hasSpdif: initialMac.spdifConnected)
        linkEngine.start()
        self.link = linkEngine.snapshot()
        self.pixelAudio = pixelAudioBridge.snapshot()
        if initialMac.isHeadphonesSelected && (self.autoPullHeadphones || self.autoPixelOnHeadphones) {
            DispatchQueue.main.asyncAfter(deadline: .now() + 1.2) { [weak self] in
                self?.evaluateHeadphoneAutomation(isTransition: false)
            }
        }

        DistributedNotificationCenter.default().addObserver(
            forName: NSNotification.Name("us.thisness.beam.stateChanged"),
            object: nil,
            queue: .main
        ) { [weak self] _ in
            Task { @MainActor in self?.refresh() }
        }

        // Volume keys go to the Beam only while it is the active output (same gate as Windows App.xaml.cs).
        volumeKeyTap.shouldIntercept = { [weak self] in
            guard let self = self else { return false }
            return self.captureVolumeKeys && self.online && !self.isLocalOutputVolumeActive
        }
        volumeKeyTap.onVolumeStep = { [weak self] delta in self?.stepBeamVolume(delta) }
        volumeKeyTap.onToggleMute = { [weak self] in self?.toggleMute() }
        updateVolumeKeyTap(promptForAccess: false)
        installSleepWakeObservers()

        // A new network (other Wi-Fi, Ethernet plugged in, VPN up) is the one event that makes an
        // immediate rediscovery worthwhile, so it resets the offline backoff.
        pathMonitor.pathUpdateHandler = { [weak self] _ in
            Task { @MainActor in self?.networkPathChanged() }
        }
        pathMonitor.start(queue: DispatchQueue.global(qos: .utility))

        refresh(full: true)
        // Adaptive polling: 5s full refresh only while popover is open; lightweight check every 25s when closed
        pollTimer = Timer.scheduledTimer(withTimeInterval: 5.0, repeats: true) { [weak self] _ in
            Task { @MainActor in
                guard let self = self else { return }
                // Picks the tap up once the user grants Accessibility in System Settings.
                if self.captureVolumeKeys && !self.volumeKeyTap.isInstalled {
                    self.updateVolumeKeyTap(promptForAccess: false)
                }
                if self.isPanelOpen {
                    self.idlePollTick = 0
                    self.refresh(full: true)
                } else {
                    self.idlePollTick += 1
                    if self.idlePollTick >= 5 {
                        self.idlePollTick = 0
                        self.refresh(full: false)
                    }
                }
            }
        }
    }

    func setPanelOpen(_ open: Bool) {
        isPanelOpen = open
        meterTimer?.invalidate()
        meterTimer = nil
        if open {
            reloadLaunchAtLogin()
            self.link = self.linkEngine.snapshot()
            self.pixelAudio = self.pixelAudioBridge.snapshot()
            meterTimer = Timer.scheduledTimer(withTimeInterval: 0.25, repeats: true) { [weak self] _ in
                Task { @MainActor in
                    guard let self = self, self.isPanelOpen, self.selectedTab == .link else { return }
                    self.link = self.linkEngine.snapshot()
                    self.pixelAudio = self.pixelAudioBridge.snapshot()
                }
            }
        }
    }

    func shutdown() {
        volumeKeyTap.uninstall()
        for (center, token) in sleepWakeObservers { center.removeObserver(token) }
        sleepWakeObservers.removeAll()
        pathMonitor.cancel()
        pollTimer?.invalidate()
        meterTimer?.invalidate()
        pushReturnWatcher?.invalidate()
        pixelAudioBridge.shutdown()
        linkEngine.stop()
    }

    var isBeamSelectedOnMac: Bool {
        macAudio.isBeamSelected || (link.activeRole == .client && macAudio.isBlackHoleSelected)
    }

    // Context-aware volume control: control Headphones/Mac natively when selected, Sonos Beam otherwise
    var isLocalOutputVolumeActive: Bool {
        !macAudio.isBeamSelected && !macAudio.isBlackHoleSelected && !(link.activeRole == .client && !link.blackHoleReady)
    }
    var isSonosVolumeActive: Bool { !isLocalOutputVolumeActive }

    var activeVolume: Double {
        isLocalOutputVolumeActive ? localVolume : volume
    }

    var activeMuted: Bool {
        isLocalOutputVolumeActive ? localMuted : muted
    }

    var activeVolumeText: String {
        activeMuted ? "Mute" : "\(Int(activeVolume.rounded()))%"
    }

    var activeVolumeSymbol: String {
        if activeMuted { return "speaker.slash.fill" }
        if macAudio.isHeadphonesSelected && isLocalOutputVolumeActive { return "headphones" }
        if activeVolume <= 0 { return "speaker.fill" }
        return "speaker.wave.2.fill"
    }

    var beamQuickLabel: String {
        if !online { return "Beam Offline" }
        return muted ? "Beam Mute" : "Beam \(Int(volume.rounded()))%"
    }

    var volumeHintText: String {
        if isLocalOutputVolumeActive {
            return "\(macAudio.defaultShortName) · Volume keys control \(macAudio.defaultShortName) natively"
        }
        return "Volume keys & knob: 1% step (⌥⇧ 5%) · Sonos Beam"
    }

    var activeTrayOutputKind: BeamTrayOutputKind {
        if isLocalOutputVolumeActive {
            return macAudio.isHeadphonesSelected ? .headphones : .speakers
        }
        return .beam
    }

    var isLiveMixActive: Bool {
        pixelAudio.isStreaming || (link.activeRole == .host && link.peerOnline && link.peerRole == "client")
    }

    var linkModeHintText: String {
        if link.activeRole == .host {
            return link.hostOutputMode != "spdif"
                ? "Mixing \(link.peerName) + Pixel into selected output (\(link.activeOutDeviceShortName))"
                : "Pinned to USB SPDIF (Sonos Beam) regardless of Mac output"
        }
        if link.activeRole == .client {
            return link.blackHoleReady
                ? "Streaming via BlackHole → \(link.peerName)"
                : "Streaming Mac audio → \(link.peerName) · Install BlackHole for silent send"
        }
        return "Auto follows USB SPDIF · Follow Output routes Peer + Pixel to Headphones"
    }

    func sleepTimerMatches(_ target: String) -> Bool {
        let cur = sleepTimer.trimmingCharacters(in: .whitespacesAndNewlines)
        if target.isEmpty { return cur.isEmpty }
        guard !cur.isEmpty else { return false }
        let parts = cur.split(separator: ":").compactMap { Int($0) }
        guard parts.count == 3 else { return false }
        let totalMin = Double(parts[0] * 3600 + parts[1] * 60 + parts[2]) / 60.0
        switch target {
        case "00:15:00": return totalMin > 0 && totalMin <= 15.5
        case "00:30:00": return totalMin > 15.5 && totalMin <= 30.5
        case "01:00:00": return totalMin > 30.5
        default: return false
        }
    }

    var activePresetId: String {
        let b = Int(bass.rounded())
        let t = Int(treble.rounded())
        let h = Int(heightLevel.rounded())
        for p in presets {
            if p.bass == b && p.treble == t && p.height == h &&
               p.loudness == loudness && p.night == nightMode && p.speech == speechEnhancement {
                return p.id
            }
        }
        return ""
    }

    var localStreamIP: String {
        LocalLosslessStreamServer.localIP(forPeer: ip)
    }

    var connectionModeLabel: String {
        if !online { return "Offline" }
        return SonosDiscovery.isDirectLink(ip, directLinkCIDR: directLinkCIDR) ? "Direct Ethernet" : "Wi-Fi / LAN"
    }

    var liveBadgeText: String {
        if !online { return "Offline · Check Wi-Fi / Ethernet" }
        if !isTVSource && currentURI.contains(":18420/") {
            return "Stream Push · \(transportState.capitalized)"
        }
        return audioInLabel
    }

    var liveBadgeColor: Color {
        if !online { return BeamTheme.danger }
        if !isTVSource && currentURI.contains(":18420/") { return BeamTheme.cyan }
        if audioInLabel.contains("PCM") || audioInLabel.contains("Dolby") { return BeamTheme.green }
        return BeamTheme.orange
    }

    /// Wait required before the next automatic discovery: none for the first attempt, then
    /// 15 s, 30 s, 60 s, ... capped at 10 minutes.
    private var autoDiscoverGap: TimeInterval {
        if autoDiscoverAttempts <= 0 { return 0 }
        return min(15.0 * pow(2.0, Double(min(autoDiscoverAttempts - 1, 8))), 600.0)
    }

    private func networkPathChanged() {
        // NWPathMonitor reports the current path once right after start(); that is not a change.
        if !pathMonitorPrimed {
            pathMonitorPrimed = true
            return
        }
        autoDiscoverAttempts = 0
        if !online { refresh(full: false) }
    }

    /// `force` is the explicit Rescan (header button, status-bar menu): it runs at once, resets the
    /// backoff and may fall back to the TCP :1400 subnet sweep. Automatic calls (speaker offline
    /// during a poll) back off exponentially and use SSDP only, so an unplugged Beam or a laptop
    /// away from home no longer causes a sweep every 15-25 s. The one automatic sweep left is the
    /// first attempt while no speaker is configured at all (zero-config first launch).
    func discoverSpeaker(force: Bool = false) {
        if isDiscovering { return }
        if !force && Date().timeIntervalSince(lastAutoDiscover) < autoDiscoverGap { return }
        let sweepAllowed = force || (ip.isEmpty && autoDiscoverAttempts == 0)
        autoDiscoverAttempts = force ? 1 : min(autoDiscoverAttempts + 1, 64)
        isDiscovering = true
        lastAutoDiscover = Date()
        let previousIp = ip
        DispatchQueue.global(qos: .userInitiated).async { [weak self] in
            let result = SpeakerDiscovery.run(pin: nil, allowSweep: sweepAllowed)
            DispatchQueue.main.async {
                guard let self = self else { return }
                self.isDiscovering = false
                let cfg = MacAudioHelper.loadConfig()
                if let bip = cfg["beam_ip"] as? String, !bip.isEmpty {
                    self.ip = bip
                    self.client.ip = bip
                    if let br = cfg["beam_rincon"] as? String, !br.isEmpty { self.client.rincon = br }
                    // An unchanged address was polled a moment ago and found offline; the regular
                    // poll timer picks the speaker up again when it returns.
                    if force || bip != previousIp { self.refresh() }
                }
                // Automatic retries stay quiet; an explicit Rescan says why nothing changed.
                guard force else { return }
                if (result["error"] as? String) == "config_not_saved" {
                    self.showSpeakerError("Rescan found a speaker, but config.json could not be saved.")
                } else if ((result["count"] as? Int) ?? 0) == 0 {
                    self.showSpeakerError("No Sonos speaker answered on this network. Click the address in the header to enter its IP.")
                } else if result["pinned"] is NSNull {
                    self.showSpeakerError("The configured speaker did not answer; other Sonos speakers did. Enter an IP in the header to switch.")
                }
            }
        }
    }

    func refresh(full: Bool = true) {
        if refreshInFlight {
            pendingRefreshFull = (pendingRefreshFull ?? false) || full
            return
        }
        refreshInFlight = true
        let currentClient = self.client
        SonosUPnPClient.pollQueue.async {
            let mac = MacAudioHelper.inspect()
            let box = SonosPollBox()

            if let zp = try? currentClient.get(path: "/status/zp"), SonosUPnPClient.isZonePlayerStatus(zp) {
                box.isOnline = true
                box.room = LanText.sanitize(SonosUPnPClient.xmlTag("ZoneName", in: zp), fallback: box.room)
                box.fw = SonosUPnPClient.xmlTag("SoftwareVersion", in: zp) ?? box.fw
                box.dsp = SonosUPnPClient.xmlTag("DspVersion", in: zp) ?? box.dsp
                if let uid = SonosUPnPClient.xmlTag("LocalUID", in: zp), !uid.isEmpty {
                    if currentClient.rincon != uid {
                        currentClient.rincon = uid
                        MacAudioHelper.updateConfig { cfg in
                            if (cfg["beam_rincon"] as? String) != uid { cfg["beam_rincon"] = uid }
                        }
                    }
                }
                if let htStr = SonosUPnPClient.xmlTag("HTAudioInCode", in: zp), let htCode = Int(htStr) {
                    box.htLabel = SonosUPnPClient.decodeHTAudioIn(htCode)
                }

                // Execute SOAP queries in parallel (drops full-poll latency from ~350 ms to <40 ms)
                let q = SonosUPnPClient.pollQueryQueue
                let group = DispatchGroup()
                func query(_ work: @escaping () -> Void) {
                    group.enter()
                    q.addOperation {
                        defer { group.leave() }
                        work()
                    }
                }

                query {
                    if let v = try? currentClient.soap(path: "/MediaRenderer/RenderingControl/Control", service: "RenderingControl", action: "GetVolume", body: "<InstanceID>0</InstanceID><Channel>Master</Channel>"),
                       let vi = Int(SonosUPnPClient.xmlTag("CurrentVolume", in: v) ?? "") {
                        box.update { $0.vol = vi }
                    }
                }
                query {
                    if let m = try? currentClient.soap(path: "/MediaRenderer/RenderingControl/Control", service: "RenderingControl", action: "GetMute", body: "<InstanceID>0</InstanceID><Channel>Master</Channel>") {
                        let mutedVal = SonosUPnPClient.xmlTag("CurrentMute", in: m) == "1"
                        box.update { $0.isMuted = mutedVal }
                    }
                }
                if full {
                    query {
                        if let ti = try? currentClient.soap(path: "/MediaRenderer/AVTransport/Control", service: "AVTransport", action: "GetTransportInfo", body: "<InstanceID>0</InstanceID>"),
                           let st = SonosUPnPClient.xmlTag("CurrentTransportState", in: ti) {
                            box.update { $0.tState = st }
                        }
                    }
                    query {
                        if let mi = try? currentClient.soap(path: "/MediaRenderer/AVTransport/Control", service: "AVTransport", action: "GetMediaInfo", body: "<InstanceID>0</InstanceID>") {
                            let curUri = SonosUPnPClient.xmlTag("CurrentURI", in: mi) ?? ""
                            box.update {
                                $0.uri = curUri
                                $0.isTV = curUri.hasPrefix("x-sonos-htastream:")
                            }
                        }
                    }
                    query {
                        if let sl = try? currentClient.soap(path: "/MediaRenderer/AVTransport/Control", service: "AVTransport", action: "GetRemainingSleepTimerDuration", body: "<InstanceID>0</InstanceID>") {
                            let rem = SonosUPnPClient.xmlTag("RemainingSleepTimerDuration", in: sl) ?? ""
                            box.update { $0.sleepRem = rem }
                        }
                    }
                    query {
                        if let bx = try? currentClient.soap(path: "/MediaRenderer/RenderingControl/Control", service: "RenderingControl", action: "GetBass", body: "<InstanceID>0</InstanceID>"),
                           let bi = Int(SonosUPnPClient.xmlTag("CurrentBass", in: bx) ?? "") {
                            box.update { $0.bass = bi }
                        }
                    }
                    query {
                        if let tx = try? currentClient.soap(path: "/MediaRenderer/RenderingControl/Control", service: "RenderingControl", action: "GetTreble", body: "<InstanceID>0</InstanceID>"),
                           let ti = Int(SonosUPnPClient.xmlTag("CurrentTreble", in: tx) ?? "") {
                            box.update { $0.treble = ti }
                        }
                    }
                    query {
                        if let lx = try? currentClient.soap(path: "/MediaRenderer/RenderingControl/Control", service: "RenderingControl", action: "GetLoudness", body: "<InstanceID>0</InstanceID><Channel>Master</Channel>") {
                            let v = SonosUPnPClient.xmlTag("CurrentLoudness", in: lx) == "1"
                            box.update { $0.loudness = v }
                        }
                    }
                    query {
                        if let eq = try? currentClient.soap(path: "/MediaRenderer/RenderingControl/Control", service: "RenderingControl", action: "GetEQ", body: "<InstanceID>0</InstanceID><EQType>AudioDelay</EQType>"),
                           let v = Int(SonosUPnPClient.xmlTag("CurrentValue", in: eq) ?? "") {
                            box.update { $0.dialogSync = v }
                        }
                    }
                    query {
                        if let eq = try? currentClient.soap(path: "/MediaRenderer/RenderingControl/Control", service: "RenderingControl", action: "GetEQ", body: "<InstanceID>0</InstanceID><EQType>NightMode</EQType>") {
                            let v = SonosUPnPClient.xmlTag("CurrentValue", in: eq) == "1"
                            box.update { $0.night = v }
                        }
                    }
                    query {
                        if let eq = try? currentClient.soap(path: "/MediaRenderer/RenderingControl/Control", service: "RenderingControl", action: "GetEQ", body: "<InstanceID>0</InstanceID><EQType>DialogLevel</EQType>") {
                            let v = SonosUPnPClient.xmlTag("CurrentValue", in: eq) == "1"
                            box.update { $0.speech = v }
                        }
                    }
                    query {
                        if let eq = try? currentClient.soap(path: "/MediaRenderer/RenderingControl/Control", service: "RenderingControl", action: "GetEQ", body: "<InstanceID>0</InstanceID><EQType>HeightChannelLevel</EQType>"),
                           let v = Int(SonosUPnPClient.xmlTag("CurrentValue", in: eq) ?? "") {
                            box.update { $0.height = v }
                        }
                    }
                    query {
                        if let ld = try? currentClient.soap(path: "/DeviceProperties/Control", service: "DeviceProperties", action: "GetLEDState") {
                            let v = SonosUPnPClient.xmlTag("CurrentLEDState", in: ld) == "On"
                            box.update { $0.led = v }
                        }
                    }
                    query {
                        if let bl = try? currentClient.soap(path: "/DeviceProperties/Control", service: "DeviceProperties", action: "GetButtonLockState") {
                            let v = SonosUPnPClient.xmlTag("CurrentButtonLockState", in: bl) == "On"
                            box.update { $0.btnLock = v }
                        }
                    }
                    query {
                        if let ap = try? currentClient.soap(path: "/DeviceProperties/Control", service: "DeviceProperties", action: "GetAutoplayRoomUUID", body: "<Source>TV</Source>") {
                            let v = !(SonosUPnPClient.xmlTag("RoomUUID", in: ap) ?? "").isEmpty
                            box.update { $0.autoplay = v }
                        }
                    }
                    query {
                        if let ir = try? currentClient.soap(path: "/HTControl/Control", service: "HTControl", action: "GetIRRepeaterState") {
                            let v = SonosUPnPClient.xmlTag("CurrentIRRepeaterState", in: ir) == "On"
                            box.update { $0.irRep = v }
                        }
                    }
                    query {
                        if let il = try? currentClient.soap(path: "/HTControl/Control", service: "HTControl", action: "GetLEDFeedbackState") {
                            let v = SonosUPnPClient.xmlTag("LEDFeedbackState", in: il) == "On"
                            box.update { $0.irLed = v }
                        }
                    }
                }
                group.wait()
            }

            DispatchQueue.main.async {
                self.refreshInFlight = false
                defer {
                    if let nextFull = self.pendingRefreshFull {
                        self.pendingRefreshFull = nil
                        self.refresh(full: nextFull)
                    }
                }
                let recentlyAdjusted = Date().timeIntervalSince(self.lastUserAdjust) < 1.5
                if self.macAudio != mac { self.macAudio = mac }
                self.handleHeadphoneStateChange(mac.isHeadphonesSelected)
                if !recentlyAdjusted {
                    if self.localVolume != Double(mac.defaultVolumePercent) { self.localVolume = Double(mac.defaultVolumePercent) }
                    if self.localMuted != mac.defaultMuted { self.localMuted = mac.defaultMuted }
                }
                self.linkEngine.notifyLocalHardware(hasSpdif: mac.spdifConnected)
                if self.isPanelOpen {
                    let snap = self.linkEngine.snapshot()
                    if self.link != snap { self.link = snap }
                    let pxSnap = self.pixelAudioBridge.snapshot()
                    if self.pixelAudio != pxSnap { self.pixelAudio = pxSnap }
                }
                if self.online != box.isOnline { self.online = box.isOnline }
                if box.isOnline {
                    self.autoDiscoverAttempts = 0
                    if !self.isRenaming && self.roomName != box.room {
                        self.roomName = box.room
                        MacAudioHelper.updateConfig { cfg in
                            if (cfg["beam_room"] as? String) != box.room { cfg["beam_room"] = box.room }
                        }
                    }
                    if self.firmware != box.fw { self.firmware = box.fw }
                    if self.dspVersion != box.dsp { self.dspVersion = box.dsp }
                    if self.audioInLabel != box.htLabel { self.audioInLabel = box.htLabel }
                    if !recentlyAdjusted {
                        if self.volume != Double(box.vol) { self.volume = Double(box.vol) }
                        if self.muted != box.isMuted { self.muted = box.isMuted }
                    }
                    if full {
                        if self.transportState != box.tState { self.transportState = box.tState }
                        if self.isTVSource != box.isTV { self.isTVSource = box.isTV }
                        if self.currentURI != box.uri { self.currentURI = box.uri }
                        let pushAct = (!box.isTV && box.uri.contains(":18420/"))
                        if self.isPushActive != pushAct { self.isPushActive = pushAct }
                        if !recentlyAdjusted {
                            if self.bass != Double(box.bass) { self.bass = Double(box.bass) }
                            if self.treble != Double(box.treble) { self.treble = Double(box.treble) }
                            if self.heightLevel != Double(box.height) { self.heightLevel = Double(box.height) }
                            if self.dialogSync != box.dialogSync { self.dialogSync = box.dialogSync }
                            if self.loudness != box.loudness { self.loudness = box.loudness }
                            if self.nightMode != box.night { self.nightMode = box.night }
                            if self.speechEnhancement != box.speech { self.speechEnhancement = box.speech }
                            if self.ledOn != box.led { self.ledOn = box.led }
                            if self.buttonsLocked != box.btnLock { self.buttonsLocked = box.btnLock }
                            if self.irRepeaterOn != box.irRep { self.irRepeaterOn = box.irRep }
                            if self.irLedFeedbackOn != box.irLed { self.irLedFeedbackOn = box.irLed }
                            if self.tvAutoplay != box.autoplay { self.tvAutoplay = box.autoplay }
                            if self.sleepTimer != box.sleepRem { self.sleepTimer = box.sleepRem }
                        }
                    }
                } else {
                    if self.audioInLabel != "Offline" { self.audioInLabel = "Offline" }
                    self.discoverSpeaker(force: false)
                }
                self.onStatusBarNeedsUpdate?()
                self.broadcastSseStatus()
            }
        }
    }

    func broadcastSseStatus(force: Bool = false) {
        guard let srv = agentServer else { return }
        let key = "\(online)|\(ip)|\(roomName)|\(Int(volume.rounded()))|\(muted)|\(audioInLabel)|\(isTVSource)|\(macAudio.defaultOutputName)|\(link.activeRole.rawValue)|\(link.peerOnline)|\(pixelAudio.isStreaming)|\(agentMcpEnabled)|\(Int(agentMaxVolume.rounded()))"
        if !force && key == lastSseBroadcastKey { return }
        lastSseBroadcastKey = key
        let json = srv.buildSseStatusJSON()
        // Returns at once: the writes run on the stream server's own SSE queue.
        streamServer.broadcastSseEvent("status", jsonData: json)
    }

    func setAgentMcpEnabled(_ on: Bool) {
        agentMcpEnabled = on
        MacAudioHelper.updateConfig { $0["agent_mcp_enabled"] = on }
        broadcastSseStatus(force: true)
    }

    func setAgentMaxVolume(_ v: Double) {
        let clamped = max(10, min(100, Int(v.rounded())))
        agentMaxVolume = Double(clamped)
        MacAudioHelper.updateConfig { $0["agent_max_volume"] = clamped }
    }

    func copyMcpConfig() {
        let snippet = BeamAgentServer.formatMcpClientConfig(client: "http")
        let pb = NSPasteboard.general
        pb.clearContents()
        pb.setString(snippet, forType: .string)
        copyMcpButtonText = "Copied!"
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.8) { [weak self] in
            self?.copyMcpButtonText = "Copy MCP Config"
        }
    }

    private func sendAsync(_ block: @escaping (SonosUPnPClient) -> Void) {
        let c = self.client
        DispatchQueue.global(qos: .userInitiated).async {
            block(c)
            DispatchQueue.main.async {
                self.onStatusBarNeedsUpdate?()
                self.broadcastSseStatus()
            }
        }
    }

    /// Runs speaker commands off the main thread. If one fails (UPnP fault, timeout, speaker
    /// offline) the failure is logged, `rollback` undoes the optimistic UI change on the main thread,
    /// `refreshAfter` re-reads the real state, and a short note names `what`.
    private func sendCommand(_ what: String, rollback: (() -> Void)? = nil, refreshAfter: Bool = false,
                             _ block: @escaping (SonosUPnPClient) throws -> Void) {
        sendAsync { [weak self] c in
            do {
                try block(c)
            } catch {
                let reason = SpeakerErrorLog.shared.record(what, error)
                DispatchQueue.main.async {
                    guard let self = self else { return }
                    rollback?()
                    self.showSpeakerError("Beam didn't accept \(what): \(reason)")
                    if refreshAfter { self.refresh(full: true) }
                }
            }
        }
    }

    private func showSpeakerError(_ message: String) {
        speakerError = message
        speakerErrorToken += 1
        let token = speakerErrorToken
        DispatchQueue.main.asyncAfter(deadline: .now() + 8) { [weak self] in
            guard let self = self, self.speakerErrorToken == token else { return }
            self.speakerError = ""
        }
    }

    // MARK: Volume & EQ

    func setActiveVolume(_ v: Double) {
        if isLocalOutputVolumeActive {
            setLocalVolume(v)
        } else {
            setVolume(v)
        }
    }

    func toggleActiveMute() {
        if isLocalOutputVolumeActive {
            toggleLocalMute()
        } else {
            toggleMute()
        }
    }

    func setLocalVolume(_ v: Double) {
        let target = max(0, min(100, Int(v.rounded())))
        localVolume = Double(target)
        lastUserAdjust = Date()
        onStatusBarNeedsUpdate?()
        localVolumeDebounce?.cancel()
        let work = DispatchWorkItem {
            DispatchQueue.global(qos: .userInitiated).async {
                MacAudioHelper.setDefaultOutputVolume(target)
            }
        }
        localVolumeDebounce = work
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.02, execute: work)
    }

    func toggleLocalMute() {
        localMuted.toggle()
        let m = localMuted
        lastUserAdjust = Date()
        onStatusBarNeedsUpdate?()
        DispatchQueue.global(qos: .userInitiated).async {
            MacAudioHelper.setDefaultOutputMute(m)
        }
    }

    func setVolume(_ v: Double) {
        volume = v
        lastUserAdjust = Date()
        onStatusBarNeedsUpdate?()
        let target = max(0, min(100, Int(v.rounded())))
        volumeDebounce?.cancel()
        let work = DispatchWorkItem { [weak self] in
            self?.sendCommand("Volume", refreshAfter: true) { c in
                _ = try c.soap(path: "/MediaRenderer/RenderingControl/Control", service: "RenderingControl", action: "SetVolume",
                               body: "<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredVolume>\(target)</DesiredVolume>")
            }
        }
        volumeDebounce = work
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.03, execute: work)
    }

    /// One volume-key press while the Beam is the active output (1% step, ⌥⇧ 5%), like Windows StepVolume.
    func stepBeamVolume(_ delta: Int) {
        if muted && delta > 0 { toggleMute() }
        setVolume(max(0, min(100, volume + Double(delta))))
    }

    func toggleMute() {
        muted.toggle()
        // A mute change by the user wins over a pending unmute from Auto-Mute on Sleep.
        mutedBySleep = false
        lastUserAdjust = Date()
        onStatusBarNeedsUpdate?()
        let m = muted ? 1 : 0
        sendCommand("Mute", rollback: { [weak self] in if self?.muted == (m == 1) { self?.muted = (m != 1) } }) { c in
            _ = try c.soap(path: "/MediaRenderer/RenderingControl/Control", service: "RenderingControl", action: "SetMute",
                           body: "<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredMute>\(m)</DesiredMute>")
        }
    }

    func rampVolume(to target: Int) {
        volume = Double(target)
        muted = false
        lastUserAdjust = Date()
        onStatusBarNeedsUpdate?()
        sendCommand("Volume ramp", refreshAfter: true) { c in
            // The ramp starts from zero, so unmuting after it (not before) is quiet.
            try c.soap(path: "/MediaRenderer/RenderingControl/Control", service: "RenderingControl", action: "RampToVolume",
                       body: "<InstanceID>0</InstanceID><Channel>Master</Channel><RampType>AUTOPLAY_RAMP_TYPE</RampType><DesiredVolume>\(target)</DesiredVolume><ResetVolumeAfter>0</ResetVolumeAfter><ProgramURI></ProgramURI>")
            try c.soap(path: "/MediaRenderer/RenderingControl/Control", service: "RenderingControl", action: "SetMute",
                       body: "<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredMute>0</DesiredMute>")
        }
    }

    func setBass(_ v: Double) {
        bass = v
        lastUserAdjust = Date()
        let target = Int(v.rounded())
        bassDebounce?.cancel()
        let work = DispatchWorkItem { [weak self] in
            self?.sendCommand("Bass", refreshAfter: true) { c in
                _ = try c.soap(path: "/MediaRenderer/RenderingControl/Control", service: "RenderingControl", action: "SetBass",
                               body: "<InstanceID>0</InstanceID><DesiredBass>\(target)</DesiredBass>")
            }
        }
        bassDebounce = work
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.05, execute: work)
    }

    func setTreble(_ v: Double) {
        treble = v
        lastUserAdjust = Date()
        let target = Int(v.rounded())
        trebleDebounce?.cancel()
        let work = DispatchWorkItem { [weak self] in
            self?.sendCommand("Treble", refreshAfter: true) { c in
                _ = try c.soap(path: "/MediaRenderer/RenderingControl/Control", service: "RenderingControl", action: "SetTreble",
                               body: "<InstanceID>0</InstanceID><DesiredTreble>\(target)</DesiredTreble>")
            }
        }
        trebleDebounce = work
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.05, execute: work)
    }

    func setHeight(_ v: Double) {
        heightLevel = v
        lastUserAdjust = Date()
        let target = Int(v.rounded())
        heightDebounce?.cancel()
        let work = DispatchWorkItem { [weak self] in
            self?.sendCommand("Height", refreshAfter: true) { c in
                _ = try c.soap(path: "/MediaRenderer/RenderingControl/Control", service: "RenderingControl", action: "SetEQ",
                               body: "<InstanceID>0</InstanceID><EQType>HeightChannelLevel</EQType><DesiredValue>\(target)</DesiredValue>")
            }
        }
        heightDebounce = work
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.05, execute: work)
    }

    func setDialogSync(_ level: Int) {
        let prev = dialogSync
        dialogSync = level
        lastUserAdjust = Date()
        sendCommand("Dialog Sync", rollback: { [weak self] in if self?.dialogSync == level { self?.dialogSync = prev } }) { c in
            _ = try c.soap(path: "/MediaRenderer/RenderingControl/Control", service: "RenderingControl", action: "SetEQ",
                           body: "<InstanceID>0</InstanceID><EQType>AudioDelay</EQType><DesiredValue>\(level)</DesiredValue>")
        }
    }

    func setLoudness(_ on: Bool) {
        loudness = on
        lastUserAdjust = Date()
        sendCommand("Loudness", rollback: { [weak self] in if self?.loudness == on { self?.loudness = !on } }) { c in
            _ = try c.soap(path: "/MediaRenderer/RenderingControl/Control", service: "RenderingControl", action: "SetLoudness",
                           body: "<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredLoudness>\(on ? 1 : 0)</DesiredLoudness>")
        }
    }

    func setNightMode(_ on: Bool) {
        nightMode = on
        lastUserAdjust = Date()
        sendCommand("Night Mode", rollback: { [weak self] in if self?.nightMode == on { self?.nightMode = !on } }) { c in
            _ = try c.soap(path: "/MediaRenderer/RenderingControl/Control", service: "RenderingControl", action: "SetEQ",
                           body: "<InstanceID>0</InstanceID><EQType>NightMode</EQType><DesiredValue>\(on ? 1 : 0)</DesiredValue>")
        }
    }

    func setSpeech(_ on: Bool) {
        speechEnhancement = on
        lastUserAdjust = Date()
        sendCommand("Speech Enhancement", rollback: { [weak self] in if self?.speechEnhancement == on { self?.speechEnhancement = !on } }) { c in
            _ = try c.soap(path: "/MediaRenderer/RenderingControl/Control", service: "RenderingControl", action: "SetEQ",
                           body: "<InstanceID>0</InstanceID><EQType>DialogLevel</EQType><DesiredValue>\(on ? 1 : 0)</DesiredValue>")
        }
    }

    func applyPreset(_ p: EQPreset) {
        bass = Double(p.bass)
        treble = Double(p.treble)
        heightLevel = Double(p.height)
        loudness = p.loudness
        nightMode = p.night
        speechEnhancement = p.speech
        lastUserAdjust = Date()
        statusNote = p.name
        sendCommand("the \(p.name) preset", refreshAfter: true) { c in
            try c.soap(path: "/MediaRenderer/RenderingControl/Control", service: "RenderingControl", action: "SetBass", body: "<InstanceID>0</InstanceID><DesiredBass>\(p.bass)</DesiredBass>")
            try c.soap(path: "/MediaRenderer/RenderingControl/Control", service: "RenderingControl", action: "SetTreble", body: "<InstanceID>0</InstanceID><DesiredTreble>\(p.treble)</DesiredTreble>")
            try c.soap(path: "/MediaRenderer/RenderingControl/Control", service: "RenderingControl", action: "SetLoudness", body: "<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredLoudness>\(p.loudness ? 1 : 0)</DesiredLoudness>")
            try c.soap(path: "/MediaRenderer/RenderingControl/Control", service: "RenderingControl", action: "SetEQ", body: "<InstanceID>0</InstanceID><EQType>HeightChannelLevel</EQType><DesiredValue>\(p.height)</DesiredValue>")
            try c.soap(path: "/MediaRenderer/RenderingControl/Control", service: "RenderingControl", action: "SetEQ", body: "<InstanceID>0</InstanceID><EQType>NightMode</EQType><DesiredValue>\(p.night ? 1 : 0)</DesiredValue>")
            try c.soap(path: "/MediaRenderer/RenderingControl/Control", service: "RenderingControl", action: "SetEQ", body: "<InstanceID>0</InstanceID><EQType>DialogLevel</EQType><DesiredValue>\(p.speech ? 1 : 0)</DesiredValue>")
        }
    }

    func setAutoReturnToOptical(_ on: Bool) {
        autoReturnToOptical = on
        MacAudioHelper.updateConfig { cfg in cfg["auto_return_optical"] = on }
    }

    nonisolated static let loginApprovalNote = "Allow Beam in Login Items to start it at login"

    func setLaunchAtLogin(_ on: Bool) {
        let error = MacAudioHelper.setLaunchAtLogin(on)
        reloadLaunchAtLogin()
        if let error = error {
            setLaunchAtLoginNote("Launch at Login: \(error)")
        }
    }

    /// Re-reads the real login-item state, e.g. after the user approved Beam in System Settings.
    func reloadLaunchAtLogin() {
        let state = MacAudioHelper.launchAtLoginState()
        let on = state != .disabled
        if launchAtLogin != on { launchAtLogin = on }
        setLaunchAtLoginNote(state == .requiresApproval ? Self.loginApprovalNote : "")
    }

    private func setLaunchAtLoginNote(_ note: String) {
        guard note != launchAtLoginNote else { return }
        launchAtLoginNote = note
        onLayoutSizeChanged?()
    }

    func commitManualIp() {
        let trimmed = ipDraft.trimmingCharacters(in: .whitespacesAndNewlines)
        isEditingIp = false
        guard !trimmed.isEmpty, trimmed != ip else { return }
        ip = trimmed
        client.ip = trimmed
        MacAudioHelper.updateConfig { cfg in cfg["beam_ip"] = trimmed }
        refresh(full: true)
    }

    // MARK: Local Lossless Ethernet Stream Push (AVTransport)

    func chooseAndPushFile() {
        onBeginFileDialog?()
        let panel = NSOpenPanel()
        panel.title = "Choose Lossless Audio File to Push Over Ethernet"
        panel.canChooseFiles = true
        panel.canChooseDirectories = false
        panel.allowsMultipleSelection = false
        var types: [UTType] = [.audio, .wav, .aiff, .mp3, .mpeg4Audio]
        if let flac = UTType(filenameExtension: "flac") { types.append(flac) }
        if let ogg = UTType(filenameExtension: "ogg") { types.append(ogg) }
        panel.allowedContentTypes = types
        let response = panel.runModal()
        onEndFileDialog?()
        if response == .OK, let url = panel.url {
            pushLocalFile(url: url)
        }
    }

    func pushLocalFile(url: URL) {
        guard FileManager.default.fileExists(atPath: url.path) else {
            pushStatusNote = "File not found"
            return
        }
        guard let streamURL = streamServer.registerFile(url: url, peerIP: ip) else {
            pushStatusNote = "Unsupported file type (FLAC/WAV/AIFF/M4A/MP3/OGG only)"
            return
        }
        let title = url.deletingPathExtension().lastPathComponent
        let ext = url.pathExtension.uppercased()
        pushedTitle = title
        pushedFormat = ext.isEmpty ? "PCM" : ext
        pushStatusNote = "Streaming \(ext)…"
        isPushActive = true
        pushStreamURI(streamURL, title: title, autoReturn: autoReturnToOptical)
    }

    func pushTTS(_ rawText: String) {
        let clean = rawText.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !clean.isEmpty else { return }
        pushStatusNote = "Synthesizing speech…"
        pushedTitle = "“\(clean.prefix(28))\(clean.count > 28 ? "…" : "")”"
        pushedFormat = "48k WAV"

        let targetPeerIP = self.ip
        DispatchQueue.global(qos: .userInitiated).async { [weak self] in
            guard let self = self else { return }
            // Per-user temp dir (not shared /tmp). The text never goes on argv: say reads it from
            // stdin ("-f -"), so agent-supplied text cannot be parsed as a say option.
            let tmpPath = FileManager.default.temporaryDirectory
                .appendingPathComponent("beam-tts-\(UUID().uuidString).wav").path
            let p = Process()
            p.executableURL = URL(fileURLWithPath: "/usr/bin/say")
            p.arguments = ["-r", "190", "-o", tmpPath, "--file-format=WAVE", "--data-format=LEI16@48000", "-f", "-"]
            let stdin = Pipe()
            p.standardInput = stdin
            // If say exits early, a write must fail with EPIPE instead of raising SIGPIPE in the app.
            _ = fcntl(stdin.fileHandleForWriting.fileDescriptor, F_SETNOSIGPIPE, 1)
            if (try? p.run()) != nil {
                try? stdin.fileHandleForWriting.write(contentsOf: Data(clean.utf8))
                try? stdin.fileHandleForWriting.close()
                p.waitUntilExit()
            }
            if let data = try? Data(contentsOf: URL(fileURLWithPath: tmpPath)) {
                try? FileManager.default.removeItem(atPath: tmpPath)
                let streamURL = self.streamServer.registerData(data, peerIP: targetPeerIP, ext: "wav", mime: "audio/wav")
                DispatchQueue.main.async {
                    self.isPushActive = true
                    self.pushStatusNote = "Speaking on \(self.roomName)…"
                    self.pushStreamURI(streamURL, title: "Announcement", autoReturn: true)
                }
            } else {
                try? FileManager.default.removeItem(atPath: tmpPath)
                DispatchQueue.main.async { self.pushStatusNote = "TTS render failed" }
            }
        }
    }

    func pushChime() {
        let wav = LocalLosslessStreamServer.synthesizeChimeWAV()
        let streamURL = streamServer.registerData(wav, peerIP: ip, ext: "wav", mime: "audio/wav")
        pushedTitle = "Harmonic Chime"
        pushedFormat = "48k WAV"
        isPushActive = true
        pushStatusNote = "Playing chime…"
        pushStreamURI(streamURL, title: "Chime", autoReturn: true)
    }

    private func pushStreamURI(_ uri: String, title: String, autoReturn: Bool) {
        pushReturnWatcher?.invalidate()
        pushReturnWatcher = nil

        let escapedURI = SonosUPnPClient.xmlEscape(uri)
        let safeTitle = SonosUPnPClient.xmlEscape(title)
        let didl = SonosUPnPClient.xmlEscape(
            "<DIDL-Lite xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:upnp=\"urn:schemas-upnp-org:metadata-1-0/upnp/\" xmlns=\"urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/\"><item id=\"1\" parentID=\"0\" restricted=\"1\"><dc:title>\(safeTitle)</dc:title><upnp:class>object.item.audioItem.musicTrack</upnp:class></item></DIDL-Lite>"
        )

        sendCommand("Play", refreshAfter: true) { [weak self] c in
            try c.soap(path: "/MediaRenderer/AVTransport/Control", service: "AVTransport", action: "SetAVTransportURI",
                       body: "<InstanceID>0</InstanceID><CurrentURI>\(escapedURI)</CurrentURI><CurrentURIMetaData>\(didl)</CurrentURIMetaData>")
            try c.soap(path: "/MediaRenderer/AVTransport/Control", service: "AVTransport", action: "Play",
                       body: "<InstanceID>0</InstanceID><Speed>1</Speed>")
            DispatchQueue.main.async {
                self?.refresh()
                if autoReturn {
                    self?.startPushCompletionWatcher(expectedURI: uri)
                }
            }
        }
    }

    private func startPushCompletionWatcher(expectedURI: String) {
        pushReturnWatcher?.invalidate()
        var sawPlaying = false
        var ticks = 0
        pushReturnWatcher = Timer.scheduledTimer(withTimeInterval: 1.0, repeats: true) { [weak self] timer in
            guard let self = self else { timer.invalidate(); return }
            ticks += 1
            let c = self.client
            DispatchQueue.global(qos: .utility).async {
                guard let ti = try? c.soap(path: "/MediaRenderer/AVTransport/Control", service: "AVTransport", action: "GetTransportInfo", body: "<InstanceID>0</InstanceID>"),
                      let mi = try? c.soap(path: "/MediaRenderer/AVTransport/Control", service: "AVTransport", action: "GetMediaInfo", body: "<InstanceID>0</InstanceID>") else {
                    return
                }
                let st = SonosUPnPClient.xmlTag("CurrentTransportState", in: ti) ?? ""
                let cur = SonosUPnPClient.xmlTag("CurrentURI", in: mi) ?? ""
                if cur != expectedURI {
                    DispatchQueue.main.async { timer.invalidate() }
                    return
                }
                if st == "PLAYING" || st == "TRANSITIONING" {
                    sawPlaying = true
                } else if (sawPlaying && st == "STOPPED") || (ticks > 6 && st == "STOPPED") {
                    DispatchQueue.main.async {
                        timer.invalidate()
                        self.returnToOpticalTV()
                    }
                }
            }
        }
    }

    func togglePushPlayPause() {
        let act = (transportState == "PLAYING") ? "Pause" : "Play"
        let body = (act == "Play") ? "<InstanceID>0</InstanceID><Speed>1</Speed>" : "<InstanceID>0</InstanceID>"
        sendCommand("Play / Pause", refreshAfter: true) { [weak self] c in
            try c.soap(path: "/MediaRenderer/AVTransport/Control", service: "AVTransport", action: act, body: body)
            DispatchQueue.main.async { self?.refresh() }
        }
    }

    func returnToOpticalTV() {
        pushReturnWatcher?.invalidate()
        pushReturnWatcher = nil
        streamServer.revokeAllMedia()
        isPushActive = false
        pushStatusNote = "Returned to Optical TV"
        sendCommand("Optical TV input", refreshAfter: true) { [weak self] c in
            let uri = SonosUPnPClient.opticalURI(c.rincon)
            try c.soap(path: "/MediaRenderer/AVTransport/Control", service: "AVTransport", action: "SetAVTransportURI",
                       body: "<InstanceID>0</InstanceID><CurrentURI>\(uri)</CurrentURI><CurrentURIMetaData></CurrentURIMetaData>")
            try c.soap(path: "/MediaRenderer/AVTransport/Control", service: "AVTransport", action: "Play",
                       body: "<InstanceID>0</InstanceID><Speed>1</Speed>")
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.25) {
                self?.refresh()
            }
        }
    }

    // MARK: Hardware Stealth & Power

    func setLED(_ on: Bool) {
        ledOn = on
        lastUserAdjust = Date()
        sendCommand("Status LED", rollback: { [weak self] in if self?.ledOn == on { self?.ledOn = !on } }) { c in
            _ = try c.soap(path: "/DeviceProperties/Control", service: "DeviceProperties", action: "SetLEDState",
                           body: "<DesiredLEDState>\(on ? "On" : "Off")</DesiredLEDState>")
        }
    }

    func setButtonLock(_ locked: Bool) {
        buttonsLocked = locked
        lastUserAdjust = Date()
        sendCommand("Button Lock", rollback: { [weak self] in if self?.buttonsLocked == locked { self?.buttonsLocked = !locked } }) { c in
            _ = try c.soap(path: "/DeviceProperties/Control", service: "DeviceProperties", action: "SetButtonLockState",
                           body: "<DesiredButtonLockState>\(locked ? "On" : "Off")</DesiredButtonLockState>")
        }
    }

    func setIRRepeater(_ on: Bool) {
        irRepeaterOn = on
        lastUserAdjust = Date()
        sendCommand("IR Repeater", rollback: { [weak self] in if self?.irRepeaterOn == on { self?.irRepeaterOn = !on } }) { c in
            _ = try c.soap(path: "/HTControl/Control", service: "HTControl", action: "SetIRRepeaterState",
                           body: "<DesiredIRRepeaterState>\(on ? "On" : "Off")</DesiredIRRepeaterState>")
        }
    }

    func setIRLedFeedback(_ on: Bool) {
        irLedFeedbackOn = on
        lastUserAdjust = Date()
        sendCommand("IR LED Feedback", rollback: { [weak self] in if self?.irLedFeedbackOn == on { self?.irLedFeedbackOn = !on } }) { c in
            _ = try c.soap(path: "/HTControl/Control", service: "HTControl", action: "SetLEDFeedbackState",
                           body: "<LEDFeedbackState>\(on ? "On" : "Off")</LEDFeedbackState>")
        }
    }

    func setTVAutoplay(_ on: Bool) {
        tvAutoplay = on
        lastUserAdjust = Date()
        sendCommand("TV Autoplay", rollback: { [weak self] in if self?.tvAutoplay == on { self?.tvAutoplay = !on } }) { c in
            let uuid = on ? c.rincon : ""
            try c.soap(path: "/DeviceProperties/Control", service: "DeviceProperties", action: "SetAutoplayRoomUUID",
                       body: "<RoomUUID>\(SonosUPnPClient.xmlEscape(uuid))</RoomUUID><Source>TV</Source>")
        }
    }

    func setSleepTimer(_ duration: String) {
        let prev = sleepTimer
        sleepTimer = duration
        lastUserAdjust = Date()
        sendCommand("Sleep Timer", rollback: { [weak self] in if self?.sleepTimer == duration { self?.sleepTimer = prev } }) { c in
            _ = try c.soap(path: "/MediaRenderer/AVTransport/Control", service: "AVTransport", action: "ConfigureSleepTimer",
                           body: "<InstanceID>0</InstanceID><NewSleepTimerDuration>\(SonosUPnPClient.xmlEscape(duration))</NewSleepTimerDuration>")
        }
    }

    func setAutoMuteOnSleep(_ on: Bool) {
        autoMuteOnSleep = on
        if !on { mutedBySleep = false }
        MacAudioHelper.updateConfig { cfg in
            cfg["auto_mute_on_sleep"] = on
        }
    }

    /// `promptForAccess` is true only when the user flips the switch in the window, so an MCP/REST call
    /// never pops a system dialog.
    func setCaptureVolumeKeys(_ on: Bool, promptForAccess: Bool = false) {
        captureVolumeKeys = on
        MacAudioHelper.updateConfig { cfg in
            cfg["capture_volume_keys"] = on
        }
        updateVolumeKeyTap(promptForAccess: promptForAccess && on)
        DistributedNotificationCenter.default().postNotificationName(
            NSNotification.Name("us.thisness.beam.configChanged"),
            object: nil,
            userInfo: nil,
            deliverImmediately: true
        )
    }

    /// Installs or removes the volume-key event tap to match `captureVolumeKeys`.
    func updateVolumeKeyTap(promptForAccess: Bool) {
        var needsAccess = false
        if captureVolumeKeys {
            if !volumeKeyTap.isInstalled {
                let trusted = VolumeKeyTap.hasAccessibilityPermission(prompt: promptForAccess)
                needsAccess = !(trusted && volumeKeyTap.install())
            }
        } else {
            volumeKeyTap.uninstall()
        }
        if needsAccess != volumeKeysNeedAccess {
            volumeKeysNeedAccess = needsAccess
            onLayoutSizeChanged?()
        }
    }

    func openAccessibilitySettings() {
        if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility") {
            NSWorkspace.shared.open(url)
        }
    }

    // MARK: Auto-Mute on Sleep (twin of Windows OnPowerModeChanged)

    private func installSleepWakeObservers() {
        let ws = NSWorkspace.shared.notificationCenter
        sleepWakeObservers.append((ws, ws.addObserver(forName: NSWorkspace.willSleepNotification, object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated {
                guard let self = self else { return }
                self.handleSystemWillSleep()
            }
        }))
        sleepWakeObservers.append((ws, ws.addObserver(forName: NSWorkspace.didWakeNotification, object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated {
                guard let self = self else { return }
                self.handleSystemDidWake()
            }
        }))
        // The lock screen after wake: unmute only once the user is back, not while the Mac sits locked.
        let dist = DistributedNotificationCenter.default()
        sleepWakeObservers.append((dist, dist.addObserver(forName: NSNotification.Name("com.apple.screenIsLocked"), object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated {
                guard let self = self else { return }
                self.screenLocked = true
            }
        }))
        sleepWakeObservers.append((dist, dist.addObserver(forName: NSNotification.Name("com.apple.screenIsUnlocked"), object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated {
                guard let self = self else { return }
                self.handleScreenUnlocked()
            }
        }))
    }

    private func handleSystemWillSleep() {
        guard autoMuteOnSleep, online, !muted, !isLocalOutputVolumeActive else { return }
        mutedBySleep = true
        muted = true
        onStatusBarNeedsUpdate?()
        // Wait briefly so the SetMute leaves the Mac before the network goes down.
        let c = client
        let done = DispatchSemaphore(value: 0)
        DispatchQueue.global(qos: .userInitiated).async {
            do {
                _ = try c.soap(path: "/MediaRenderer/RenderingControl/Control", service: "RenderingControl", action: "SetMute",
                               body: "<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredMute>1</DesiredMute>")
            } catch {
                _ = SpeakerErrorLog.shared.record("Mute on sleep", error)
            }
            done.signal()
        }
        _ = done.wait(timeout: .now() + 1.5)
    }

    private func handleSystemDidWake() {
        // Let the lock screen and the network come up first.
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.5) { [weak self] in
            guard let self = self else { return }
            if self.mutedBySleep && !self.screenLocked {
                self.unmuteAfterSleep()
            } else {
                self.refresh(full: true)
            }
        }
    }

    private func handleScreenUnlocked() {
        screenLocked = false
        if mutedBySleep { unmuteAfterSleep() }
    }

    private func unmuteAfterSleep() {
        mutedBySleep = false
        muted = false
        lastUserAdjust = Date()
        onStatusBarNeedsUpdate?()
        sendCommand("Unmute after wake", rollback: { [weak self] in self?.muted = true }, refreshAfter: true) { c in
            _ = try c.soap(path: "/MediaRenderer/RenderingControl/Control", service: "RenderingControl", action: "SetMute",
                           body: "<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredMute>0</DesiredMute>")
        }
    }

    func commitRename() {
        let trimmed = renameDraft.trimmingCharacters(in: .whitespacesAndNewlines)
        isRenaming = false
        guard !trimmed.isEmpty, trimmed != roomName else { return }
        let prevName = roomName
        roomName = trimmed
        let escaped = SonosUPnPClient.xmlEscape(trimmed)
        sendCommand("the new room name", rollback: { [weak self] in if self?.roomName == trimmed { self?.roomName = prevName } }) { c in
            try c.soap(path: "/DeviceProperties/Control", service: "DeviceProperties", action: "SetZoneAttributes",
                       body: "<DesiredZoneName>\(escaped)</DesiredZoneName><DesiredIcon>x-rincon-roomicon:living</DesiredIcon><DesiredConfiguration>1</DesiredConfiguration>")
            MacAudioHelper.updateConfig { cfg in cfg["beam_room"] = trimmed }
            DispatchQueue.main.async { self.refresh() }
        }
    }

    func switchOutput(_ mode: String) {
        if mode == "tv" {
            if !macAudio.spdifConnected && link.peerHasSpdif {
                linkEngine.setMode(.auto, syncPeer: true)
                link = linkEngine.snapshot()
                if online && !isTVSource { returnToOpticalTV() }
                onStatusBarNeedsUpdate?()
                return
            }
            if !macAudio.spdifDeviceName.isEmpty {
                let spdifName = macAudio.spdifDeviceName
                let needOptical = online && !isTVSource
                DispatchQueue.global(qos: .userInitiated).async { [weak self] in
                    MacAudioHelper.switchMacOutput(spdifName, unmuteIfSafe: false)
                    self?.linkEngine.notifyDefaultOutputChanged()
                    DispatchQueue.main.async {
                        if needOptical { self?.returnToOpticalTV() }
                        else { self?.refresh() }
                    }
                }
                return
            }
        }
        if mode == "speakers", !macAudio.speakersDeviceName.isEmpty {
            let spkName = macAudio.speakersDeviceName
            DispatchQueue.global(qos: .userInitiated).async { [weak self] in
                MacAudioHelper.switchMacOutput(spkName, unmuteIfSafe: false)
                self?.linkEngine.notifyDefaultOutputChanged()
                DispatchQueue.main.async { self?.refresh() }
            }
            return
        }
        if mode == "headphones", !macAudio.headphonesDeviceName.isEmpty {
            let hpName = macAudio.headphonesDeviceName
            DispatchQueue.global(qos: .userInitiated).async { [weak self] in
                MacAudioHelper.switchMacOutput(hpName, unmuteIfSafe: true)
                self?.linkEngine.notifyDefaultOutputChanged()
                DispatchQueue.main.async { self?.refresh() }
            }
            return
        }
        // No such output on this Mac (no optical adapter, no headphones): say so instead of doing
        // nothing. "tv" still puts the speaker on its optical input.
        switch mode {
        case "tv":
            if online && !isTVSource { returnToOpticalTV() }
            showSpeakerError("No USB S/PDIF (optical) adapter is connected to this Mac, so its output was not changed.")
        case "headphones":
            showSpeakerError("No headphones are connected to this Mac.")
        case "speakers":
            showSpeakerError("No built-in or external speakers were found on this Mac.")
        default:
            break
        }
        refresh()
    }

    func switchOutputByName(_ name: String) {
        let isHp = MacAudioState.isHeadphoneName(name)
        let isSpdif = BeamLinkEngine.isSpdifName(name)
        let needOptical = isSpdif && online && !isTVSource
        DispatchQueue.global(qos: .userInitiated).async { [weak self] in
            MacAudioHelper.switchMacOutput(name, unmuteIfSafe: isHp)
            self?.linkEngine.notifyDefaultOutputChanged()
            DispatchQueue.main.async {
                if needOptical { self?.returnToOpticalTV() }
                else { self?.refresh() }
            }
        }
    }

    func toggleKeepAlive() {
        let spdifUID = macAudio.spdifConnected ? macAudio.spdifDeviceUID : ""
        DispatchQueue.global(qos: .userInitiated).async { [weak self] in
            let keepAlive = OpticalKeepAlive.shared
            var problem: String?
            if keepAlive.isActive {
                keepAlive.disable()
            } else {
                problem = keepAlive.enable(deviceUID: spdifUID)
            }
            DispatchQueue.main.async {
                if let problem = problem { self?.showSpeakerError("Optical keep-alive did not start: \(problem)") }
                self?.refresh()
            }
        }
    }

    /// Pins an output to a role (device_role_spdif / device_role_speakers / device_role_headphones in
    /// config.json) by CoreAudio UID, so it is used whatever its name. A device has one role: pinning
    /// removes it from the others. Headphones toggle (several pairs can be pinned). No restart needed.
    func pinDeviceRole(_ role: String, uid: String) {
        guard !uid.isEmpty else { return }
        DispatchQueue.global(qos: .userInitiated).async { [weak self] in
            MacAudioHelper.updateConfig { cfg in
                func same(_ value: Any?) -> Bool { ((value as? String) ?? "").caseInsensitiveCompare(uid) == .orderedSame }
                var headphones = (cfg["device_role_headphones"] as? [String]) ?? []
                let wasHeadphones = headphones.contains { same($0) }
                if same(cfg["device_role_spdif"]) { cfg["device_role_spdif"] = "" }
                if same(cfg["device_role_speakers"]) { cfg["device_role_speakers"] = "" }
                headphones.removeAll { same($0) }
                switch role {
                case DeviceRolePolicy.spdif: cfg["device_role_spdif"] = uid
                case DeviceRolePolicy.speakers: cfg["device_role_speakers"] = uid
                case DeviceRolePolicy.headphones: if !wasHeadphones { headphones.append(uid) }
                default: break
                }
                cfg["device_role_headphones"] = headphones
            }
            DeviceRoles.invalidate()
            DispatchQueue.main.async { self?.refresh(full: true) }
        }
    }

    /// Clears every pinned device role, so all roles are detected by name again.
    func clearDeviceRoles() {
        DispatchQueue.global(qos: .userInitiated).async { [weak self] in
            MacAudioHelper.updateConfig { cfg in
                cfg["device_role_spdif"] = ""
                cfg["device_role_speakers"] = ""
                cfg["device_role_headphones"] = [String]()
            }
            DeviceRoles.invalidate()
            DispatchQueue.main.async { self?.refresh(full: true) }
        }
    }

    // MARK: BeamLink Controls

    func setLinkMode(_ mode: BeamLinkMode) {
        if wasHeadphonesSelected {
            suppressAutoPullUntilHeadphoneChange = true
            autoPulledHeadphones = false
        }
        linkEngine.setMode(mode, syncPeer: true)
        link = linkEngine.snapshot()
        onStatusBarNeedsUpdate?()
    }

    func setHostOutputMode(_ mode: String) {
        if wasHeadphonesSelected && (mode == "spdif" || mode == "beam") {
            suppressAutoPullUntilHeadphoneChange = true
            autoPulledHeadphones = false
        }
        linkEngine.setHostOutputMode(mode)
        link = linkEngine.snapshot()
        pixelAudio = pixelAudioBridge.snapshot()
        onStatusBarNeedsUpdate?()
    }

    func pullPeerToHeadphones() {
        suppressAutoPullUntilHeadphoneChange = false
        linkEngine.setHostOutputMode("follow")
        linkEngine.setMode(.host, syncPeer: true)
        link = linkEngine.snapshot()
        onStatusBarNeedsUpdate?()
    }

    func swapLinkRoles() {
        if wasHeadphonesSelected {
            suppressAutoPullUntilHeadphoneChange = true
            autoPulledHeadphones = false
        }
        linkEngine.swapRoles()
        link = linkEngine.snapshot()
        onStatusBarNeedsUpdate?()
    }

    func setAutoPullHeadphones(_ enabled: Bool) {
        guard autoPullHeadphones != enabled else { return }
        autoPullHeadphones = enabled
        MacAudioHelper.updateConfig { $0["link_auto_pull_headphones"] = enabled }
        if enabled {
            suppressAutoPullUntilHeadphoneChange = false
            autoPullConsumedForCurrentPlug = false
            evaluateHeadphoneAutomation(isTransition: false)
        } else {
            autoPulledHeadphones = false
        }
        broadcastSseStatus(force: true)
    }

    func toggleAutoPullHeadphones() { setAutoPullHeadphones(!autoPullHeadphones) }

    func setAutoPixelOnHeadphones(_ enabled: Bool) {
        guard autoPixelOnHeadphones != enabled else { return }
        autoPixelOnHeadphones = enabled
        MacAudioHelper.updateConfig { $0["pixel_auto_on_headphones"] = enabled }
        if enabled {
            suppressAutoPixelUntilHeadphoneChange = false
            autoPixelAttemptedThisSession = false
            evaluateHeadphoneAutomation(isTransition: false)
        } else {
            autoStartedPixelForHeadphones = false
        }
        broadcastSseStatus(force: true)
    }

    func toggleAutoPixelOnHeadphones() { setAutoPixelOnHeadphones(!autoPixelOnHeadphones) }

    private func handleHeadphoneStateChange(_ nowSelected: Bool) {
        guard nowSelected != wasHeadphonesSelected else { return }
        wasHeadphonesSelected = nowSelected
        suppressAutoPullUntilHeadphoneChange = false
        suppressAutoPixelUntilHeadphoneChange = false
        autoPullConsumedForCurrentPlug = false
        autoPixelAttemptedThisSession = false

        if nowSelected {
            evaluateHeadphoneAutomation(isTransition: true)
        } else {
            if autoStartedPixelForHeadphones {
                autoStartedPixelForHeadphones = false
                let px = pixelAudioBridge.snapshot()
                if px.isStreaming || px.isConnecting {
                    pixelAudioBridge.stop()
                    pixelAudio = pixelAudioBridge.snapshot()
                }
            }
            if autoPulledHeadphones {
                autoPulledHeadphones = false
                let curLink = linkEngine.snapshot()
                if hostOutputBeforeAutoPull == "spdif" && curLink.hostOutputMode == "follow" {
                    linkEngine.setHostOutputMode("spdif")
                }
                if curLink.mode == .host && modeBeforeAutoPull != .host {
                    linkEngine.setMode(modeBeforeAutoPull, syncPeer: true)
                }
                link = linkEngine.snapshot()
            }
            onStatusBarNeedsUpdate?()
        }
    }

    private func evaluateHeadphoneAutomation(isTransition: Bool) {
        guard wasHeadphonesSelected else { return }

        if autoPullHeadphones && !suppressAutoPullUntilHeadphoneChange && !autoPullConsumedForCurrentPlug {
            let cur = linkEngine.snapshot()
            if cur.mode != .off {
                if cur.activeRole == .client && cur.peerOnline {
                    modeBeforeAutoPull = cur.mode
                    hostOutputBeforeAutoPull = cur.hostOutputMode
                    autoPulledHeadphones = true
                    autoPullConsumedForCurrentPlug = true
                    if cur.hostOutputMode != "follow" { linkEngine.setHostOutputMode("follow") }
                    linkEngine.setMode(.host, syncPeer: true)
                    link = linkEngine.snapshot()
                    onStatusBarNeedsUpdate?()
                } else if cur.activeRole == .host {
                    if cur.hostOutputMode == "spdif" {
                        modeBeforeAutoPull = cur.mode
                        hostOutputBeforeAutoPull = "spdif"
                        autoPulledHeadphones = true
                        linkEngine.setHostOutputMode("follow")
                        link = linkEngine.snapshot()
                        onStatusBarNeedsUpdate?()
                    }
                    if cur.peerOnline || isTransition {
                        autoPullConsumedForCurrentPlug = true
                    }
                }
            }
        }

        if autoPixelOnHeadphones && !suppressAutoPixelUntilHeadphoneChange && !autoPixelAttemptedThisSession {
            autoPixelAttemptedThisSession = true
            let px = pixelAudioBridge.snapshot()
            if !px.isStreaming && !px.isConnecting {
                autoStartedPixelForHeadphones = true
                pixelAudioBridge.start()
                pixelAudio = pixelAudioBridge.snapshot()
                onStatusBarNeedsUpdate?()
            }
        }
    }

    func setLinkBufferMs(_ ms: Int) {
        linkEngine.setTargetBufferMs(ms)
        link = linkEngine.snapshot()
    }

    func setLinkRemoteGain(_ gain: Double) {
        linkEngine.setRemoteGain(gain)
        link = linkEngine.snapshot()
    }

    func toggleLinkRemoteMute() {
        linkEngine.setRemoteMuted(!link.remoteMuted)
        link = linkEngine.snapshot()
    }

    // MARK: Native Android / Pixel Audio Pass-Through Controls

    func togglePixelAudio() {
        let stopping = pixelAudio.isStreaming || pixelAudio.isConnecting
        if stopping {
            autoStartedPixelForHeadphones = false
            if wasHeadphonesSelected { suppressAutoPixelUntilHeadphoneChange = true }
        } else {
            suppressAutoPixelUntilHeadphoneChange = false
        }
        pixelAudioBridge.toggle()
        pixelAudio = pixelAudioBridge.snapshot()
        onStatusBarNeedsUpdate?()
    }

    func setPixelGain(_ gain: Double) {
        pixelAudioBridge.setGain(gain)
        pixelAudio = pixelAudioBridge.snapshot()
    }

    func togglePixelMute() {
        pixelAudioBridge.setMuted(!pixelAudio.muted)
        pixelAudio = pixelAudioBridge.snapshot()
    }

    func setPixelBufferMs(_ ms: Int) {
        pixelAudioBridge.setTargetBufferMs(ms)
        pixelAudio = pixelAudioBridge.snapshot()
    }

    func togglePixelDup() {
        pixelAudioBridge.setDuplicateOnPixel(!pixelAudio.duplicateOnPixel)
        pixelAudio = pixelAudioBridge.snapshot()
    }
}

// MARK: - Unified Cross-Platform Controls (1:1 Match with Windows BeamWindow.xaml)

struct BeamSlider: View {
    @Binding var value: Double
    let range: ClosedRange<Double>
    let step: Double

    var body: some View {
        GeometryReader { geo in
            let w = max(1, geo.size.width)
            let thumbD: CGFloat = 15
            let usable = max(1, w - thumbD)
            let span = max(0.0001, range.upperBound - range.lowerBound)
            let norm = min(1, max(0, (value - range.lowerBound) / span))
            let fillW = thumbD / 2 + usable * CGFloat(norm)

            ZStack(alignment: .leading) {
                Capsule()
                    .fill(Color.white.opacity(0.18))
                    .frame(height: 4)
                Capsule()
                    .fill(BeamTheme.accentLight)
                    .frame(width: fillW, height: 4)
                ZStack {
                    Circle()
                        .fill(Color(red: 0x2A / 255.0, green: 0x2F / 255.0, blue: 0x3A / 255.0))
                        .overlay(Circle().strokeBorder(Color.white.opacity(0.38), lineWidth: 1))
                    Circle()
                        .fill(BeamTheme.accentLight)
                        .frame(width: 8, height: 8)
                }
                .frame(width: thumbD, height: thumbD)
                .offset(x: usable * CGFloat(norm))
            }
            .frame(height: 20)
            .contentShape(Rectangle())
            .gesture(
                DragGesture(minimumDistance: 0)
                    .onChanged { g in
                        let ratio = min(1, max(0, Double((g.location.x - thumbD / 2) / usable)))
                        let raw = range.lowerBound + ratio * span
                        let snapped = step > 0 ? (raw / step).rounded() * step : raw
                        let clamped = min(range.upperBound, max(range.lowerBound, snapped))
                        if abs(clamped - value) >= max(0.0001, step * 0.25) {
                            value = clamped
                        }
                    }
            )
        }
        .frame(height: 20)
    }
}

struct BeamToggleSwitch: View {
    @Binding var isOn: Bool

    var body: some View {
        Button {
            isOn.toggle()
        } label: {
            ZStack(alignment: isOn ? .trailing : .leading) {
                Capsule()
                    .fill(isOn ? BeamTheme.accent : Color.white.opacity(0.16))
                    .overlay(
                        Capsule().strokeBorder(isOn ? BeamTheme.accentLight : Color.white.opacity(0.21), lineWidth: 1)
                    )
                    .frame(width: 34, height: 18)
                Circle()
                    .fill(isOn ? Color.white : Color(red: 0xE5 / 255.0, green: 0xE9 / 255.0, blue: 0xF0 / 255.0))
                    .frame(width: 12, height: 12)
                    .padding(.horizontal, 3)
            }
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
    }
}

// MARK: - Unified Dark Control Center Panel View (1:1 Match with Windows BeamWin)

struct BeamControlCenterView: View {
    @ObservedObject var vm: BeamViewModel

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            headerRow
            if !vm.configProblem.isEmpty {
                configProblemBanner
            }
            if !vm.listenerProblem.isEmpty {
                listenerProblemBanner
            }
            if !vm.speakerError.isEmpty {
                speakerErrorBanner
            }
            outputRow
            volumeCard
            tabBar
            tabBody
            footerRow
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 13)
        .frame(width: 352)
        .fixedSize(horizontal: true, vertical: true)
        .foregroundStyle(BeamTheme.textPrimary)
        .background(
            RoundedRectangle(cornerRadius: 16, style: .continuous)
                .fill(BeamTheme.panelSurface)
        )
        .overlay(
            RoundedRectangle(cornerRadius: 16, style: .continuous)
                .strokeBorder(BeamTheme.panelBorder, lineWidth: 1)
        )
        .preferredColorScheme(.dark)
        .tint(BeamTheme.accent)
    }

    // MARK: 1. Header Row
    private var headerRow: some View {
        HStack(spacing: 10) {
            ZStack {
                Circle()
                    .fill(vm.online ? BeamTheme.accentSoft : BeamTheme.dangerSoft)
                    .frame(width: 34, height: 34)
                Image(systemName: vm.muted ? "speaker.slash.fill" : "hifispeaker.fill")
                    .font(.system(size: 14.5, weight: .semibold))
                    .foregroundStyle(vm.online ? BeamTheme.accentLight : BeamTheme.danger)
            }

            VStack(alignment: .leading, spacing: 2) {
                if vm.isRenaming {
                    HStack(spacing: 5) {
                        TextField("Speaker name", text: $vm.renameDraft)
                            .textFieldStyle(.plain)
                            .font(.system(size: 11.5))
                            .foregroundStyle(BeamTheme.textPrimary)
                            .padding(.horizontal, 7)
                            .padding(.vertical, 3.5)
                            .frame(width: 130)
                            .background(Color.black.opacity(0.24), in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                            .overlay(RoundedRectangle(cornerRadius: 7, style: .continuous).strokeBorder(Color.white.opacity(0.20), lineWidth: 1))
                            .onSubmit { vm.commitRename() }
                        Button { vm.commitRename() } label: {
                            Text("OK")
                                .font(.system(size: 10.5, weight: .semibold))
                                .padding(.horizontal, 8)
                                .padding(.vertical, 3.5)
                                .background(BeamTheme.accent, in: RoundedRectangle(cornerRadius: 6, style: .continuous))
                                .foregroundStyle(.white)
                        }
                        .buttonStyle(.plain)
                    }
                } else {
                    HStack(spacing: 5) {
                        Text(vm.roomName)
                            .font(.system(size: 14, weight: .semibold))
                            .foregroundStyle(BeamTheme.textPrimary)
                        Button {
                            vm.renameDraft = vm.roomName
                            vm.isRenaming = true
                        } label: {
                            Image(systemName: "pencil")
                                .font(.system(size: 9.5, weight: .medium))
                                .foregroundStyle(BeamTheme.textSecondary)
                        }
                        .buttonStyle(.plain)
                        .help("Rename speaker")
                    }
                }

                if vm.isEditingIp {
                    HStack(spacing: 5) {
                        TextField("192.168.1.50", text: $vm.ipDraft)
                            .textFieldStyle(.plain)
                            .font(.system(size: 11, design: .monospaced))
                            .foregroundStyle(BeamTheme.textPrimary)
                            .padding(.horizontal, 7)
                            .padding(.vertical, 3)
                            .frame(width: 125)
                            .background(Color.black.opacity(0.24), in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                            .overlay(RoundedRectangle(cornerRadius: 7, style: .continuous).strokeBorder(Color.white.opacity(0.20), lineWidth: 1))
                            .onSubmit { vm.commitManualIp() }
                        Button { vm.commitManualIp() } label: {
                            Text("Set")
                                .font(.system(size: 10, weight: .semibold))
                                .padding(.horizontal, 7)
                                .padding(.vertical, 3)
                                .background(BeamTheme.accent, in: RoundedRectangle(cornerRadius: 6, style: .continuous))
                                .foregroundStyle(.white)
                        }
                        .buttonStyle(.plain)
                    }
                } else {
                    Button {
                        vm.ipDraft = vm.ip
                        vm.isEditingIp = true
                    } label: {
                        HStack(spacing: 5) {
                            Circle()
                                .fill(vm.liveBadgeColor)
                                .frame(width: 7, height: 7)
                            Text(vm.ip.isEmpty ? "Discovering Sonos Beam…" : "\(vm.liveBadgeText) · \(vm.ip)")
                                .font(.system(size: 10.5))
                                .foregroundStyle(BeamTheme.textSecondary)
                                .lineLimit(1)
                        }
                    }
                    .buttonStyle(.plain)
                    .help("Click to set Beam IP manually")
                }
            }
            Spacer()
            Button {
                if vm.online { vm.refresh() } else { vm.discoverSpeaker(force: true) }
            } label: {
                Image(systemName: vm.online ? "arrow.clockwise" : "antenna.radiowaves.left.and.right")
                    .font(.system(size: 11, weight: .medium))
                    .foregroundStyle(BeamTheme.textPrimary)
                    .frame(width: 26, height: 26)
            }
            .buttonStyle(.plain)
            .background(BeamTheme.pillBg, in: Circle())
            .help(vm.online ? "Refresh state" : "Scan Wi-Fi & Ethernet for Beam")
        }
    }

    // Shown while config.json cannot be parsed or read, because nothing is saved then.
    private var configProblemBanner: some View {
        Text(vm.configProblem)
            .font(.system(size: 10.5))
            .foregroundStyle(BeamTheme.danger)
            .fixedSize(horizontal: false, vertical: true)
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(.horizontal, 8)
            .padding(.vertical, 6)
            .background(BeamTheme.dangerSoft, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
            .help(vm.configProblem)
    }

    // Shown for 8 s after the speaker refused or missed a command from this window (the control was put back),
    // or after a Rescan, output switch or keep-alive toggle could not do what was asked.
    private var speakerErrorBanner: some View {
        Text(vm.speakerError)
            .font(.system(size: 10.5))
            .foregroundStyle(BeamTheme.danger)
            .fixedSize(horizontal: false, vertical: true)
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(.horizontal, 8)
            .padding(.vertical, 6)
            .background(BeamTheme.dangerSoft, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
            .help(vm.speakerError)
    }

    // Shown while another program holds port 18420 (MCP, REST, phone control and media push are off).
    private var listenerProblemBanner: some View {
        Text(vm.listenerProblem)
            .font(.system(size: 10.5))
            .foregroundStyle(BeamTheme.danger)
            .fixedSize(horizontal: false, vertical: true)
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(.horizontal, 8)
            .padding(.vertical, 6)
            .background(BeamTheme.dangerSoft, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
            .help(vm.listenerProblem)
    }

    // MARK: 2. Output Capsule Row
    private var outputRow: some View {
        HStack(spacing: 5) {
            HStack(spacing: 3) {
                outputPill("Beam", icon: "hifispeaker.fill", active: vm.isBeamSelectedOnMac) { vm.switchOutput("tv") }
                    .help(vm.macAudio.spdifConnected ? "Route Mac to Sonos Beam (\(vm.macAudio.spdifDeviceName))" : "Route Mac via BeamLink to \(vm.link.peerName) → Sonos Beam")
                outputPill("Mac", icon: "laptopcomputer", active: vm.macAudio.isSpeakersSelected) { vm.switchOutput("speakers") }
                    .help("Switch output to \(vm.macAudio.speakersDeviceName)")
                if vm.macAudio.hasHeadphones {
                    outputPill("Phones", icon: "headphones", active: vm.macAudio.isHeadphonesSelected) { vm.switchOutput("headphones") }
                        .help("Switch Mac + \(vm.link.peerName) + Pixel output to \(vm.macAudio.headphonesDeviceName)")
                }
            }
            .padding(3)
            .background(BeamTheme.cardBg, in: RoundedRectangle(cornerRadius: 14, style: .continuous))

            Button { vm.onOpenOutputPicker?() } label: {
                Image(systemName: "chevron.down")
                    .font(.system(size: 9.5, weight: .semibold))
                    .foregroundStyle(BeamTheme.textSecondary)
                    .frame(width: 26, height: 28)
            }
            .buttonStyle(.plain)
            .background(BeamTheme.pillBg, in: Circle())
            .help("Choose any Mac audio output device (\(vm.link.peerName) + Pixel follow)")

            Button { vm.returnToOpticalTV() } label: {
                Image(systemName: "tv")
                    .font(.system(size: 11.5, weight: .medium))
                    .frame(width: 28, height: 28)
            }
            .buttonStyle(.plain)
            .background(vm.isTVSource ? BeamTheme.accentSoft : BeamTheme.pillBg, in: Circle())
            .foregroundStyle(vm.isTVSource ? BeamTheme.accentLight : BeamTheme.textPrimary)
            .help("Switch Beam to Optical TV input")

            Button { vm.toggleKeepAlive() } label: {
                Image(systemName: "wave.3.right")
                    .font(.system(size: 11.5, weight: .semibold))
                    .frame(width: 28, height: 28)
            }
            .buttonStyle(.plain)
            .background(vm.macAudio.keepAliveRunning ? BeamTheme.greenSoft : BeamTheme.pillBg, in: Circle())
            .foregroundStyle(vm.macAudio.keepAliveRunning ? BeamTheme.green : BeamTheme.textSecondary)
            .help(vm.macAudio.keepAliveRunning ? "Optical Keep-Alive ON (click to stop)" : "Optical Keep-Alive OFF (click to start)")
        }
    }

    private func outputPill(_ title: String, icon: String, active: Bool, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            HStack(spacing: 4) {
                Image(systemName: icon).font(.system(size: 10.5))
                Text(title).font(.system(size: 11, weight: .medium))
            }
            .padding(.horizontal, 6)
            .padding(.vertical, 5)
            .frame(maxWidth: .infinity)
            .background(active ? BeamTheme.accent : Color.clear, in: RoundedRectangle(cornerRadius: 11, style: .continuous))
            .foregroundStyle(active ? .white : BeamTheme.textPrimary)
        }
        .buttonStyle(.plain)
    }

    // MARK: 3. Context-Aware Volume Control Center Card
    private var volumeCard: some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack(spacing: 8) {
                Button { vm.toggleActiveMute() } label: {
                    Image(systemName: vm.activeVolumeSymbol)
                        .font(.system(size: 12, weight: .semibold))
                        .frame(width: 26, height: 26)
                        .foregroundStyle(vm.activeMuted ? BeamTheme.danger : BeamTheme.textPrimary)
                        .background(vm.activeMuted ? BeamTheme.dangerSoft : BeamTheme.pillBg, in: Circle())
                }
                .buttonStyle(.plain)
                .help("Toggle Mute")

                BeamSlider(
                    value: Binding(get: { vm.activeVolume }, set: { vm.setActiveVolume($0) }),
                    range: 0...100,
                    step: 1
                )

                Text(vm.activeVolumeText)
                    .font(.system(size: 11.5, weight: .semibold, design: .monospaced))
                    .frame(width: 38, alignment: .trailing)
                    .foregroundStyle(vm.activeMuted ? BeamTheme.danger : BeamTheme.textPrimary)

                if vm.isSonosVolumeActive {
                    Button { vm.rampVolume(to: max(12, Int(vm.volume.rounded()))) } label: {
                        Image(systemName: "chart.line.uptrend.xyaxis")
                            .font(.system(size: 10.5, weight: .medium))
                            .foregroundStyle(BeamTheme.textPrimary)
                            .frame(width: 24, height: 24)
                            .background(BeamTheme.pillBg, in: Circle())
                    }
                    .buttonStyle(.plain)
                    .help("Smooth hardware volume ramp")
                } else {
                    Button { vm.toggleMute() } label: {
                        Text(vm.beamQuickLabel)
                            .font(.system(size: 9.5, weight: .semibold, design: .monospaced))
                            .padding(.horizontal, 7)
                            .padding(.vertical, 3.5)
                            .background(vm.muted ? BeamTheme.dangerSoft : BeamTheme.pillBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                            .foregroundStyle(vm.muted ? BeamTheme.danger : BeamTheme.textPrimary)
                    }
                    .buttonStyle(.plain)
                    .help("Click to mute/unmute Sonos Beam")
                }
            }
            Text(vm.volumeHintText)
                .font(.system(size: 9.5))
                .foregroundStyle(BeamTheme.textSecondary)
                .lineLimit(1)
                .padding(.leading, 2)
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 9)
        .background(BeamTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
    }

    // MARK: 4. Segmented Tab Bar
    private var tabBar: some View {
        HStack(spacing: 3) {
            ForEach(BeamTab.allCases, id: \.self) { tab in
                Button {
                    vm.selectedTab = tab
                    if tab == .link {
                        vm.link = vm.linkEngine.snapshot()
                        vm.pixelAudio = vm.pixelAudioBridge.snapshot()
                    }
                    DispatchQueue.main.async { vm.onLayoutSizeChanged?() }
                } label: {
                    HStack(spacing: 4) {
                        Text(tab.rawValue)
                            .font(.system(size: 11, weight: .medium))
                        if tab == .link && (vm.link.mode != .off || vm.pixelAudio.isStreaming || vm.pixelAudio.isConnecting) {
                            Circle()
                                .fill((vm.link.peerOnline || vm.pixelAudio.isStreaming) ? BeamTheme.green : (vm.pixelAudio.isConnecting ? BeamTheme.cyan : (vm.link.activeRole == .host ? BeamTheme.orange : BeamTheme.textSecondary)))
                                .frame(width: 5.5, height: 5.5)
                        }
                    }
                    .frame(maxWidth: .infinity)
                    .padding(.vertical, 5)
                    .background(vm.selectedTab == tab ? BeamTheme.activeTabBg : Color.clear, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                    .foregroundStyle(vm.selectedTab == tab ? BeamTheme.textPrimary : BeamTheme.textSecondary)
                }
                .buttonStyle(.plain)
            }
        }
        .padding(3)
        .background(BeamTheme.cardBg, in: RoundedRectangle(cornerRadius: 13, style: .continuous))
    }

    // MARK: Active Tab Body
    @ViewBuilder
    private var tabBody: some View {
        switch vm.selectedTab {
        case .dsp:
            dspTabView
        case .link:
            linkTabView
        case .push:
            pushTabView
        case .hardware:
            hardwareTabView
        }
    }

    // MARK: 5A. Tab 1 — DSP & EQ
    private var dspTabView: some View {
        VStack(alignment: .leading, spacing: 9) {
            HStack(spacing: 4) {
                ForEach(vm.presets) { p in
                    let isActive = (vm.activePresetId == p.id)
                    Button { vm.applyPreset(p) } label: {
                        VStack(spacing: 2) {
                            Image(systemName: p.icon).font(.system(size: 11.5))
                            Text(p.name).font(.system(size: 9.5, weight: .medium))
                        }
                        .frame(maxWidth: .infinity)
                        .padding(.vertical, 6)
                        .background(isActive ? BeamTheme.accent : BeamTheme.pillBg, in: RoundedRectangle(cornerRadius: 9, style: .continuous))
                        .foregroundStyle(isActive ? .white : BeamTheme.textPrimary)
                    }
                    .buttonStyle(.plain)
                }
            }

            VStack(spacing: 5) {
                eqSliderRow("Bass", value: vm.bass, range: -10...10) { vm.setBass($0) }
                eqSliderRow("Treble", value: vm.treble, range: -10...10) { vm.setTreble($0) }
                eqSliderRow("Height", value: vm.heightLevel, range: -10...10) { vm.setHeight($0) }
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 8)
            .background(BeamTheme.cardBg, in: RoundedRectangle(cornerRadius: 11, style: .continuous))

            HStack(spacing: 8) {
                Text("Dialog Sync")
                    .font(.system(size: 11.5))
                    .foregroundStyle(BeamTheme.textSecondary)
                Spacer()
                HStack(spacing: 2) {
                    ForEach(0..<6, id: \.self) { step in
                        Button(step == 0 ? "0ms" : "+\(step)") { vm.setDialogSync(step) }
                            .buttonStyle(.plain)
                            .font(.system(size: 10, weight: .medium, design: .monospaced))
                            .padding(.horizontal, 7)
                            .padding(.vertical, 3)
                            .background(vm.dialogSync == step ? BeamTheme.accent : Color.clear, in: RoundedRectangle(cornerRadius: 9, style: .continuous))
                            .foregroundStyle(vm.dialogSync == step ? .white : BeamTheme.textSecondary)
                    }
                }
                .padding(2)
                .background(BeamTheme.cardBg, in: RoundedRectangle(cornerRadius: 11, style: .continuous))
            }

            HStack(spacing: 6) {
                togglePill("Loudness", icon: "dial.high", on: vm.loudness) { vm.setLoudness(!vm.loudness) }
                togglePill("Night", icon: "moon.fill", on: vm.nightMode) { vm.setNightMode(!vm.nightMode) }
                togglePill("Speech", icon: "waveform", on: vm.speechEnhancement) { vm.setSpeech(!vm.speechEnhancement) }
            }
        }
    }

    private func eqSliderRow(_ label: String, value: Double, range: ClosedRange<Double>, onChange: @escaping (Double) -> Void) -> some View {
        HStack(spacing: 8) {
            Text(label)
                .font(.system(size: 11.5))
                .foregroundStyle(BeamTheme.textPrimary)
                .frame(width: 44, alignment: .leading)
            BeamSlider(value: Binding(get: { value }, set: onChange), range: range, step: 1)
            Text(String(format: "%+d", Int(value.rounded())))
                .font(.system(size: 11, design: .monospaced))
                .frame(width: 28, alignment: .trailing)
                .foregroundStyle(BeamTheme.textSecondary)
        }
    }

    private func togglePill(_ title: String, icon: String, on: Bool, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            HStack(spacing: 4) {
                Image(systemName: icon).font(.system(size: 10.5))
                Text(title).font(.system(size: 11, weight: .medium))
            }
            .frame(maxWidth: .infinity)
            .padding(.vertical, 6.5)
            .background(on ? BeamTheme.accent : BeamTheme.pillBg, in: RoundedRectangle(cornerRadius: 9, style: .continuous))
            .foregroundStyle(on ? .white : BeamTheme.textPrimary)
        }
        .buttonStyle(.plain)
    }

    // MARK: 5B. Tab 2 — BeamLink Dual-Computer Live Audio Pass-Through
    private var linkTabView: some View {
        VStack(alignment: .leading, spacing: 9) {
            // Peer Status & Live Role Card
            VStack(alignment: .leading, spacing: 7) {
                HStack(spacing: 6) {
                    Circle()
                        .fill(vm.link.peerOnline ? BeamTheme.green : BeamTheme.orange)
                        .frame(width: 7, height: 7)
                    Text("Peer: \(vm.link.peerName)")
                        .font(.system(size: 11.5, weight: .semibold))
                    Spacer()
                    if vm.link.peerOnline {
                        Text(String(format: "%.1f ms · %@", vm.link.rttMs, vm.link.activeRouteLabel))
                            .font(.system(size: 9.5, design: .monospaced))
                            .foregroundStyle(BeamTheme.textSecondary)
                    } else {
                        Text(vm.link.activeRouteLabel)
                            .font(.system(size: 9.5, design: .monospaced))
                            .foregroundStyle(BeamTheme.textSecondary)
                    }
                }

                HStack(spacing: 6) {
                    let roleText: String = {
                        switch vm.link.activeRole {
                        case .host: return "PRIMARY · → \(vm.link.activeOutDeviceShortName)"
                        case .client: return "SECONDARY · → \(vm.link.peerName)"
                        case .idle: return vm.pixelAudio.isStreaming ? "LOCAL MIX · → \(vm.link.activeOutDeviceShortName)" : "STANDBY"
                        }
                    }()
                    let roleFg: Color = {
                        switch vm.link.activeRole {
                        case .host: return vm.link.isOutputtingToSpdif ? BeamTheme.green : BeamTheme.accentLight
                        case .client: return BeamTheme.cyan
                        case .idle: return vm.pixelAudio.isStreaming ? BeamTheme.accentLight : BeamTheme.textSecondary
                        }
                    }()
                    let roleBg: Color = {
                        switch vm.link.activeRole {
                        case .host: return vm.link.isOutputtingToSpdif ? BeamTheme.greenSoft : BeamTheme.accentSoft
                        case .client: return BeamTheme.cyanSoft
                        case .idle: return vm.pixelAudio.isStreaming ? BeamTheme.accentSoft : BeamTheme.pillBg
                        }
                    }()

                    Text(roleText)
                        .font(.system(size: 10, weight: .semibold))
                        .padding(.horizontal, 8)
                        .padding(.vertical, 3.5)
                        .background(roleBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                        .foregroundStyle(roleFg)

                    Spacer()

                    Button { vm.swapLinkRoles() } label: {
                        HStack(spacing: 4) {
                            Image(systemName: "arrow.left.arrow.right")
                                .font(.system(size: 9.5, weight: .semibold))
                            Text("Swap Roles")
                                .font(.system(size: 10, weight: .semibold))
                        }
                        .padding(.horizontal, 8)
                        .padding(.vertical, 3.5)
                        .background(BeamTheme.accentSoft, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                        .foregroundStyle(BeamTheme.accentLight)
                    }
                    .buttonStyle(.plain)
                    .help("Swap Primary (Host) and Secondary (Client) between paired computers")
                }

                // Live RMS Audio Level Bar
                let activeRms = vm.link.activeRole == .client ? vm.link.txRms : vm.link.rxRms
                let meterFill = min(1.0, max(0.0, Double(activeRms) * 4.2))
                HStack(spacing: 6) {
                    Text(vm.link.activeRole == .client ? "TX" : "RX")
                        .font(.system(size: 9.5, weight: .semibold, design: .monospaced))
                        .foregroundStyle(BeamTheme.textSecondary)
                        .frame(width: 18, alignment: .leading)
                    ZStack(alignment: .leading) {
                        Capsule().fill(Color.white.opacity(0.14))
                        Capsule()
                            .fill(vm.link.activeRole == .client ? BeamTheme.cyan : BeamTheme.green)
                            .frame(width: 86 * meterFill)
                    }
                    .frame(width: 86, height: 5)
                    Spacer(minLength: 4)
                    Text(vm.link.statusDetail)
                        .font(.system(size: 9.5))
                        .foregroundStyle(BeamTheme.textSecondary)
                        .lineLimit(1)
                }

                // 1-click shortcut when on Headphones in Secondary mode
                if vm.link.activeRole == .client && vm.link.peerOnline && vm.macAudio.isHeadphonesSelected {
                    Button { vm.pullPeerToHeadphones() } label: {
                        HStack(spacing: 5) {
                            Image(systemName: "headphones").font(.system(size: 10.5, weight: .semibold))
                            Text("Pull \(vm.link.peerName) + Pixel into Headphones")
                                .font(.system(size: 10.5, weight: .semibold))
                        }
                        .frame(maxWidth: .infinity)
                        .padding(.vertical, 5)
                        .background(BeamTheme.accent, in: RoundedRectangle(cornerRadius: 9, style: .continuous))
                        .foregroundStyle(.white)
                    }
                    .buttonStyle(.plain)
                    .help("Make this Mac Primary so \(vm.link.peerName) + Android audio play into your Headphones")
                }
            }
            .padding(10)
            .background(BeamTheme.cardBg, in: RoundedRectangle(cornerRadius: 11, style: .continuous))

            // Role Mode + Mix Output Selector
            VStack(alignment: .leading, spacing: 5) {
                HStack(spacing: 3) {
                    ForEach(BeamLinkMode.allCases, id: \.self) { m in
                        Button { vm.setLinkMode(m) } label: {
                            Text(m.label)
                                .font(.system(size: 10.5, weight: .medium))
                                .frame(maxWidth: .infinity)
                                .padding(.vertical, 4.5)
                                .background(vm.link.mode == m ? BeamTheme.accent : Color.clear, in: RoundedRectangle(cornerRadius: 9, style: .continuous))
                                .foregroundStyle(vm.link.mode == m ? .white : BeamTheme.textSecondary)
                        }
                        .buttonStyle(.plain)
                    }
                }
                .padding(3)
                .background(BeamTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))

                HStack(spacing: 6) {
                    Text("Mix Output")
                        .font(.system(size: 10.5))
                        .foregroundStyle(BeamTheme.textSecondary)
                        .padding(.leading, 2)
                    Spacer()
                    HStack(spacing: 2) {
                        Button("Follow Selected") { vm.setHostOutputMode("follow") }
                            .buttonStyle(.plain)
                            .font(.system(size: 9.5, weight: .medium))
                            .padding(.horizontal, 8)
                            .padding(.vertical, 3)
                            .background(vm.link.hostOutputMode != "spdif" ? BeamTheme.accent : Color.clear, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                            .foregroundStyle(vm.link.hostOutputMode != "spdif" ? .white : BeamTheme.textSecondary)
                        Button("Pin Beam") { vm.setHostOutputMode("spdif") }
                            .buttonStyle(.plain)
                            .font(.system(size: 9.5, weight: .medium))
                            .padding(.horizontal, 8)
                            .padding(.vertical, 3)
                            .background(vm.link.hostOutputMode == "spdif" ? BeamTheme.accent : Color.clear, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                            .foregroundStyle(vm.link.hostOutputMode == "spdif" ? .white : BeamTheme.textSecondary)
                    }
                    .padding(2)
                    .background(BeamTheme.cardBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                }

                HStack(spacing: 6) {
                    Text("On Headphones")
                        .font(.system(size: 10.5))
                        .foregroundStyle(BeamTheme.textSecondary)
                        .padding(.leading, 2)
                    Spacer()
                    HStack(spacing: 5) {
                        Button { vm.toggleAutoPullHeadphones() } label: {
                            HStack(spacing: 3.5) {
                                Image(systemName: "headphones").font(.system(size: 9, weight: .semibold))
                                Text("Auto-Pull Peer").font(.system(size: 9.5, weight: .semibold))
                            }
                            .padding(.horizontal, 7.5)
                            .padding(.vertical, 3)
                            .background(vm.autoPullHeadphones ? BeamTheme.accentSoft : BeamTheme.pillBg, in: RoundedRectangle(cornerRadius: 9, style: .continuous))
                            .foregroundStyle(vm.autoPullHeadphones ? BeamTheme.accentLight : BeamTheme.textSecondary)
                        }
                        .buttonStyle(.plain)
                        .help("Auto-claim Primary (Follow Selected) when Headphones are plugged in/selected, and return to Auto on unplug")

                        Button { vm.toggleAutoPixelOnHeadphones() } label: {
                            HStack(spacing: 3.5) {
                                Image(systemName: "iphone").font(.system(size: 9, weight: .semibold))
                                Text("Auto Pixel").font(.system(size: 9.5, weight: .semibold))
                            }
                            .padding(.horizontal, 7.5)
                            .padding(.vertical, 3)
                            .background(vm.autoPixelOnHeadphones ? BeamTheme.cyanSoft : BeamTheme.pillBg, in: RoundedRectangle(cornerRadius: 9, style: .continuous))
                            .foregroundStyle(vm.autoPixelOnHeadphones ? BeamTheme.cyan : BeamTheme.textSecondary)
                        }
                        .buttonStyle(.plain)
                        .help("Auto-stream Pixel 48 kHz audio into Headphones when Headphones are plugged in/selected (stops on unplug)")
                    }
                }

                Text(vm.linkModeHintText)
                    .font(.system(size: 9.5))
                    .foregroundStyle(BeamTheme.textSecondary)
                    .lineLimit(1)
                    .padding(.leading, 2)
            }

            // Peer Mix Volume + Jitter Buffer Card
            VStack(spacing: 7) {
                HStack(spacing: 7) {
                    Button { vm.toggleLinkRemoteMute() } label: {
                        Image(systemName: vm.link.remoteMuted ? "speaker.slash.fill" : "speaker.wave.2.fill")
                            .font(.system(size: 10.5, weight: .semibold))
                            .frame(width: 22, height: 22)
                            .foregroundStyle(vm.link.remoteMuted ? BeamTheme.danger : BeamTheme.textPrimary)
                            .background(vm.link.remoteMuted ? BeamTheme.dangerSoft : BeamTheme.pillBg, in: Circle())
                    }
                    .buttonStyle(.plain)
                    .help("Mute / unmute peer audio mix")

                    Text("Peer Mix")
                        .font(.system(size: 11))
                        .frame(width: 50, alignment: .leading)

                    BeamSlider(
                        value: Binding(get: { vm.link.remoteGain }, set: { vm.setLinkRemoteGain($0) }),
                        range: 0.0...1.5,
                        step: 0.05
                    )

                    Text("\(Int((vm.link.remoteGain * 100).rounded()))%")
                        .font(.system(size: 10.5, weight: .medium, design: .monospaced))
                        .frame(width: 36, alignment: .trailing)
                        .foregroundStyle(vm.link.remoteMuted ? BeamTheme.danger : BeamTheme.textPrimary)
                }

                HStack(spacing: 6) {
                    Text("Buffer")
                        .font(.system(size: 11))
                        .foregroundStyle(BeamTheme.textSecondary)
                    HStack(spacing: 2) {
                        ForEach([6, 10, 16], id: \.self) { ms in
                            Button("\(ms)ms") { vm.setLinkBufferMs(ms) }
                                .buttonStyle(.plain)
                                .font(.system(size: 9.5, weight: .medium, design: .monospaced))
                                .padding(.horizontal, 6)
                                .padding(.vertical, 2.5)
                                .background(vm.link.targetBufferMs == ms ? BeamTheme.accent : Color.clear, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                                .foregroundStyle(vm.link.targetBufferMs == ms ? .white : BeamTheme.textSecondary)
                        }
                    }
                    .padding(2)
                    .background(BeamTheme.cardBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))

                    Spacer()

                    Text(String(format: "Fill %.1fms · %llu drop", vm.link.currentBufferMs, vm.link.underruns))
                        .font(.system(size: 9.5, design: .monospaced))
                        .foregroundStyle(BeamTheme.textSecondary)
                }
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 8)
            .background(BeamTheme.cardBg, in: RoundedRectangle(cornerRadius: 11, style: .continuous))

            // Android / Pixel Native CoreAudio Raw-PCM Mixer Card
            VStack(alignment: .leading, spacing: 7) {
                HStack(spacing: 6) {
                    let pxDotColor: Color = {
                        switch vm.pixelAudio.state {
                        case .streaming: return BeamTheme.green
                        case .connecting: return BeamTheme.cyan
                        case .error: return BeamTheme.orange
                        case .idle: return BeamTheme.textSecondary.opacity(0.6)
                        }
                    }()
                    Circle()
                        .fill(pxDotColor)
                        .frame(width: 7, height: 7)
                    Text("Android / Pixel")
                        .font(.system(size: 11.5, weight: .semibold))
                    Spacer()
                    Text(vm.pixelAudio.isStreaming
                         ? "\(vm.pixelAudio.transportLabel) \(vm.pixelAudio.outputRouteLabel)"
                         : vm.pixelAudio.outputRouteLabel)
                        .font(.system(size: 9.5, design: .monospaced))
                        .foregroundStyle(BeamTheme.textSecondary)
                        .lineLimit(1)
                    Button { vm.togglePixelAudio() } label: {
                        HStack(spacing: 4) {
                            Image(systemName: vm.pixelAudio.isStreaming ? "stop.fill" : "play.fill")
                                .font(.system(size: 8.5, weight: .bold))
                            Text(vm.pixelAudio.isStreaming ? "Stop" : (vm.pixelAudio.isConnecting ? "…" : "Stream"))
                                .font(.system(size: 10, weight: .semibold))
                        }
                        .padding(.horizontal, 8)
                        .padding(.vertical, 3.5)
                        .background(
                            vm.pixelAudio.isStreaming ? BeamTheme.dangerSoft : BeamTheme.greenSoft,
                            in: RoundedRectangle(cornerRadius: 10, style: .continuous)
                        )
                        .foregroundStyle(vm.pixelAudio.isStreaming ? BeamTheme.danger : BeamTheme.green)
                    }
                    .buttonStyle(.plain)
                    .help("Stream Pixel 48 kHz raw PCM directly into active mixer")
                }

                // Live Pixel RX RMS Level Bar
                let pxFill = min(1.0, max(0.0, Double(vm.pixelAudio.rxRms) * 4.2))
                HStack(spacing: 6) {
                    Text("RX")
                        .font(.system(size: 9.5, weight: .semibold, design: .monospaced))
                        .foregroundStyle(BeamTheme.textSecondary)
                        .frame(width: 18, alignment: .leading)
                    ZStack(alignment: .leading) {
                        Capsule().fill(Color.white.opacity(0.14))
                        Capsule()
                            .fill(BeamTheme.cyan)
                            .frame(width: 90 * pxFill)
                    }
                    .frame(width: 90, height: 5)
                    Spacer(minLength: 4)
                    Text(vm.pixelAudio.statusDetail)
                        .font(.system(size: 9.5))
                        .foregroundStyle(vm.pixelAudio.state == .error ? BeamTheme.orange : BeamTheme.textSecondary)
                        .lineLimit(1)
                }

                // Pixel Independent Mix Volume Slider + Mute
                HStack(spacing: 7) {
                    Button { vm.togglePixelMute() } label: {
                        Image(systemName: vm.pixelAudio.muted ? "speaker.slash.fill" : "iphone.gen3")
                            .font(.system(size: 10.5, weight: .semibold))
                            .frame(width: 22, height: 22)
                            .foregroundStyle(vm.pixelAudio.muted ? BeamTheme.danger : BeamTheme.textPrimary)
                            .background(vm.pixelAudio.muted ? BeamTheme.dangerSoft : BeamTheme.pillBg, in: Circle())
                    }
                    .buttonStyle(.plain)
                    .help("Mute / unmute Pixel audio mix")

                    Text("Pixel Mix")
                        .font(.system(size: 11))
                        .frame(width: 50, alignment: .leading)

                    BeamSlider(
                        value: Binding(get: { vm.pixelAudio.gain }, set: { vm.setPixelGain($0) }),
                        range: 0.0...1.5,
                        step: 0.05
                    )

                    Text("\(Int((vm.pixelAudio.gain * 100).rounded()))%")
                        .font(.system(size: 10.5, weight: .medium, design: .monospaced))
                        .frame(width: 36, alignment: .trailing)
                        .foregroundStyle(vm.pixelAudio.muted ? BeamTheme.danger : BeamTheme.textPrimary)
                }

                // Buffer Pills + Speaker Duplicate Toggle + Fill Readout
                HStack(spacing: 5) {
                    HStack(spacing: 2) {
                        ForEach([35, 50, 80], id: \.self) { ms in
                            Button("\(ms)ms") { vm.setPixelBufferMs(ms) }
                                .buttonStyle(.plain)
                                .font(.system(size: 9.5, weight: .medium, design: .monospaced))
                                .padding(.horizontal, 5.5)
                                .padding(.vertical, 2.5)
                                .background(vm.pixelAudio.targetBufferMs == ms ? BeamTheme.accent : Color.clear, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                                .foregroundStyle(vm.pixelAudio.targetBufferMs == ms ? .white : BeamTheme.textSecondary)
                        }
                    }
                    .padding(2)
                    .background(BeamTheme.cardBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))

                    Button { vm.togglePixelDup() } label: {
                        HStack(spacing: 3.5) {
                            Image(systemName: vm.pixelAudio.duplicateOnPixel ? "speaker.wave.2.fill" : "speaker.slash")
                                .font(.system(size: 8.5, weight: .semibold))
                            Text("Dup")
                                .font(.system(size: 9.5, weight: .semibold))
                        }
                        .padding(.horizontal, 7)
                        .padding(.vertical, 2.5)
                        .background(vm.pixelAudio.duplicateOnPixel ? BeamTheme.accentSoft : BeamTheme.pillBg, in: RoundedRectangle(cornerRadius: 9, style: .continuous))
                        .foregroundStyle(vm.pixelAudio.duplicateOnPixel ? BeamTheme.accentLight : BeamTheme.textSecondary)
                    }
                    .buttonStyle(.plain)
                    .help("Keep playing on Pixel speakers too (--audio-dup)")

                    Spacer()

                    if vm.pixelAudio.isStreaming {
                        Text(String(format: "%.0fms · %llu drop", vm.pixelAudio.currentBufferMs, vm.pixelAudio.underruns))
                            .font(.system(size: 9.5, design: .monospaced))
                            .foregroundStyle(BeamTheme.textSecondary)
                    } else {
                        Text("48kHz Raw")
                            .font(.system(size: 9.5, design: .monospaced))
                            .foregroundStyle(BeamTheme.textSecondary)
                    }
                }
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 8)
            .background(BeamTheme.cardBg, in: RoundedRectangle(cornerRadius: 11, style: .continuous))
        }
    }

    // MARK: 5C. Tab 3 — Local Lossless Ethernet Stream Push (AVTransport)
    private var pushTabView: some View {
        VStack(alignment: .leading, spacing: 9) {
            // Bit-Perfect File Push Card
            VStack(alignment: .leading, spacing: 7) {
                HStack {
                    Label("Bit-Perfect Stream Push", systemImage: "cable.connector.horizontal")
                        .font(.system(size: 11.5, weight: .semibold))
                    Spacer()
                    Text(vm.localStreamIP)
                        .font(.system(size: 9.5, design: .monospaced))
                        .foregroundStyle(BeamTheme.textSecondary)
                }

                Button { vm.chooseAndPushFile() } label: {
                    Label("Choose FLAC / WAV / ALAC…", systemImage: "folder.fill")
                        .font(.system(size: 11, weight: .medium))
                        .frame(maxWidth: .infinity)
                        .padding(.vertical, 6)
                        .background(BeamTheme.accentSoft, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                        .foregroundStyle(BeamTheme.accentLight)
                }
                .buttonStyle(.plain)

                if vm.isPushActive || !vm.pushedTitle.isEmpty {
                    HStack(spacing: 6) {
                        VStack(alignment: .leading, spacing: 1) {
                            Text(vm.pushedTitle.isEmpty ? "Ethernet Stream" : vm.pushedTitle)
                                .font(.system(size: 11, weight: .medium))
                                .lineLimit(1)
                            Text("\(vm.pushedFormat) · \(vm.transportState.capitalized)")
                                .font(.system(size: 9.5, design: .monospaced))
                                .foregroundStyle(BeamTheme.textSecondary)
                        }
                        Spacer()
                        Button { vm.togglePushPlayPause() } label: {
                            Image(systemName: vm.transportState == "PLAYING" ? "pause.fill" : "play.fill")
                                .font(.system(size: 11))
                                .frame(width: 26, height: 26)
                                .background(BeamTheme.pillBg, in: Circle())
                        }
                        .buttonStyle(.plain)
                        Button { vm.returnToOpticalTV() } label: {
                            Text("Optical")
                                .font(.system(size: 10, weight: .semibold))
                                .padding(.horizontal, 9)
                                .padding(.vertical, 4)
                                .background(BeamTheme.accent, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                                .foregroundStyle(.white)
                        }
                        .buttonStyle(.plain)
                        .help("Stop Ethernet stream & return to low-latency Optical TV")
                    }
                    .padding(.top, 2)
                } else {
                    Text("Drop any lossless file here to bypass CoreAudio & USB.")
                        .font(.system(size: 10))
                        .foregroundStyle(BeamTheme.textSecondary)
                }
            }
            .padding(10)
            .background(
                RoundedRectangle(cornerRadius: 11, style: .continuous)
                    .fill(vm.isDropTargeted ? BeamTheme.accentSoft : BeamTheme.cardBg)
                    .overlay(
                        RoundedRectangle(cornerRadius: 11, style: .continuous)
                            .strokeBorder(vm.isDropTargeted ? BeamTheme.accentLight : Color.white.opacity(0.13), lineWidth: 1)
                    )
            )
            .onDrop(of: [.fileURL], isTargeted: $vm.isDropTargeted) { providers in
                guard let prov = providers.first else { return false }
                _ = prov.loadObject(ofClass: URL.self) { url, _ in
                    if let u = url {
                        DispatchQueue.main.async { vm.pushLocalFile(url: u) }
                    }
                }
                return true
            }

            // Side-Channel TTS & Alert Card
            VStack(alignment: .leading, spacing: 7) {
                HStack {
                    Label("Side-Channel Alert / TTS", systemImage: "megaphone.fill")
                        .font(.system(size: 11.5, weight: .semibold))
                    Spacer()
                    Button { vm.pushChime() } label: {
                        Label("Chime", systemImage: "bell.fill")
                            .font(.system(size: 10, weight: .medium))
                            .padding(.horizontal, 8)
                            .padding(.vertical, 3)
                            .background(BeamTheme.pillBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                            .foregroundStyle(BeamTheme.textPrimary)
                    }
                    .buttonStyle(.plain)
                }

                HStack(spacing: 6) {
                    TextField(
                        "",
                        text: $vm.ttsText,
                        prompt: Text("Speak on Beam (even on headphones)…").foregroundColor(BeamTheme.textSecondary.opacity(0.65))
                    )
                        .textFieldStyle(.plain)
                        .font(.system(size: 11))
                        .foregroundStyle(BeamTheme.textPrimary)
                        .padding(.horizontal, 8)
                        .padding(.vertical, 5.5)
                        .background(Color.black.opacity(0.24), in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                        .overlay(RoundedRectangle(cornerRadius: 7, style: .continuous).strokeBorder(Color.white.opacity(0.20), lineWidth: 1))
                        .onSubmit { vm.pushTTS(vm.ttsText) }

                    let canSpeak = !vm.ttsText.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
                    Button { vm.pushTTS(vm.ttsText) } label: {
                        Text("Speak")
                            .font(.system(size: 11, weight: .semibold))
                            .padding(.horizontal, 10)
                            .padding(.vertical, 5)
                            .background(BeamTheme.accent.opacity(canSpeak ? 1.0 : 0.45), in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                            .foregroundStyle(.white)
                    }
                    .buttonStyle(.plain)
                    .disabled(!canSpeak)
                }

                if !vm.pushStatusNote.isEmpty {
                    Text(vm.pushStatusNote)
                        .font(.system(size: 9.5))
                        .foregroundStyle(BeamTheme.accentLight)
                        .lineLimit(1)
                }

                HStack {
                    Text("Auto-return to Optical TV after playback")
                        .font(.system(size: 10.5))
                        .foregroundStyle(BeamTheme.textSecondary)
                    Spacer()
                    BeamToggleSwitch(isOn: Binding(get: { vm.autoReturnToOptical }, set: { vm.setAutoReturnToOptical($0) }))
                }
            }
            .padding(10)
            .background(BeamTheme.cardBg, in: RoundedRectangle(cornerRadius: 11, style: .continuous))
        }
    }

    // MARK: 5D. Tab 4 — Hardware Stealth & Automation
    private var hardwareTabView: some View {
        VStack(alignment: .leading, spacing: 9) {
            VStack(spacing: 7) {
                switchRow("Touch Button Lock", icon: "hand.raised.slash.fill", isOn: Binding(get: { vm.buttonsLocked }, set: { vm.setButtonLock($0) }))
                switchRow("Status LED", icon: "lightbulb.fill", isOn: Binding(get: { vm.ledOn }, set: { vm.setLED($0) }))
                switchRow("IR Repeater", icon: "dot.radiowaves.right", isOn: Binding(get: { vm.irRepeaterOn }, set: { vm.setIRRepeater($0) }))
                switchRow("IR LED Feedback", icon: "sparkles", isOn: Binding(get: { vm.irLedFeedbackOn }, set: { vm.setIRLedFeedback($0) }))
                switchRow("TV Autoplay (Optical)", icon: "play.tv", isOn: Binding(get: { vm.tvAutoplay }, set: { vm.setTVAutoplay($0) }))
                switchRow("Capture Volume Keys", icon: "keyboard", isOn: Binding(get: { vm.captureVolumeKeys }, set: { vm.setCaptureVolumeKeys($0, promptForAccess: true) }))
                if vm.captureVolumeKeys && vm.volumeKeysNeedAccess {
                    settingHint("Volume keys need Accessibility access for Beam", action: "Open Settings") { vm.openAccessibilitySettings() }
                }
                switchRow("Auto-Mute on Mac Sleep", icon: "moon.zzz.fill", isOn: Binding(get: { vm.autoMuteOnSleep }, set: { vm.setAutoMuteOnSleep($0) }))
                switchRow("Launch at Login", icon: "power", isOn: Binding(get: { vm.launchAtLogin }, set: { vm.setLaunchAtLogin($0) }))
                if !vm.launchAtLoginNote.isEmpty {
                    settingHint(vm.launchAtLoginNote, action: "Login Items") { MacAudioHelper.openLoginItemsSettings() }
                }
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 8)
            .background(BeamTheme.cardBg, in: RoundedRectangle(cornerRadius: 11, style: .continuous))

            HStack(spacing: 8) {
                Text(vm.sleepTimer.isEmpty ? "Sleep Timer" : "Sleep \(vm.sleepTimer)")
                    .font(.system(size: 11.5))
                    .foregroundStyle(vm.sleepTimer.isEmpty ? BeamTheme.textSecondary : BeamTheme.orange)
                Spacer()
                HStack(spacing: 2) {
                    ForEach([("Off", ""), ("15m", "00:15:00"), ("30m", "00:30:00"), ("60m", "01:00:00")], id: \.0) { label, dur in
                        let active = vm.sleepTimerMatches(dur)
                        Button(label) { vm.setSleepTimer(dur) }
                            .buttonStyle(.plain)
                            .font(.system(size: 10, weight: .medium))
                            .padding(.horizontal, 8)
                            .padding(.vertical, 3.5)
                            .background(active ? BeamTheme.accent : Color.clear, in: RoundedRectangle(cornerRadius: 9, style: .continuous))
                            .foregroundStyle(active ? .white : BeamTheme.textSecondary)
                    }
                }
                .padding(2)
                .background(BeamTheme.cardBg, in: RoundedRectangle(cornerRadius: 11, style: .continuous))
            }

            // AI Agent / Embedded MCP Server Card (1:1 parity with Windows BeamWin)
            VStack(alignment: .leading, spacing: 6) {
                HStack(spacing: 6) {
                    Circle()
                        .fill(!vm.listenerProblem.isEmpty ? BeamTheme.danger : (vm.agentMcpEnabled ? BeamTheme.green : BeamTheme.textSecondary.opacity(0.6)))
                        .frame(width: 7, height: 7)
                    Text("AI Agent / MCP")
                        .font(.system(size: 11.5, weight: .semibold))
                        .foregroundStyle(BeamTheme.textPrimary)
                    Text(vm.listenerProblem.isEmpty ? "· :18420/mcp" : "· :18420 in use")
                        .font(.system(size: 9.5, design: .monospaced))
                        .foregroundStyle(vm.listenerProblem.isEmpty ? BeamTheme.textSecondary : BeamTheme.danger)
                        .help(vm.listenerProblem)
                    Spacer()
                    BeamToggleSwitch(isOn: Binding(get: { vm.agentMcpEnabled }, set: { vm.setAgentMcpEnabled($0) }))
                }

                HStack(spacing: 8) {
                    Text("Max Agent Vol")
                        .font(.system(size: 10.5))
                        .foregroundStyle(BeamTheme.textSecondary)
                    BeamSlider(
                        value: Binding(get: { vm.agentMaxVolume }, set: { vm.setAgentMaxVolume($0) }),
                        range: 10...100,
                        step: 5
                    )
                    Text("\(Int(vm.agentMaxVolume.rounded()))%")
                        .font(.system(size: 10, design: .monospaced))
                        .foregroundStyle(BeamTheme.accentLight)
                        .frame(width: 34, alignment: .trailing)
                }

                HStack {
                    Text("Streamable HTTP · OpenAPI · SSE")
                        .font(.system(size: 9.5))
                        .foregroundStyle(BeamTheme.textSecondary)
                    Spacer()
                    Button { vm.copyMcpConfig() } label: {
                        Text(vm.copyMcpButtonText)
                            .font(.system(size: 10, weight: .semibold))
                            .padding(.horizontal, 8)
                            .padding(.vertical, 3)
                            .background(BeamTheme.accentSoft, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                            .foregroundStyle(BeamTheme.accentLight)
                    }
                    .buttonStyle(.plain)
                    .help("Copy MCP JSON snippet for Claude, Cursor, Antigravity, or Codex")
                }
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 8)
            .background(BeamTheme.cardBg, in: RoundedRectangle(cornerRadius: 11, style: .continuous))
        }
    }

    private func switchRow(_ title: String, icon: String, isOn: Binding<Bool>) -> some View {
        HStack(spacing: 8) {
            Image(systemName: icon)
                .font(.system(size: 11))
                .foregroundStyle(BeamTheme.textSecondary)
                .frame(width: 18)
            Text(title)
                .font(.system(size: 11.5))
                .foregroundStyle(BeamTheme.textPrimary)
            Spacer()
            BeamToggleSwitch(isOn: isOn)
        }
    }

    /// Small note under a switch that needs something from System Settings.
    private func settingHint(_ text: String, action: String, perform: @escaping () -> Void) -> some View {
        HStack(spacing: 6) {
            Text(text)
                .font(.system(size: 10))
                .foregroundStyle(BeamTheme.orange)
                .lineLimit(2)
                .fixedSize(horizontal: false, vertical: true)
            Spacer(minLength: 4)
            Button(action, action: perform)
                .buttonStyle(.plain)
                .font(.system(size: 10, weight: .medium))
                .foregroundStyle(BeamTheme.accentLight)
        }
        .padding(.leading, 26)
    }

    // MARK: 6. Footer Row
    private var footerRow: some View {
        HStack(spacing: 6) {
            Text("\(vm.macAudio.spdifSampleRate / 1000)kHz/\(vm.macAudio.spdifBits)b · FW \(vm.firmware.split(separator: "-").first ?? "98.0") · \(vm.connectionModeLabel)")
                .font(.system(size: 9.5, design: .monospaced))
                .foregroundStyle(BeamTheme.textSecondary)
            Spacer()
            Button("Quit") { NSApplication.shared.terminate(nil) }
                .buttonStyle(.plain)
                .font(.system(size: 10.5, weight: .medium))
                .foregroundStyle(BeamTheme.textSecondary)
        }
    }
}

// MARK: - macOS Floating Panel (1:1 Matched with Windows BeamWin)

final class BeamFloatingPanel: NSPanel {
    override var canBecomeKey: Bool { true }
    override var canBecomeMain: Bool { false }
}

@MainActor
final class BeamAppDelegate: NSObject, NSApplicationDelegate {
    private var statusItem: NSStatusItem!
    private var panel: BeamFloatingPanel!
    private var hostingView: NSHostingView<BeamControlCenterView>!
    private var vm: BeamViewModel!
    private var globalMonitor: Any?
    private var localMonitor: Any?
    private var suppressDismiss = false
    private var lastStatusBarKey: String = ""
    private var wasSendingAudio = false
    private var signalSources: [DispatchSourceSignal] = []

    func applicationDidFinishLaunching(_ notification: Notification) {
        NSApp.setActivationPolicy(.accessory)

        // SIGTERM (pkill, kill, launchctl) and SIGINT/SIGHUP end the process without
        // applicationWillTerminate. Route them through NSApp.terminate so shutdown() still runs and
        // the output Beam switched to BlackHole while Secondary is restored.
        for sig in [SIGTERM, SIGINT, SIGHUP] {
            signal(sig, SIG_IGN)
            let source = DispatchSource.makeSignalSource(signal: sig, queue: .main)
            source.setEventHandler { NSApp.terminate(nil) }
            source.resume()
            signalSources.append(source)
        }

        vm = BeamViewModel()
        vm.onStatusBarNeedsUpdate = { [weak self] in self?.updateStatusButton() }
        vm.onLayoutSizeChanged = { [weak self] in self?.resizeAndPositionPanel(animate: false) }
        vm.onBeginFileDialog = { [weak self] in self?.suppressDismiss = true }
        vm.onEndFileDialog = { [weak self] in
            self?.suppressDismiss = false
            self?.panel.makeKeyAndOrderFront(nil)
        }
        vm.onOpenOutputPicker = { [weak self] in self?.showOutputPickerMenu() }

        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        statusItem.autosaveName = "us.thisness.beam.statusitem"
        statusItem.isVisible = true

        if let btn = statusItem.button {
            btn.action = #selector(togglePanel(_:))
            btn.target = self
            btn.sendAction(on: [.leftMouseUp, .rightMouseUp])
        }
        updateStatusButton()

        hostingView = NSHostingView(rootView: BeamControlCenterView(vm: vm))
        hostingView.translatesAutoresizingMaskIntoConstraints = true
        hostingView.autoresizingMask = [.width, .height]

        panel = BeamFloatingPanel(
            contentRect: NSRect(x: 0, y: 0, width: 352, height: 420),
            styleMask: [.borderless, .nonactivatingPanel],
            backing: .buffered,
            defer: false
        )
        panel.appearance = NSAppearance(named: .darkAqua)
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = true
        panel.level = .popUpMenu
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .transient]
        panel.hidesOnDeactivate = false

        // NSGlassEffectView exists only in the macOS 26 SDK (Xcode 26 / Swift 6.2).
        // `#available` is a runtime check and does not hide a symbol the SDK lacks,
        // so the glass path is also gated at compile time; older toolchains (the
        // documented macOS 14 / pre-26 Command Line Tools build) use the vibrancy fallback.
        var glassContainer: NSView? = nil
        #if compiler(>=6.2)
        if #available(macOS 26.0, *) {
            let glass = NSGlassEffectView(frame: NSRect(x: 0, y: 0, width: 352, height: 420))
            glass.cornerRadius = 16
            hostingView.frame = glass.bounds
            glass.contentView = hostingView
            glassContainer = glass
        }
        #endif

        let container: NSView
        if let glass = glassContainer {
            container = glass
        } else {
            let vfx = NSVisualEffectView(frame: NSRect(x: 0, y: 0, width: 352, height: 420))
            vfx.material = .hudWindow
            vfx.state = .active
            vfx.blendingMode = .behindWindow
            vfx.wantsLayer = true
            vfx.layer?.cornerRadius = 16
            vfx.layer?.masksToBounds = true
            hostingView.frame = vfx.bounds
            vfx.addSubview(hostingView)
            container = vfx
        }
        panel.contentView = container

        globalMonitor = NSEvent.addGlobalMonitorForEvents(matching: [.leftMouseDown, .rightMouseDown]) { [weak self] _ in
            guard let self = self, !self.suppressDismiss, self.panel.isVisible else { return }
            if let btnWin = self.statusItem.button?.window, btnWin.frame.contains(NSEvent.mouseLocation) {
                return
            }
            self.panel.orderOut(nil)
            self.vm.setPanelOpen(false)
        }
        localMonitor = NSEvent.addLocalMonitorForEvents(matching: [.keyDown]) { [weak self] event in
            if event.keyCode == 53 /* Esc */, let p = self?.panel, p.isVisible {
                p.orderOut(nil)
                self?.vm.setPanelOpen(false)
                return nil
            }
            return event
        }
    }

    func applicationWillTerminate(_ notification: Notification) {
        vm?.shutdown()
    }

    // 1:1 matched icon + tooltip with Windows TrayIconRenderer.cs / App.xaml.cs
    private func updateStatusButton() {
        guard let btn = statusItem?.button else { return }
        let kind = vm.activeTrayOutputKind
        let activeMuted = vm.activeMuted
        let activeVol = Int(vm.activeVolume.rounded())
        let mixActive = vm.isLiveMixActive

        let outPart = vm.isLocalOutputVolumeActive
            ? "\(vm.macAudio.defaultShortName) · \(activeMuted ? "Mute" : "\(activeVol)%")"
            : "\(vm.roomName) · \(activeMuted ? "Mute" : "\(activeVol)%")"
        let srcPart = (vm.link.peerOnline && vm.link.peerRole == "client" ? " · \(vm.link.peerName)" : "")
            + (vm.pixelAudio.isStreaming ? " · Pixel" : "")
        var tip = vm.online
            ? "\(outPart)\(srcPart)"
            : "Beam · Offline (\(vm.ip)) · \(outPart)\(srcPart)"

        // BeamLink Secondary captures this Mac's audio: keep it visible in the menu bar tooltip
        // and announce each start with a notification.
        let sendingAudio = vm.link.activeRole == .client
        if sendingAudio {
            tip = "Sending Mac audio → \(vm.link.peerName) · \(tip)"
            if !wasSendingAudio { Self.postCaptureStartedNotification(peerName: vm.link.peerName) }
        }
        wasSendingAudio = sendingAudio
        btn.toolTip = tip

        let key = "\(kind.rawValue)|\(vm.online)|\(activeMuted)|\(vm.isPushActive)|\(mixActive)|\(activeVol)"
        if key == lastStatusBarKey { return }
        lastStatusBarKey = key

        let img = BeamTrayIconRenderer.renderImage(
            pointSize: 18,
            scale: 2,
            outputKind: kind,
            online: vm.online,
            muted: activeMuted,
            pushActive: vm.isPushActive,
            mixActive: mixActive,
            volume: activeVol
        )
        btn.image = img
        btn.imagePosition = .imageOnly
        btn.title = ""
        btn.appearsDisabled = false
    }

    // nonisolated: the completion handler runs on a background queue and touches no app state.
    nonisolated private static func postCaptureStartedNotification(peerName: String) {
        UNUserNotificationCenter.current().requestAuthorization(options: [.alert]) { granted, _ in
            guard granted else { return }
            let content = UNMutableNotificationContent()
            content.title = "BeamLink is sending this Mac's audio"
            content.body = "Audio played to BlackHole is streamed to \(peerName). Open Beam and choose Primary, Auto or Off to stop."
            let request = UNNotificationRequest(identifier: "us.thisness.beam.beamlink-capture", content: content, trigger: nil)
            UNUserNotificationCenter.current().add(request, withCompletionHandler: nil)
        }
    }

    private func buildAudioOutputMenu() -> NSMenu {
        let menu = NSMenu()
        let fresh = MacAudioHelper.inspect()
        let devices = fresh.outputDevices.filter { !$0.isVirtual }
        if devices.isEmpty {
            let empty = NSMenuItem(title: "(No audio devices)", action: nil, keyEquivalent: "")
            empty.isEnabled = false
            menu.addItem(empty)
        } else {
            for dev in devices {
                let item = NSMenuItem(title: dev.name, action: #selector(menuSelectAudioOutput(_:)), keyEquivalent: "")
                item.target = self
                item.representedObject = dev.name
                item.state = dev.isDefault ? .on : .off
                menu.addItem(item)
            }
            menu.addItem(.separator())
            let rolesItem = NSMenuItem(title: "Device Roles", action: nil, keyEquivalent: "")
            rolesItem.submenu = buildDeviceRolesMenu(devices)
            menu.addItem(rolesItem)
        }
        return menu
    }

    /// "Device Roles": pin an output as the Beam (S/PDIF), Speakers or Headphones by CoreAudio UID
    /// (device_role_* in config.json), or go back to detection by name. A check mark is a pin, a dash
    /// a role detected by name.
    private func buildDeviceRolesMenu(_ devices: [MacAudioDeviceInfo]) -> NSMenu {
        let menu = NSMenu()
        let roles = MacAudioHelper.deviceRoles()
        let specs: [(title: String, role: String, detected: (MacAudioDeviceInfo) -> Bool)] = [
            ("Use as Beam (S/PDIF)", DeviceRolePolicy.spdif, { $0.isSpdif }),
            ("Use as Speakers", DeviceRolePolicy.speakers, { $0.isSpeakers }),
            ("Use as Headphones (Toggle)", DeviceRolePolicy.headphones, { $0.isHeadphones }),
        ]
        for spec in specs {
            let item = NSMenuItem(title: spec.title, action: nil, keyEquivalent: "")
            let sub = NSMenu()
            for dev in devices where !dev.uid.isEmpty {
                let pinned = roles.pinnedRole(uid: dev.uid) == spec.role
                let entry = NSMenuItem(title: dev.name + (pinned ? "  (pinned)" : ""), action: #selector(menuPinDeviceRole(_:)), keyEquivalent: "")
                entry.target = self
                entry.representedObject = [spec.role, dev.uid]
                entry.state = pinned ? .on : (spec.detected(dev) ? .mixed : .off)
                sub.addItem(entry)
            }
            item.submenu = sub
            menu.addItem(item)
        }
        menu.addItem(.separator())
        let reset = NSMenuItem(title: "Detect All Roles by Name", action: roles.hasPins ? #selector(menuClearDeviceRoles) : nil, keyEquivalent: "")
        reset.target = self
        menu.addItem(reset)
        return menu
    }

    private func showOutputPickerMenu() {
        suppressDismiss = true
        let menu = buildAudioOutputMenu()
        if let cv = panel.contentView {
            let loc = panel.convertPoint(fromScreen: NSEvent.mouseLocation)
            menu.popUp(positioning: nil, at: NSPoint(x: max(12, min(loc.x - 16, cv.bounds.width - 140)), y: loc.y - 6), in: cv)
        }
        suppressDismiss = false
    }

    private func buildStatusContextMenu() -> NSMenu {
        let menu = NSMenu()

        let openItem = NSMenuItem(title: "Open Beam Control Center", action: #selector(menuOpenPanel), keyEquivalent: "")
        openItem.target = self
        menu.addItem(openItem)
        menu.addItem(.separator())

        let outputItem = NSMenuItem(title: "Audio Output (\(vm.link.peerName) + Pixel + Mac)", action: nil, keyEquivalent: "")
        outputItem.submenu = buildAudioOutputMenu()
        menu.addItem(outputItem)

        let targetName = vm.isLocalOutputVolumeActive ? vm.macAudio.defaultShortName : vm.roomName
        let muteItem = NSMenuItem(
            title: vm.activeMuted ? "Unmute (\(targetName))" : "Mute (\(targetName))",
            action: #selector(menuToggleActiveMute),
            keyEquivalent: ""
        )
        muteItem.target = self
        menu.addItem(muteItem)

        let opticalItem = NSMenuItem(title: "Switch Beam to Optical TV", action: #selector(menuOpticalTv), keyEquivalent: "")
        opticalItem.target = self
        menu.addItem(opticalItem)

        let roleName: String = {
            switch vm.link.activeRole {
            case .host: return "Primary"
            case .client: return "Secondary"
            case .idle: return "Standby"
            }
        }()
        let swapItem = NSMenuItem(title: "BeamLink: Swap Roles (\(roleName))", action: #selector(menuSwapLinkRoles), keyEquivalent: "")
        swapItem.target = self
        menu.addItem(swapItem)

        let pxTitle = vm.pixelAudio.isStreaming
            ? "Android / Pixel: Stop Audio (\(vm.pixelAudio.transportLabel))"
            : (vm.pixelAudio.isConnecting ? "Android / Pixel: Cancel Connect" : "Android / Pixel: Stream Audio")
        let pxItem = NSMenuItem(title: pxTitle, action: #selector(menuTogglePixelAudio), keyEquivalent: "")
        pxItem.target = self
        pxItem.state = vm.pixelAudio.isStreaming ? .on : .off
        menu.addItem(pxItem)

        let presetsItem = NSMenuItem(title: "EQ Presets", action: nil, keyEquivalent: "")
        let presetsSub = NSMenu()
        for p in vm.presets {
            let pi = NSMenuItem(title: p.name, action: #selector(menuApplyPreset(_:)), keyEquivalent: "")
            pi.target = self
            pi.representedObject = p.id
            pi.state = (vm.activePresetId == p.id) ? .on : .off
            presetsSub.addItem(pi)
        }
        presetsItem.submenu = presetsSub
        menu.addItem(presetsItem)

        let chimeItem = NSMenuItem(title: "Play Harmonic Chime", action: #selector(menuPushChime), keyEquivalent: "")
        chimeItem.target = self
        menu.addItem(chimeItem)

        let rescanItem = NSMenuItem(title: "Rescan Network for Beam", action: #selector(menuRescanNetwork), keyEquivalent: "")
        rescanItem.target = self
        menu.addItem(rescanItem)

        menu.addItem(.separator())
        let quitItem = NSMenuItem(title: "Quit Beam", action: #selector(menuQuit), keyEquivalent: "q")
        quitItem.target = self
        menu.addItem(quitItem)
        return menu
    }

    @objc private func menuOpenPanel() {
        vm.setPanelOpen(true)
        vm.refresh(full: true)
        resizeAndPositionPanel(animate: false)
        NSApp.activate(ignoringOtherApps: true)
        panel.makeKeyAndOrderFront(nil)
    }

    @objc private func menuSelectAudioOutput(_ sender: NSMenuItem) {
        if let name = sender.representedObject as? String {
            vm.switchOutputByName(name)
        }
    }

    @objc private func menuPinDeviceRole(_ sender: NSMenuItem) {
        if let pair = sender.representedObject as? [String], pair.count == 2 {
            vm.pinDeviceRole(pair[0], uid: pair[1])
        }
    }

    @objc private func menuClearDeviceRoles() { vm.clearDeviceRoles() }

    @objc private func menuToggleActiveMute() { vm.toggleActiveMute() }
    @objc private func menuOpticalTv() { vm.returnToOpticalTV() }
    @objc private func menuSwapLinkRoles() { vm.swapLinkRoles() }
    @objc private func menuTogglePixelAudio() { vm.togglePixelAudio() }

    @objc private func menuApplyPreset(_ sender: NSMenuItem) {
        if let pid = sender.representedObject as? String, let p = vm.presets.first(where: { $0.id == pid }) {
            vm.applyPreset(p)
        }
    }

    @objc private func menuPushChime() { vm.pushChime() }
    @objc private func menuRescanNetwork() { vm.discoverSpeaker(force: true) }
    @objc private func menuQuit() { NSApplication.shared.terminate(nil) }

    private func resizeAndPositionPanel(animate: Bool) {
        hostingView.invalidateIntrinsicContentSize()
        hostingView.layoutSubtreeIfNeeded()
        let fit = hostingView.fittingSize
        let width = max(352, ceil(fit.width))
        let height = max(260, ceil(fit.height))

        let screen = statusItem.button?.window?.screen ?? NSScreen.main ?? NSScreen.screens.first!
        let sf = screen.frame
        let vf = screen.visibleFrame

        // Anchor safely BELOW the menu bar (handles both standard and Auto-Hide menu bars without ever clipping top!)
        let btnRect = statusItem.button?.window?.frame ?? NSRect(x: sf.maxX - 180, y: sf.maxY - 28, width: 32, height: 24)
        let menuBarFloor = min(btnRect.minY, vf.maxY)
        let safeTopY = min(menuBarFloor - 6, sf.maxY - 36)

        let rawX = btnRect.midX - width / 2.0
        let clampedX = max(sf.minX + 10, min(rawX, sf.maxX - width - 10))
        let clampedY = max(vf.minY + 10, safeTopY - height)

        let targetFrame = NSRect(x: clampedX.rounded(), y: clampedY.rounded(), width: width, height: height)
        panel.setFrame(targetFrame, display: true, animate: animate)
        if let cv = panel.contentView {
            cv.frame = NSRect(origin: .zero, size: targetFrame.size)
            hostingView.frame = cv.bounds
            hostingView.needsLayout = true
            hostingView.layoutSubtreeIfNeeded()
        }
    }

    @objc private func togglePanel(_ sender: AnyObject?) {
        if let ev = NSApp.currentEvent, ev.type == .rightMouseUp || ev.modifierFlags.contains(.control) {
            if panel.isVisible {
                panel.orderOut(nil)
                vm.setPanelOpen(false)
            }
            if let btn = statusItem.button {
                let menu = buildStatusContextMenu()
                menu.popUp(positioning: nil, at: NSPoint(x: 0, y: btn.bounds.height + 4), in: btn)
            }
            return
        }

        if panel.isVisible {
            panel.orderOut(nil)
            vm.setPanelOpen(false)
        } else {
            vm.setPanelOpen(true)
            vm.refresh(full: true)
            resizeAndPositionPanel(animate: false)
            NSApp.activate(ignoringOtherApps: true)
            panel.makeKeyAndOrderFront(nil)
        }
    }
}

@MainActor
private func renderMacPreview(to outDir: String) {
    try? FileManager.default.createDirectory(atPath: outDir, withIntermediateDirectories: true)
    let app = NSApplication.shared
    app.setActivationPolicy(.prohibited)

    let vm = BeamViewModel(startEngines: false)
    vm.refresh(full: true)

    // Pull live BeamLink snapshot from already-running Beam.app (:18420) if active
    if let url = URL(string: "http://127.0.0.1:18420/beamlink"),
       let auth = BeamHTTPGuard.localAuthorizationHeader(),
       BeamHTTPGuard.verifyLocalServer(),
       let data = { () -> Data? in
           var req = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 2)
           req.setValue(auth, forHTTPHeaderField: "Authorization")
           final class Box: @unchecked Sendable { var data: Data? }
           let box = Box()
           let done = DispatchSemaphore(value: 0)
           URLSession.shared.dataTask(with: req) { d, r, _ in
               if (r as? HTTPURLResponse)?.statusCode == 200 { box.data = d }
               done.signal()
           }.resume()
           _ = done.wait(timeout: .now() + 3)
           return box.data
       }(),
       let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any] {
        var snap = vm.link
        if let m = obj["mode"] as? String, let parsed = BeamLinkMode(rawValue: m) { snap.mode = parsed }
        if let r = obj["active_role"] as? String, let ar = BeamLinkActiveRole(rawValue: r) { snap.activeRole = ar }
        if let ho = obj["host_output_mode"] as? String { snap.hostOutputMode = ho }
        if let pn = obj["remote_peer"] as? String { snap.peerName = pn }
        if let po = obj["peer_online"] as? Bool { snap.peerOnline = po }
        if let pr = obj["peer_role"] as? String { snap.peerRole = pr }
        if let rl = obj["route_label"] as? String { snap.activeRouteLabel = rl }
        if let rtt = obj["rtt_ms"] as? Double { snap.rttMs = rtt }
        if let dev = obj["output_short"] as? String { snap.activeOutDeviceShortName = dev }
        if let sp = obj["output_is_spdif"] as? Bool { snap.isOutputtingToSpdif = sp }
        if let sd = obj["status_detail"] as? String { snap.statusDetail = sd }
        if let bh = (obj["virtual_cable_ready"] ?? obj["blackhole_ready"]) as? Bool { snap.blackHoleReady = bh }
        if let rg = obj["remote_gain"] as? Double { snap.remoteGain = rg }
        if let tb = obj["target_buffer_ms"] as? Int { snap.targetBufferMs = tb }
        vm.link = snap
    }

    let deadline = Date().addingTimeInterval(5.0)
    while Date() < deadline {
        RunLoop.main.run(until: Date().addingTimeInterval(0.05))
        if vm.online {
            RunLoop.main.run(until: Date().addingTimeInterval(0.15))
            break
        }
    }

    let hosting = NSHostingView(rootView: BeamControlCenterView(vm: vm))
    let win = NSWindow(
        contentRect: NSRect(x: -32000, y: -32000, width: 352, height: 520),
        styleMask: [.borderless],
        backing: .buffered,
        defer: false
    )
    win.appearance = NSAppearance(named: .darkAqua)
    win.isOpaque = false
    win.backgroundColor = .clear
    win.contentView = hosting
    win.orderBack(nil)

    let tabs: [(BeamTab, String)] = [
        (.dsp, "mac_tab_dsp.png"),
        (.link, "mac_tab_link.png"),
        (.push, "mac_tab_push.png"),
        (.hardware, "mac_tab_hw.png"),
    ]
    for (tab, fileName) in tabs {
        vm.selectedTab = tab
        RunLoop.main.run(until: Date().addingTimeInterval(0.12))
        hosting.invalidateIntrinsicContentSize()
        hosting.layoutSubtreeIfNeeded()
        let fit = hosting.fittingSize
        let w = max(352, ceil(fit.width))
        let h = max(260, ceil(fit.height))
        win.setFrame(NSRect(x: -32000, y: -32000, width: w, height: h), display: true)
        hosting.frame = NSRect(x: 0, y: 0, width: w, height: h)
        hosting.needsLayout = true
        hosting.layoutSubtreeIfNeeded()
        RunLoop.main.run(until: Date().addingTimeInterval(0.10))

        let pxW = Int(w * 2)
        let pxH = Int(h * 2)
        if let rep = NSBitmapImageRep(
            bitmapDataPlanes: nil,
            pixelsWide: pxW,
            pixelsHigh: pxH,
            bitsPerSample: 8,
            samplesPerPixel: 4,
            hasAlpha: true,
            isPlanar: false,
            colorSpaceName: .deviceRGB,
            bytesPerRow: 0,
            bitsPerPixel: 0
        ) {
            rep.size = NSSize(width: w, height: h)
            hosting.cacheDisplay(in: hosting.bounds, to: rep)
            if let png = rep.representation(using: .png, properties: [:]) {
                try? png.write(to: URL(fileURLWithPath: (outDir as NSString).appendingPathComponent(fileName)))
            }
        }
    }
    win.orderOut(nil)
    BeamTrayIconRenderer.savePreviewIcons(to: outDir)
}

@main
struct BeamMenuBarMain {
    static func main() {
        let args = CommandLine.arguments
        if let idx = args.firstIndex(of: "--render-preview"), idx + 1 < args.count {
            let outDir = args[idx + 1]
            MainActor.assumeIsolated {
                renderMacPreview(to: outDir)
            }
            return
        }
        let app = NSApplication.shared
        let delegate = BeamAppDelegate()
        app.delegate = delegate
        app.run()
    }
}
