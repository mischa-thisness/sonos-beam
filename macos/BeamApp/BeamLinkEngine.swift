import AudioToolbox
import AVFoundation
import CoreAudio
import CryptoKit
import Darwin
import Foundation

// MARK: - BeamLink Symmetrical Low-Latency UDP PCM Audio Bridge (macOS CoreAudio)
// Wire Protocol v2 (identical on macOS Beam.app, Windows BeamWin and BeamPixel):
//   every datagram is AES-256-GCM sealed under the shared link_key (layout at BeamLinkWire below)
//   UDP :18422  Audio "BLNK": interleaved int16 LE stereo 48 kHz (flags 0 desktop peer, 1 Android Direct UDP)
//   UDP :18423  Control "BLNC": heartbeat JSON (1 Hz RTT probing across Direct Ethernet > LAN Wi-Fi > Tailscale + remote role swap)
// Legacy unauthenticated v1 (16-byte "BLNK" ver=1 header, plain JSON control) is spoken only when
// link_key is empty and the user set link_allow_unauthenticated.

enum BeamLinkMode: String, CaseIterable {
    case auto = "auto"
    case host = "host"
    case client = "client"
    case off = "off"

    var label: String {
        switch self {
        case .auto: return "Auto"
        case .host: return "Primary"
        case .client: return "Secondary"
        case .off: return "Off"
        }
    }
}

enum BeamLinkActiveRole: String {
    case idle = "idle"
    case host = "host"
    case client = "client"
}

struct BeamLinkSnapshot: Equatable {
    var mode: BeamLinkMode = .auto
    var hostOutputMode: String = "follow" // follow | spdif
    var activeRole: BeamLinkActiveRole = .idle
    var peerName: String = "Peer"
    var peerOnline: Bool = false
    var peerHasSpdif: Bool = false
    var peerRole: String = "idle"
    var activeRouteIp: String = ""
    var activeRouteLabel: String = "Searching…"
    var activeOutDeviceName: String = ""
    var activeOutDeviceShortName: String = "Beam"
    var isOutputtingToSpdif: Bool = false
    var rttMs: Double = 0
    var targetBufferMs: Int = 10
    var currentBufferMs: Double = 0
    var remoteGain: Double = 1.0
    var remoteMuted: Bool = false
    var rxRms: Float = 0
    var txRms: Float = 0
    var packetsRx: UInt64 = 0
    var packetsTx: UInt64 = 0
    var underruns: UInt64 = 0
    var blackHoleReady: Bool = false
    var statusDetail: String = "Standby"
}

/// os_unfair_lock kept in stable heap memory. A stored `os_unfair_lock_s` property passed as `&lock`
/// goes through Swift's inout rules, which may hand the C function a temporary copy; Apple documents
/// that as unsafe for this lock type. Lock and unlock must happen on the same thread.
final class UnfairLock: @unchecked Sendable {
    private let pointer: os_unfair_lock_t

    init() {
        pointer = os_unfair_lock_t.allocate(capacity: 1)
        pointer.initialize(to: os_unfair_lock())
    }

    deinit {
        pointer.deinitialize(count: 1)
        pointer.deallocate()
    }

    @inline(__always) func lock() { os_unfair_lock_lock(pointer) }
    @inline(__always) func unlock() { os_unfair_lock_unlock(pointer) }
}

// Lock-free-style ring buffer with smooth fractional clock-drift compensation (10-30 ppm crystal match)
final class AdaptiveAudioRingBuffer: @unchecked Sendable {
    private let capacity: Int
    private let maxCreepFrames: Int
    private var left: [Float]
    private var right: [Float]
    private var writeIdx: Int = 0
    private var readPos: Double = 0.0
    private var availableFrames: Int = 0
    private var avgFill: Double
    private var primed: Bool = false
    private var fadeInRemaining: Int = 0
    private var lastL: Float = 0
    private var lastR: Float = 0
    private let lock = UnfairLock()

    var targetFrames: Int
    var underrunCount: UInt64 = 0
    var currentRms: Float = 0

    init(capacity: Int = 8192, targetFrames: Int = 480, maxCreepFrames: Int = 1920) {
        self.capacity = capacity
        self.targetFrames = targetFrames
        self.maxCreepFrames = maxCreepFrames
        self.avgFill = Double(targetFrames)
        self.left = [Float](repeating: 0, count: capacity)
        self.right = [Float](repeating: 0, count: capacity)
    }

    func reset() {
        lock.lock()
        writeIdx = 0
        readPos = 0.0
        availableFrames = 0
        primed = false
        fadeInRemaining = 0
        avgFill = Double(targetFrames)
        lastL = 0
        lastR = 0
        currentRms = 0
        underrunCount = 0
        lock.unlock()
    }

    func pushInt16Stereo(_ samples: UnsafePointer<Int16>, frameCount: Int) {
        guard frameCount > 0 else { return }
        lock.lock()
        let cap = capacity
        let maxAllowed = min(cap - 256, targetFrames + maxCreepFrames)
        if availableFrames + frameCount > maxAllowed {
            // Trim oldest excess back to targetFrames cleanly
            let drop = (availableFrames + frameCount) - targetFrames
            let actualDrop = min(drop, availableFrames)
            readPos = (readPos + Double(actualDrop)).truncatingRemainder(dividingBy: Double(cap))
            availableFrames -= actualDrop
        }

        let scale: Float = 1.0 / 32768.0
        var sumSq: Float = 0
        for i in 0..<frameCount {
            let l = Float(samples[i * 2]) * scale
            let r = Float(samples[i * 2 + 1]) * scale
            left[writeIdx] = l
            right[writeIdx] = r
            writeIdx += 1
            if writeIdx >= cap { writeIdx = 0 }
            sumSq += l * l + r * r
        }
        availableFrames += frameCount
        if !primed && availableFrames >= targetFrames {
            primed = true
            fadeInRemaining = 96 // 2 ms de-click ramp
        }
        let rms = sqrtf(sumSq / Float(max(1, frameCount * 2)))
        currentRms = currentRms * 0.7 + rms * 0.3
        lock.unlock()
    }

    private static func softClip(_ x: Float) -> Float {
        let knee: Float = 0.90
        let a = fabsf(x)
        if a <= knee { return x }
        let excess = a - knee
        let shaped = knee + 0.10 * (excess / (0.10 + excess))
        return x < 0 ? -shaped : shaped
    }

    func pullFloatStereo(outPtr: UnsafeMutablePointer<Float>, frameCount: Int, gain: Float, muted: Bool) -> Double {
        lock.lock()
        let cap = capacity
        let availNow = availableFrames

        if !primed || availNow < 4 {
            if primed {
                primed = false
                if currentRms >= 5e-4 || fabsf(lastL) >= 5e-4 || fabsf(lastR) >= 5e-4 {
                    underrunCount += 1
                }
            }
            // Smooth 2 ms tail decay to prevent pops on underrun/silence
            var l = lastL
            var r = lastR
            for i in 0..<frameCount {
                l *= 0.92
                r *= 0.92
                outPtr[i * 2] = l
                outPtr[i * 2 + 1] = r
            }
            lastL = fabsf(l) < 1e-5 ? 0 : l
            lastR = fabsf(r) < 1e-5 ? 0 : r
            currentRms = currentRms * 0.85
            if currentRms < 1e-4 { currentRms = 0 }
            lock.unlock()
            return 0.0
        }

        // Smooth crystal-drift tracking (+/- 0.15% max, inaudible)
        avgFill = avgFill * 0.992 + Double(availNow) * 0.008
        let err = avgFill - Double(targetFrames)
        var step = 1.0 + max(-0.0015, min(0.0015, err / 480_000.0))
        if abs(err) < 48.0 { step = 1.0 } // deadband +/- 1 ms = exact 1:1 unity playback

        let effectiveGain: Float = muted ? 0.0 : gain
        var consumed = 0
        var rp = readPos
        var didUnderrunThisBlock = false

        for i in 0..<frameCount {
            if availableFrames - consumed < 2 {
                // Mid-block underrun: smooth fade out (count once per block, not per sample)
                lastL *= 0.88
                lastR *= 0.88
                outPtr[i * 2] = lastL
                outPtr[i * 2 + 1] = lastR
                if !didUnderrunThisBlock && primed {
                    didUnderrunThisBlock = true
                    primed = false
                    if currentRms >= 5e-4 || fabsf(lastL) >= 5e-4 || fabsf(lastR) >= 5e-4 {
                        underrunCount += 1
                    }
                }
                continue
            }
            let idx0 = Int(rp) % cap
            let idx1 = (idx0 + 1) % cap
            let frac = Float(rp - floor(rp))
            var l = (left[idx0] * (1.0 - frac) + left[idx1] * frac) * effectiveGain
            var r = (right[idx0] * (1.0 - frac) + right[idx1] * frac) * effectiveGain

            if fadeInRemaining > 0 {
                let f = Float(96 - fadeInRemaining) / 96.0
                l *= f
                r *= f
                fadeInRemaining -= 1
            }

            l = Self.softClip(l)
            r = Self.softClip(r)

            outPtr[i * 2] = l
            outPtr[i * 2 + 1] = r
            lastL = l
            lastR = r

            let prevFloor = Int(floor(rp))
            rp += step
            let newFloor = Int(floor(rp))
            consumed += (newFloor - prevFloor)
            if rp >= Double(cap) { rp -= Double(cap) }
        }

        readPos = rp
        availableFrames = max(0, availableFrames - consumed)
        let fillMs = Double(availableFrames) / 48.0
        lock.unlock()
        return fillMs
    }

    /// Zero-allocation additive mixer into an already-populated float stereo buffer (with smooth soft-clip knee).
    func pullAndMixFloatStereo(into outPtr: UnsafeMutablePointer<Float>, frameCount: Int, gain: Float, muted: Bool) -> Double {
        lock.lock()
        let cap = capacity
        let availNow = availableFrames

        if !primed || availNow < 4 {
            if primed {
                primed = false
                if currentRms >= 5e-4 || fabsf(lastL) >= 5e-4 || fabsf(lastR) >= 5e-4 {
                    underrunCount += 1
                }
            }
            if lastL != 0 || lastR != 0 {
                var l = lastL
                var r = lastR
                for i in 0..<frameCount {
                    l *= 0.92
                    r *= 0.92
                    outPtr[i * 2] = Self.softClip(outPtr[i * 2] + l)
                    outPtr[i * 2 + 1] = Self.softClip(outPtr[i * 2 + 1] + r)
                }
                lastL = fabsf(l) < 1e-5 ? 0 : l
                lastR = fabsf(r) < 1e-5 ? 0 : r
            }
            currentRms = currentRms * 0.85
            if currentRms < 1e-4 { currentRms = 0 }
            lock.unlock()
            return 0.0
        }

        avgFill = avgFill * 0.992 + Double(availNow) * 0.008
        let err = avgFill - Double(targetFrames)
        var step = 1.0 + max(-0.0015, min(0.0015, err / 480_000.0))
        if abs(err) < 48.0 { step = 1.0 }

        let effectiveGain: Float = muted ? 0.0 : gain
        var consumed = 0
        var rp = readPos
        var didUnderrunThisBlock = false

        for i in 0..<frameCount {
            if availableFrames - consumed < 2 {
                lastL *= 0.88
                lastR *= 0.88
                outPtr[i * 2] = Self.softClip(outPtr[i * 2] + lastL)
                outPtr[i * 2 + 1] = Self.softClip(outPtr[i * 2 + 1] + lastR)
                if !didUnderrunThisBlock && primed {
                    didUnderrunThisBlock = true
                    primed = false
                    if currentRms >= 5e-4 || fabsf(lastL) >= 5e-4 || fabsf(lastR) >= 5e-4 {
                        underrunCount += 1
                    }
                }
                continue
            }
            let idx0 = Int(rp) % cap
            let idx1 = (idx0 + 1) % cap
            let frac = Float(rp - floor(rp))
            var l = (left[idx0] * (1.0 - frac) + left[idx1] * frac) * effectiveGain
            var r = (right[idx0] * (1.0 - frac) + right[idx1] * frac) * effectiveGain

            if fadeInRemaining > 0 {
                let f = Float(96 - fadeInRemaining) / 96.0
                l *= f
                r *= f
                fadeInRemaining -= 1
            }

            lastL = l
            lastR = r

            outPtr[i * 2] = Self.softClip(outPtr[i * 2] + l)
            outPtr[i * 2 + 1] = Self.softClip(outPtr[i * 2 + 1] + r)

            let prevFloor = Int(floor(rp))
            rp += step
            let newFloor = Int(floor(rp))
            consumed += (newFloor - prevFloor)
            if rp >= Double(cap) { rp -= Double(cap) }
        }

        readPos = rp
        availableFrames = max(0, availableFrames - consumed)
        let fillMs = Double(availableFrames) / 48.0
        lock.unlock()
        return fillMs
    }
}

final class BeamLinkEngine: @unchecked Sendable {
    static let audioPort: UInt16 = 18422
    static let ctrlPort: UInt16 = 18423
    static let sampleRate: Double = 48000.0
    static let packetFrames: Int = 192 // 4.0 ms @ 48 kHz -> 784 bytes UDP packet

    private var localPeerName: String = Host.current().localizedName?.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty == false
        ? (Host.current().localizedName?.trimmingCharacters(in: .whitespacesAndNewlines) ?? "Mac")
        : "Mac"
    private var remotePeerName: String = "Peer"

    // Prioritized candidate peer IPs loaded from ~/.config/sonos-beam/config.json (auto-probes all; picks lowest RTT)
    private var candidateIps: [(ip: String, label: String)] = []
    /// direct_link_cidr from config.json ("" = only link-local counts as Direct Ethernet).
    private var directLinkCIDR = ""

    private var routeStats: [String: (rttMs: Double, lastSeen: Date, label: String)] = [:]
    private let stateLock = NSLock()
    private let roleQueue = DispatchQueue(label: "us.thisness.beamlink.role")
    private let txAddrLock = UnfairLock()
    private var txAddr = sockaddr_in()
    private var txAddrValid = false
    private var txPacketBuf = [UInt8](repeating: 0, count: 16 + 192 * 4)

    private var mode: BeamLinkMode = .auto
    // Client (Secondary) role captures everything this Mac sends to BlackHole and streams it to the
    // peer. Unless the user opts in (link_allow_remote_capture), only the user's own choice of
    // Secondary starts it: Auto mode never follows the peer into it and a peer's set_mode "client"
    // request is refused.
    private(set) var allowRemoteCapture: Bool = false
    private var hostOutputMode: String = "follow" // follow | spdif
    private var activeRole: BeamLinkActiveRole = .idle
    private var activeOutDeviceName: String = ""
    private var localHasSpdif: Bool = false
    private var peerHasSpdif: Bool = false
    private var peerRole: String = "idle"
    private var peerMode: BeamLinkMode? = nil  // peer's advertised link mode; nil = not sent (older build)
    private var peerLastSeen: Date = .distantPast
    private var activeRouteIp: String = ""
    private var activeRouteLabel: String = "Searching…"
    private var activeRttMs: Double = 0

    private var remoteGain: Float = 1.0
    private var remoteMuted: Bool = false
    private var targetBufferMs: Int = 10
    private var currentBufferMs: Double = 0
    private var packetsRx: UInt64 = 0
    private var packetsTx: UInt64 = 0
    private var txSeq: UInt32 = 0
    private var txRms: Float = 0
    private var statusDetail: String = "Standby"
    // Set when :18422/:18423 could not be bound (another program holds them); shown instead of statusDetail.
    private var udpBindError: String?

    private var audioSock: Int32 = -1
    private var ctrlSock: Int32 = -1
    private var running = false

    private let ring = AdaptiveAudioRingBuffer()
    private let pixelRing = AdaptiveAudioRingBuffer(capacity: 16384, targetFrames: 2400, maxCreepFrames: 4800)
    private var pixelStreaming: Bool = false
    private var pixelGain: Float = 1.0
    private var pixelMuted: Bool = false
    private var pixelTargetBufferMs: Int = 50
    private var pixelBufferMs: Double = 0
    private var lastPixelRxTime: Date = .distantPast
    private var lastDirectPixelUdpTime: Date = .distantPast
    private var directPixelUdpSourceIp: String = ""
    private var directPixelUdpPacketsRx: UInt64 = 0
    private var directPixelUdpActiveFlag: Bool = false
    private var allowedPixelIPs: Set<String> = []

    // BeamLink v2 security: datagrams are sealed with the pairing key (link_key). Without a key
    // BeamLink UDP stays silent unless the user opted into legacy v1 (link_allow_unauthenticated).
    private var codec: BeamLinkCodec?
    private var legacyV1 = false
    private var linkKeyProblem = ""
    private let audioSender = BeamLinkSender()
    private let ctrlSender = BeamLinkSender()
    private let peerAudioReplay = BeamLinkReplayWindow()
    private let pixelAudioReplay = BeamLinkReplayWindow()
    private let ctrlReplay = BeamLinkReplayWindow()
    private var linkUdpEnabled: Bool { codec != nil || legacyV1 }
    private var outAU: AudioUnit?
    private var inAU: AudioUnit?
    private var activeOutDeviceId: AudioDeviceID = 0
    private var clientBlackHoleDeviceId: AudioDeviceID = 0
    private var clientBlackHoleListener: AudioObjectPropertyListenerBlock?
    private var clientCaptureBufFrames: UInt32 = 192
    private var clientSilenceProbeAfter: Date = .distantPast
    /// CoreAudio UID of the default output before the switch to BlackHole (also saved as link_restore_output).
    private var previousOutputBeforeClient: String?
    private var lastAudioRxTime: Date = .distantPast
    private var cachedBlackHoleReady: Bool = false
    private var lastEmittedKey: String = ""

    // Capture packetizer staging buffer
    private var txAccum = [Int16](repeating: 0, count: 192 * 2)
    private var txAccumFrames: Int = 0
    private var txSilentFrames: Int = 0
    private var captureBuf = [Float](repeating: 0, count: 4096)

    var onStateChanged: ((BeamLinkSnapshot) -> Void)?
    var onAudioDeviceChanged: (() -> Void)?
    var onDirectPixelUdpChanged: ((Bool) -> Void)?
    private var defaultOutListenerInstalled = false

    init() {
        let cfg = MacAudioHelper.loadConfig()
        if let m = cfg["link_mode"] as? String, let parsed = BeamLinkMode(rawValue: m) {
            mode = parsed
        }
        if let ho = cfg["link_host_output"] as? String, (ho == "follow" || ho == "spdif") {
            hostOutputMode = ho
        }
        allowRemoteCapture = (cfg["link_allow_remote_capture"] as? Bool) ?? false
        if let b = cfg["link_buffer_ms"] as? Int, [6, 10, 16].contains(b) {
            targetBufferMs = b
            ring.targetFrames = b * 48
        }
        if let g = cfg["link_remote_gain"] as? Double {
            remoteGain = Float(max(0.0, min(1.5, g)))
        }
        if let pg = cfg["pixel_gain"] as? Double {
            pixelGain = Float(max(0.0, min(1.5, pg)))
        }
        if let pm = cfg["pixel_muted"] as? Bool {
            pixelMuted = pm
        }
        if let pb = cfg["pixel_buffer_ms"] as? Int, [35, 50, 80].contains(pb) {
            pixelTargetBufferMs = pb
            pixelRing.targetFrames = pb * 48
        }
        if let ln = cfg["link_local_name"] as? String {
            let trimmed = ln.trimmingCharacters(in: .whitespacesAndNewlines)
            if !trimmed.isEmpty { localPeerName = trimmed }
        }
        if let pn = cfg["link_peer_name"] as? String {
            let trimmed = LanText.sanitize(pn)
            if !trimmed.isEmpty { remotePeerName = trimmed }
        }
        directLinkCIDR = ((cfg["direct_link_cidr"] as? String) ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        var seenPeerIps: Set<String> = []
        func addPeerCandidate(_ raw: String) {
            let ip = raw.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !ip.isEmpty, seenPeerIps.insert(ip).inserted else { return }
            candidateIps.append((ip, Self.classifyRouteLabel(ip, directLinkCIDR: directLinkCIDR)))
        }
        if let customIp = cfg["link_peer_ip"] as? String {
            addPeerCandidate(customIp)
        }
        if let peerIps = cfg["link_peer_ips"] as? [String] {
            for ip in peerIps { addPeerCandidate(ip) }
        }
        cachedBlackHoleReady = Self.findDevice(matching: "blackhole", isInput: true) != nil
        refreshAllowedPixelIPs(cfg: cfg)

        let rawKey = (cfg["link_key"] as? String) ?? ""
        if let key = BeamLinkWire.deriveKey(rawKey) {
            codec = BeamLinkCodec(key: key)
        } else if !rawKey.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            linkKeyProblem = "BeamLink off · link_key needs \(BeamLinkWire.minKeyChars)+ characters"
        } else if (cfg["link_allow_unauthenticated"] as? Bool) ?? false {
            legacyV1 = true
        } else {
            linkKeyProblem = "BeamLink off · set link_key (same on both computers)"
        }
    }

    func refreshAllowedPixelIPs(cfg: [String: Any]? = nil) {
        let config = cfg ?? MacAudioHelper.loadConfig()
        // No implicit 127.0.0.1: Direct UDP comes from the phone's own address, and the adb bridge
        // hands its PCM to the mixer in-process (pushPixelPCM), not over UDP.
        var ips: Set<String> = []
        if let lan = config["pixel_lan_ip"] as? String, !lan.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            ips.insert(lan.trimmingCharacters(in: .whitespacesAndNewlines))
        }
        if let ts = config["pixel_tailscale_ip"] as? String, !ts.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            ips.insert(ts.trimmingCharacters(in: .whitespacesAndNewlines))
        }
        if let extra = config["pixel_allowed_ips"] as? [String] {
            for ip in extra {
                let t = ip.trimmingCharacters(in: .whitespacesAndNewlines)
                if !t.isEmpty { ips.insert(t) }
            }
        }
        // pixel_bridge_config_path: an optional pixel-bridge config.json (lan_ip / tailscale_ip), read
        // only when set.
        let bridgePath = BeamConfigStore.expandUserPath(config["pixel_bridge_config_path"])
        if !bridgePath.isEmpty, let data = FileManager.default.contents(atPath: bridgePath),
           let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any] {
            if let lan = obj["lan_ip"] as? String, !lan.isEmpty { ips.insert(lan.trimmingCharacters(in: .whitespacesAndNewlines)) }
            if let ts = obj["tailscale_ip"] as? String, !ts.isEmpty { ips.insert(ts.trimmingCharacters(in: .whitespacesAndNewlines)) }
        }
        stateLock.lock()
        allowedPixelIPs = ips
        stateLock.unlock()
    }

    func isAllowedPixelIP(_ ip: String) -> Bool {
        guard !ip.isEmpty else { return false }
        stateLock.lock()
        let ok = allowedPixelIPs.contains(ip)
        stateLock.unlock()
        return ok
    }

    func directPixelUdpStats() -> (active: Bool, sourceIp: String, packetsRx: UInt64) {
        stateLock.lock()
        let active = Date().timeIntervalSince(lastDirectPixelUdpTime) < 3.5
        let ip = active ? directPixelUdpSourceIp : ""
        let pkts = directPixelUdpPacketsRx
        stateLock.unlock()
        return (active, ip, pkts)
    }

    private func isAnyPixelStreamingLocked(now: Date = Date()) -> Bool {
        pixelStreaming || now.timeIntervalSince(lastDirectPixelUdpTime) < 3.5
    }

    func start() {
        stateLock.lock()
        if running { stateLock.unlock(); return }
        running = true
        stateLock.unlock()

        audioSock = makeUDPSocket(port: Self.audioPort)
        ctrlSock = makeUDPSocket(port: Self.ctrlPort)
        if audioSock < 0 || ctrlSock < 0 {
            let msg = "BeamLink off · UDP :\(Self.audioPort)/:\(Self.ctrlPort) is in use by another program (restart Beam once it is free)"
            NSLog("BeamLinkEngine: %@", msg)
            stateLock.lock()
            udpBindError = msg
            stateLock.unlock()
        }
        installCoreAudioListeners()

        // These loops block in recvfrom/usleep for the life of the app, so each gets its own thread
        // instead of permanently parking workers of the shared GCD pool (SOAP sends, role callbacks).
        Self.startLoopThread("us.thisness.beamlink.audio-recv", qos: .userInteractive) { [weak self] in self?.audioRecvLoop() }
        Self.startLoopThread("us.thisness.beamlink.ctrl-recv", qos: .utility) { [weak self] in self?.ctrlRecvLoop() }
        Self.startLoopThread("us.thisness.beamlink.heartbeat", qos: .utility) { [weak self] in self?.heartbeatLoop() }
    }

    private static func startLoopThread(_ name: String, qos: QualityOfService, _ body: @escaping @Sendable () -> Void) {
        let thread = Thread(block: body)
        thread.name = name
        thread.qualityOfService = qos
        thread.start()
    }

    private func installCoreAudioListeners() {
        guard !defaultOutListenerInstalled else { return }
        defaultOutListenerInstalled = true
        var defAddr = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDefaultOutputDevice,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        AudioObjectAddPropertyListenerBlock(AudioObjectID(kAudioObjectSystemObject), &defAddr, roleQueue) { [weak self] _, _ in
            guard let self = self else { return }
            self.evaluateRoleSerial()
            DispatchQueue.main.async { self.onAudioDeviceChanged?() }
        }
        var devAddr = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDevices,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        AudioObjectAddPropertyListenerBlock(AudioObjectID(kAudioObjectSystemObject), &devAddr, roleQueue) { [weak self] _, _ in
            guard let self = self else { return }
            // Same predicate as MacAudioHelper.inspect (DeviceRoles), so the role cannot flip between the two.
            self.notifyLocalHardware(hasSpdif: Self.findSpdifOutputDevice() != nil)
            DispatchQueue.main.async { self.onAudioDeviceChanged?() }
        }
    }

    func setHostOutputMode(_ newMode: String) {
        let normalized = (newMode == "spdif" || newMode == "beam") ? "spdif" : "follow"
        stateLock.lock()
        let changed = (hostOutputMode != normalized)
        hostOutputMode = normalized
        stateLock.unlock()
        MacAudioHelper.updateConfig { $0["link_host_output"] = normalized }
        if changed { evaluateRole() } else { emitSnapshot(force: true) }
    }

    func notifyDefaultOutputChanged() {
        evaluateRole()
    }

    var isRoutingToSpdif: Bool {
        stateLock.lock()
        defer { stateLock.unlock() }
        if activeRole == .client { return false }
        if !activeOutDeviceName.isEmpty {
            return Self.isSpdifName(activeOutDeviceName)
        }
        return hostOutputMode == "spdif" && localHasSpdif
    }

    /// Whether a device known only by name is the S/PDIF adapter (DeviceRoles: pinned UID, then patterns).
    static func isSpdifName(_ name: String) -> Bool {
        DeviceRoles.roleOfName(name) == DeviceRolePolicy.spdif
    }

    /// The output that is the S/PDIF adapter (pinned device_role_spdif first, then name patterns), or nil.
    static func findSpdifOutputDevice() -> AudioDeviceID? {
        let roles = MacAudioHelper.deviceRoles()
        return outputDeviceIds().first {
            roles.classify(name: deviceName($0) ?? "", uid: deviceUID($0) ?? "") == DeviceRolePolicy.spdif
        }
    }

    /// Generic label for the S/PDIF adapter before an output is open.
    static let spdifPlaceholderName = "S/PDIF adapter"

    static func shortenDeviceName(_ name: String) -> String {
        if name.isEmpty { return "Output" }
        if isSpdifName(name) { return "Beam" }
        let low = name.lowercased()
        if low.contains("blackhole") { return "BlackHole" }
        if low.contains("external headphones") { return "Headphones" }
        if low.contains("macbook") && low.contains("speaker") { return "Mac Speakers" }
        return name.count > 20 ? String(name.prefix(20)) + "…" : name
    }

    func stop() {
        stateLock.lock()
        running = false
        stateLock.unlock()
        roleQueue.sync {
            self.stopAudioUnits(restoreOutput: true)
        }
        if audioSock >= 0 { Darwin.close(audioSock); audioSock = -1 }
        if ctrlSock >= 0 { Darwin.close(ctrlSock); ctrlSock = -1 }
    }

    // MARK: Public Control API

    func setMode(_ newMode: BeamLinkMode, syncPeer: Bool = false) {
        stateLock.lock()
        mode = newMode
        let pMode = peerMode
        stateLock.unlock()
        MacAudioHelper.updateConfig { $0["link_mode"] = newMode.rawValue }
        if syncPeer {
            if newMode == .host { sendPeerCommand("set_mode", value: "client") }
            else if newMode == .client { sendPeerCommand("set_mode", value: "host") }
            else if newMode == .auto { sendPeerCommand("set_mode", value: "auto") }
            // Switching off: a peer that may be sending to us (client or auto, or an older build that
            // does not report its mode) goes back to auto and re-evaluates now. A peer the user set
            // to Primary or Off keeps that choice; it never sends audio here anyway.
            else if newMode == .off && pMode != .host && pMode != .off { sendPeerCommand("set_mode", value: "auto") }
        }
        evaluateRole()
    }

    func swapRoles() {
        stateLock.lock()
        let cur = activeRole
        stateLock.unlock()
        if cur == .host {
            setMode(.client, syncPeer: true)
        } else {
            setMode(.host, syncPeer: true)
        }
    }

    /// True when swapRoles() would turn this Mac into the capturing client.
    var swapWouldStartCapture: Bool {
        stateLock.lock()
        defer { stateLock.unlock() }
        return activeRole == .host
    }

    func setTargetBufferMs(_ ms: Int) {
        let clamped = [6, 10, 16].contains(ms) ? ms : 10
        stateLock.lock()
        targetBufferMs = clamped
        ring.targetFrames = clamped * 48
        stateLock.unlock()
        MacAudioHelper.updateConfig { $0["link_buffer_ms"] = clamped }
        emitSnapshot()
    }

    func setRemoteGain(_ gain: Double) {
        let g = Float(max(0.0, min(1.5, gain)))
        stateLock.lock()
        remoteGain = g
        stateLock.unlock()
        MacAudioHelper.updateConfig { $0["link_remote_gain"] = Double(g) }
        emitSnapshot()
    }

    func setRemoteMuted(_ muted: Bool) {
        stateLock.lock()
        remoteMuted = muted
        stateLock.unlock()
        emitSnapshot()
    }

    // MARK: Native Pixel Raw-PCM Mixer Input (True BeamLink Parity)

    func pushPixelPCM(_ samples: UnsafePointer<Int16>, frameCount: Int) {
        guard frameCount > 0 else { return }
        stateLock.lock()
        lastPixelRxTime = Date()
        let needHostStart = (activeRole != .client && outAU == nil && running)
        stateLock.unlock()
        if needHostStart {
            ensureHostReceiverActive(allowWhenIdle: true)
        }
        pixelRing.pushInt16Stereo(samples, frameCount: frameCount)
    }

    func setPixelStreaming(_ active: Bool) {
        stateLock.lock()
        pixelStreaming = active
        if active { lastPixelRxTime = Date() }
        let curRole = activeRole
        stateLock.unlock()
        if active {
            if curRole == .client {
                ensureClientCaptureActive()
            } else {
                ensureHostReceiverActive(allowWhenIdle: true)
            }
        } else {
            pixelRing.reset()
            pixelBufferMs = 0
            evaluateRole()
        }
        emitSnapshot()
    }

    func setPixelGain(_ gain: Double) {
        let g = Float(max(0.0, min(1.5, gain)))
        stateLock.lock()
        pixelGain = g
        stateLock.unlock()
        MacAudioHelper.updateConfig { $0["pixel_gain"] = Double(g) }
    }

    func setPixelMuted(_ muted: Bool) {
        stateLock.lock()
        pixelMuted = muted
        stateLock.unlock()
        MacAudioHelper.updateConfig { $0["pixel_muted"] = muted }
    }

    func setPixelTargetBufferMs(_ ms: Int) {
        let clamped = [35, 50, 80].contains(ms) ? ms : 50
        stateLock.lock()
        pixelTargetBufferMs = clamped
        pixelRing.targetFrames = clamped * 48
        stateLock.unlock()
        MacAudioHelper.updateConfig { $0["pixel_buffer_ms"] = clamped }
    }

    func pixelMixStats() -> (rms: Float, fillMs: Double, underruns: UInt64, gain: Double, muted: Bool, targetBufferMs: Int, routeLabel: String) {
        stateLock.lock()
        let role = activeRole
        let outId = activeOutDeviceId
        let spdif = localHasSpdif
        let gain = Double(pixelGain)
        let muted = pixelMuted
        let tgt = pixelTargetBufferMs
        let fill = pixelBufferMs
        let peer = remotePeerName
        stateLock.unlock()

        let route: String
        if role == .client {
            route = "→ \(peer) (BeamLink)"
        } else if outId != 0, let name = Self.deviceName(outId) {
            route = "→ \(Self.shortenDeviceName(name))"
        } else if let pref = preferredHostOutputDevice(), let name = Self.deviceName(pref) {
            route = "→ \(Self.shortenDeviceName(name))"
        } else if spdif {
            route = "→ Beam"
        } else {
            route = "→ Selected Output"
        }
        return (pixelRing.currentRms, fill, pixelRing.underrunCount, gain, muted, tgt, route)
    }

    func notifyLocalHardware(hasSpdif: Bool) {
        let bhReady = Self.findDevice(matching: "blackhole", isInput: true) != nil
        stateLock.lock()
        let changed = (localHasSpdif != hasSpdif) || (cachedBlackHoleReady != bhReady)
        localHasSpdif = hasSpdif
        cachedBlackHoleReady = bhReady
        stateLock.unlock()
        if changed { evaluateRole() }
    }

    func snapshot() -> BeamLinkSnapshot {
        stateLock.lock()
        defer { stateLock.unlock() }
        let peerAlive = Date().timeIntervalSince(peerLastSeen) < 6.5
        let effName: String = {
            if !activeOutDeviceName.isEmpty { return activeOutDeviceName }
            if hostOutputMode == "spdif" && localHasSpdif { return Self.spdifPlaceholderName }
            if let defDev = preferredHostOutputDeviceLocked(mode: hostOutputMode), let n = Self.deviceName(defDev) { return n }
            return localHasSpdif ? Self.spdifPlaceholderName : "Output"
        }()
        let effIsSpdif = effName == Self.spdifPlaceholderName ? true : Self.isSpdifName(effName)
        return BeamLinkSnapshot(
            mode: mode,
            hostOutputMode: hostOutputMode,
            activeRole: activeRole,
            peerName: remotePeerName,
            peerOnline: peerAlive,
            peerHasSpdif: peerHasSpdif,
            peerRole: peerRole,
            activeRouteIp: activeRouteIp,
            activeRouteLabel: peerAlive ? activeRouteLabel : "Peer offline",
            activeOutDeviceName: effName,
            activeOutDeviceShortName: effIsSpdif ? "Beam" : Self.shortenDeviceName(effName),
            isOutputtingToSpdif: effIsSpdif,
            rttMs: peerAlive ? activeRttMs : 0,
            targetBufferMs: targetBufferMs,
            currentBufferMs: currentBufferMs,
            remoteGain: Double(remoteGain),
            remoteMuted: remoteMuted,
            rxRms: ring.currentRms,
            txRms: txRms,
            packetsRx: packetsRx,
            packetsTx: packetsTx,
            underruns: ring.underrunCount,
            blackHoleReady: cachedBlackHoleReady,
            statusDetail: udpBindError ?? statusDetail
        )
    }

    private func emitSnapshot(force: Bool = false) {
        let snap = snapshot()
        let key = "\(snap.mode.rawValue)|\(snap.hostOutputMode)|\(snap.activeRole.rawValue)|\(snap.activeOutDeviceShortName)|\(snap.isOutputtingToSpdif)|\(snap.peerOnline)|\(snap.peerHasSpdif)|\(snap.peerRole)|\(snap.activeRouteIp)|\(snap.targetBufferMs)|\(Int((snap.remoteGain * 100).rounded()))|\(snap.remoteMuted)|\(snap.blackHoleReady)|\(snap.statusDetail)"
        stateLock.lock()
        let changed = force || (key != lastEmittedKey)
        if changed { lastEmittedKey = key }
        stateLock.unlock()
        guard changed else { return }
        DispatchQueue.main.async { [weak self] in
            self?.onStateChanged?(snap)
        }
    }

    private func updateTxTarget(_ ip: String) {
        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = Self.audioPort.bigEndian
        let ok = !ip.isEmpty && inet_pton(AF_INET, ip, &addr.sin_addr) == 1
        txAddrLock.lock()
        txAddr = addr
        txAddrValid = ok
        txAddrLock.unlock()
    }

    func statusJSON() -> Data {
        let s = snapshot()
        let pxUdp = directPixelUdpStats()
        stateLock.lock()
        let hasSpdif = localHasSpdif
        stateLock.unlock()
        // Field names, types and rounding are the contract in docs/schemas/beamlink-status.schema.json,
        // shared with BeamLinkEngine.cs and read by BeamPixel; change all of them together.
        let dict: [String: Any] = [
            "local_peer": localPeerName,
            "remote_peer": s.peerName,
            "mode": s.mode.rawValue,
            "host_output_mode": s.hostOutputMode,
            "active_role": s.activeRole.rawValue,
            "peer_online": s.peerOnline,
            "local_has_spdif": hasSpdif,
            "peer_has_spdif": s.peerHasSpdif,
            "peer_role": s.peerRole,
            "route_ip": s.activeRouteIp,
            "route_label": s.activeRouteLabel,
            "output_device": s.activeOutDeviceName,
            "output_short": s.activeOutDeviceShortName,
            "output_is_spdif": s.isOutputtingToSpdif,
            "rtt_ms": (s.rttMs * 10).rounded() / 10.0,
            "target_buffer_ms": s.targetBufferMs,
            "current_buffer_ms": (s.currentBufferMs * 10).rounded() / 10.0,
            "remote_gain": (s.remoteGain * 100).rounded() / 100.0,
            "remote_muted": s.remoteMuted,
            "rx_rms": (Double(s.rxRms) * 10_000).rounded() / 10_000.0,
            "tx_rms": (Double(s.txRms) * 10_000).rounded() / 10_000.0,
            "packets_rx": s.packetsRx,
            "packets_tx": s.packetsTx,
            "underruns": s.underruns,
            // The capture device (BlackHole here, VB-CABLE on Windows) is ready. blackhole_ready is the
            // pre-schema name, kept as a deprecated alias for older readers.
            "virtual_cable_ready": s.blackHoleReady,
            "blackhole_ready": s.blackHoleReady,
            "pixel_direct_udp_active": pxUdp.active,
            "pixel_direct_udp_ip": pxUdp.sourceIp,
            "pixel_direct_udp_packets": pxUdp.packetsRx,
            "link_protocol": codec != nil ? "v2-aes-gcm" : (legacyV1 ? "v1-unauthenticated" : "off"),
            "status_detail": s.statusDetail,
        ]
        return (try? JSONSerialization.data(withJSONObject: dict, options: [.sortedKeys])) ?? Data("{}".utf8)
    }

    // MARK: Role State Machine

    private func evaluateRole() {
        roleQueue.async { [weak self] in
            self?.evaluateRoleSerial()
        }
    }

    private func evaluateRoleSerial() {
        let now = Date()
        stateLock.lock()
        let isRunning = running
        let m = mode
        let spdif = localHasSpdif
        let pAlive = now.timeIntervalSince(peerLastSeen) < 6.5
        let pSpdif = peerHasSpdif
        let pRole = peerRole
        let pMode = peerMode
        let oldRole = activeRole
        stateLock.unlock()

        guard isRunning else { return }

        let peerWantsAudio = Self.peerWantsAudio(peerAlive: pAlive, peerSpdif: pSpdif, peerRole: pRole, peerMode: pMode)
        let desired = Self.decideRole(mode: m, localSpdif: spdif, peerAlive: pAlive, peerSpdif: pSpdif,
                                      peerRole: pRole, peerMode: pMode, allowRemoteCapture: allowRemoteCapture)

        if desired == oldRole {
            // Lazy Host mode: keep HALOutput AudioUnit alive while EITHER Peer UDP or Android/Pixel PCM/Direct UDP is active!
            if desired != .client {
                stateLock.lock()
                let idleSec = Date().timeIntervalSince(lastAudioRxTime)
                let pxActive = isAnyPixelStreamingLocked()
                stateLock.unlock()
                if outAU != nil {
                    if !pxActive && (desired != .host || idleSec > 8.0) {
                        stopHostReceiverIdle()
                    } else if let target = preferredHostOutputDevice(), target != activeOutDeviceId {
                        startHostReceiver(deviceId: target)
                    }
                } else if pxActive {
                    if let target = preferredHostOutputDevice() {
                        startHostReceiver(deviceId: target)
                    }
                } else if desired == .idle {
                    stateLock.lock()
                    statusDetail = idleStatusLocked(mode: m, peerWantsAudio: peerWantsAudio)
                    stateLock.unlock()
                }
            } else {
                // Lazy Client (Secondary) mode: stop BlackHole capture AU after 5s silence so coreaudiod
                // drops to 0 Hz and releases PreventUserIdleSystemSleep!
                stateLock.lock()
                let pxActive = isAnyPixelStreamingLocked()
                stateLock.unlock()
                if inAU != nil && !pxActive && txSilentFrames >= 240_000 && Date() >= clientSilenceProbeAfter {
                    stopClientCaptureIdle()
                } else if inAU == nil && (pxActive || (clientBlackHoleDeviceId != 0 && Self.isDeviceRunningSomewhere(clientBlackHoleDeviceId))) {
                    let dev = clientBlackHoleDeviceId != 0 ? clientBlackHoleDeviceId : (Self.findDevice(matching: "blackhole", isInput: true) ?? 0)
                    if dev != 0 {
                        startClientCaptureUnit(deviceId: dev, bufferFrames: 192)
                    }
                }
            }
            emitSnapshot()
            return
        }

        stopAudioUnits(restoreOutput: (oldRole == .client))

        stateLock.lock()
        activeRole = desired
        let pxActiveAfterRoleChange = isAnyPixelStreamingLocked()
        stateLock.unlock()

        switch desired {
        case .host:
            if pxActiveAfterRoleChange, let dev = preferredHostOutputDevice() {
                startHostReceiver(deviceId: dev)
            } else {
                // On-demand Host standby: ZERO CoreAudio AudioUnits or 64-frame interrupts until audio arrives!
                stateLock.lock()
                statusDetail = "Standby (UDP :18422 on-demand)"
                stateLock.unlock()
            }
        case .client:
            startClientSender()
        case .idle:
            if pxActiveAfterRoleChange, let dev = preferredHostOutputDevice() {
                startHostReceiver(deviceId: dev)
            } else {
                stateLock.lock()
                statusDetail = idleStatusLocked(mode: m, peerWantsAudio: peerWantsAudio)
                txRms = 0
                currentBufferMs = 0
                stateLock.unlock()
            }
        }
        emitSnapshot()
    }

    /// True when the peer is online, not Off, and asks for audio (has SPDIF or is Primary).
    static func peerWantsAudio(peerAlive: Bool, peerSpdif: Bool, peerRole: String, peerMode: BeamLinkMode?) -> Bool {
        return peerAlive && peerMode != .off && (peerSpdif || peerRole == "host")
    }

    /// Role this Mac should take from its own link mode and the peer's last heartbeat. Pure, mirrors
    /// BeamLinkEngine.DecideRole in the Windows app (whose --smoke-test checks the decision table).
    static func decideRole(mode: BeamLinkMode, localSpdif: Bool, peerAlive: Bool, peerSpdif: Bool,
                           peerRole: String, peerMode: BeamLinkMode?, allowRemoteCapture: Bool) -> BeamLinkActiveRole {
        // A peer whose BeamLink is Off drops every PC audio packet, so never send to it. Older builds
        // do not report their mode (nil), and an Off machine on this build also advertises
        // has_spdif=false and role idle, so they are covered by the checks below as well.
        let peerReceives = peerAlive && peerMode != .off
        switch mode {
        case .off:
            return .idle
        case .host:
            return .host
        case .client:
            return peerReceives ? .client : .idle
        case .auto:
            // Auto becomes the capturing client only with link_allow_remote_capture; otherwise the
            // peer's heartbeat claims (has_spdif / role) never start capture on their own.
            if localSpdif { return .host }
            if peerWantsAudio(peerAlive: peerAlive, peerSpdif: peerSpdif, peerRole: peerRole, peerMode: peerMode) && allowRemoteCapture {
                return .client
            }
            return .idle
        }
    }

    /// has_spdif as sent to the peer. With BeamLink Off this Mac receives nothing, so it must not invite
    /// an Auto peer to send it audio (older peers ignore the mode field). Caller holds stateLock.
    private func advertisedSpdifLocked() -> Bool {
        return localHasSpdif && mode != .off
    }

    /// Status text for the idle role. Caller holds stateLock.
    private func idleStatusLocked(mode m: BeamLinkMode, peerWantsAudio: Bool) -> String {
        if m == .off { return "Disabled" }
        if !linkUdpEnabled { return linkKeyProblem }
        if m == .client {
            if peerMode == .off && Date().timeIntervalSince(peerLastSeen) < 6.5 { return "\(remotePeerName) has BeamLink off" }
            return "Waiting for \(remotePeerName)…"
        }
        if peerWantsAudio && !allowRemoteCapture { return "\(remotePeerName) is Primary · choose Secondary to send audio" }
        return "Waiting for peer / USB SPDIF"
    }

    private func ensureHostReceiverActive(allowWhenIdle: Bool = false) {
        roleQueue.async { [weak self] in
            guard let self = self else { return }
            self.stateLock.lock()
            let canStart = self.running && (self.activeRole == .host || (allowWhenIdle && self.activeRole == .idle && self.isAnyPixelStreamingLocked()))
            self.stateLock.unlock()
            guard canStart, self.outAU == nil else { return }
            if let dev = self.preferredHostOutputDevice() {
                self.startHostReceiver(deviceId: dev)
                self.emitSnapshot()
            }
        }
    }

    private func stopHostReceiverIdle() {
        stateLock.lock()
        let keepForPixel = isAnyPixelStreamingLocked()
        stateLock.unlock()
        if keepForPixel { return }

        let devToRestore = activeOutDeviceId
        stopAudioUnits(restoreOutput: false)
        // Restore standard low-CPU 512-frame hardware buffer when BeamLink & Pixel finish streaming
        if devToRestore != 0 {
            var bufFrames: UInt32 = 512
            var baddr = AudioObjectPropertyAddress(mSelector: kAudioDevicePropertyBufferFrameSize, mScope: kAudioDevicePropertyScopeOutput, mElement: kAudioObjectPropertyElementMain)
            AudioObjectSetPropertyData(devToRestore, &baddr, 0, nil, 4, &bufFrames)
        }
        stateLock.lock()
        if activeRole == .host {
            statusDetail = "Standby (UDP :18422 on-demand)"
        } else if activeRole == .idle {
            statusDetail = (mode == .off) ? "Disabled" : "Waiting for peer / USB SPDIF"
        }
        currentBufferMs = 0
        stateLock.unlock()
    }

    private func preferredHostOutputDevice() -> AudioDeviceID? {
        stateLock.lock()
        let hm = hostOutputMode
        stateLock.unlock()
        return preferredHostOutputDeviceLocked(mode: hm)
    }

    private func preferredHostOutputDeviceLocked(mode hm: String) -> AudioDeviceID? {
        if hm == "follow" {
            var addr = AudioObjectPropertyAddress(mSelector: kAudioHardwarePropertyDefaultOutputDevice, mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
            var dev: AudioDeviceID = 0
            var sz: UInt32 = 4
            if AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &addr, 0, nil, &sz, &dev) == noErr, dev != 0 {
                let name = (Self.deviceName(dev) ?? "").lowercased()
                if !name.contains("blackhole") && !name.contains("virtual") {
                    return dev
                }
            }
        }
        if let spdif = Self.findSpdifOutputDevice() { return spdif }
        var addr = AudioObjectPropertyAddress(mSelector: kAudioHardwarePropertyDefaultOutputDevice, mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
        var dev: AudioDeviceID = 0
        var sz: UInt32 = 4
        if AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &addr, 0, nil, &sz, &dev) == noErr, dev != 0 {
            return dev
        }
        return nil
    }

    private static func isBluetoothDevice(_ dev: AudioDeviceID) -> Bool {
        var taddr = AudioObjectPropertyAddress(mSelector: kAudioDevicePropertyTransportType, mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
        var transport: UInt32 = 0
        var sz: UInt32 = 4
        if AudioObjectGetPropertyData(dev, &taddr, 0, nil, &sz, &transport) == noErr {
            return transport == kAudioDeviceTransportTypeBluetooth || transport == kAudioDeviceTransportTypeBluetoothLE
        }
        return false
    }

    // MARK: CoreAudio Host Receiver (Zero extra latency to local Mac apps; mixes natively into Selected Output / USB SPDIF)

    private func startHostReceiver(deviceId: AudioDeviceID) {
        stopAudioUnits(restoreOutput: false)
        ring.reset()

        var desc = AudioComponentDescription(
            componentType: kAudioUnitType_Output,
            componentSubType: kAudioUnitSubType_HALOutput,
            componentManufacturer: kAudioUnitManufacturer_Apple,
            componentFlags: 0,
            componentFlagsMask: 0
        )
        guard let comp = AudioComponentFindNext(nil, &desc) else { return }
        var au: AudioUnit?
        guard AudioComponentInstanceNew(comp, &au) == noErr, let oau = au else { return }

        var dev = deviceId
        AudioUnitSetProperty(oau, kAudioOutputUnitProperty_CurrentDevice, kAudioUnitScope_Global, 0, &dev, 4)

        // Request low 64-frame (1.33ms) I/O buffer on wired/SPDIF devices; avoid forcing 64 frames on Bluetooth A2DP
        if !Self.isBluetoothDevice(dev) {
            var bufFrames: UInt32 = 64
            var baddr = AudioObjectPropertyAddress(mSelector: kAudioDevicePropertyBufferFrameSize, mScope: kAudioDevicePropertyScopeOutput, mElement: kAudioObjectPropertyElementMain)
            AudioObjectSetPropertyData(dev, &baddr, 0, nil, 4, &bufFrames)
        }

        var fmt = AudioStreamBasicDescription(
            mSampleRate: Self.sampleRate,
            mFormatID: kAudioFormatLinearPCM,
            mFormatFlags: kAudioFormatFlagIsFloat | kAudioFormatFlagIsPacked,
            mBytesPerPacket: 8,
            mFramesPerPacket: 1,
            mBytesPerFrame: 8,
            mChannelsPerFrame: 2,
            mBitsPerChannel: 32,
            mReserved: 0
        )
        AudioUnitSetProperty(oau, kAudioUnitProperty_StreamFormat, kAudioUnitScope_Input, 0, &fmt, UInt32(MemoryLayout<AudioStreamBasicDescription>.size))

        let selfPtr = Unmanaged.passUnretained(self).toOpaque()
        var cb = AURenderCallbackStruct(
            inputProc: { refCon, _, _, _, inNumberFrames, ioData -> OSStatus in
                let me = Unmanaged<BeamLinkEngine>.fromOpaque(refCon).takeUnretainedValue()
                guard let ioData = ioData, let ptr = ioData.pointee.mBuffers.mData?.assumingMemoryBound(to: Float.self) else {
                    return noErr
                }
                let fillMs = me.ring.pullFloatStereo(outPtr: ptr, frameCount: Int(inNumberFrames), gain: me.remoteGain, muted: me.remoteMuted)
                me.currentBufferMs = fillMs
                let pxFillMs = me.pixelRing.pullAndMixFloatStereo(into: ptr, frameCount: Int(inNumberFrames), gain: me.pixelGain, muted: me.pixelMuted)
                me.pixelBufferMs = pxFillMs
                return noErr
            },
            inputProcRefCon: selfPtr
        )
        AudioUnitSetProperty(oau, kAudioUnitProperty_SetRenderCallback, kAudioUnitScope_Input, 0, &cb, UInt32(MemoryLayout<AURenderCallbackStruct>.size))

        if AudioUnitInitialize(oau) == noErr && AudioOutputUnitStart(oau) == noErr {
            outAU = oau
            activeOutDeviceId = deviceId
            let rawName = Self.deviceName(deviceId) ?? "USB SPDIF"
            let shortName = Self.shortenDeviceName(rawName)
            stateLock.lock()
            activeOutDeviceName = rawName
            let now = Date()
            let peerLinked = (now.timeIntervalSince(peerLastSeen) < 6.5 && peerRole == "client") || now.timeIntervalSince(lastAudioRxTime) < 8.0
            let pxActive = isAnyPixelStreamingLocked(now: now)
            if pxActive && peerLinked {
                statusDetail = "\(remotePeerName) + Pixel → \(shortName)"
            } else if pxActive {
                statusDetail = "Pixel → \(shortName)"
            } else if peerLinked {
                statusDetail = "\(remotePeerName) → \(shortName)"
            } else {
                statusDetail = "Ready → \(shortName)"
            }
            stateLock.unlock()
        } else {
            AudioComponentInstanceDispose(oau)
            stateLock.lock()
            statusDetail = "CoreAudio output init failed"
            stateLock.unlock()
        }
    }

    // MARK: CoreAudio Client Sender (Lazy On-Demand BlackHole 2ch capture -> 4ms UDP PCM stream to peer host)

    static func isDeviceRunningSomewhere(_ dev: AudioDeviceID) -> Bool {
        var addr = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyDeviceIsRunningSomewhere,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var running: UInt32 = 0
        var sz = UInt32(MemoryLayout<UInt32>.size)
        guard AudioObjectGetPropertyData(dev, &addr, 0, nil, &sz, &running) == noErr else { return false }
        return running != 0
    }

    private func installBlackHoleActivityListener(deviceId: AudioDeviceID) {
        removeBlackHoleActivityListener()
        var addr = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyDeviceIsRunningSomewhere,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        let block: AudioObjectPropertyListenerBlock = { [weak self] _, _ in
            guard let self = self else { return }
            self.stateLock.lock()
            let isClient = (self.activeRole == .client && self.running)
            self.stateLock.unlock()
            guard isClient, self.inAU == nil else { return }
            if Self.isDeviceRunningSomewhere(deviceId) {
                self.startClientCaptureUnit(deviceId: deviceId, bufferFrames: 192)
                self.emitSnapshot()
            }
        }
        if AudioObjectAddPropertyListenerBlock(deviceId, &addr, roleQueue, block) == noErr {
            clientBlackHoleDeviceId = deviceId
            clientBlackHoleListener = block
        }
    }

    private func removeBlackHoleActivityListener() {
        if clientBlackHoleDeviceId != 0, let block = clientBlackHoleListener {
            var addr = AudioObjectPropertyAddress(
                mSelector: kAudioDevicePropertyDeviceIsRunningSomewhere,
                mScope: kAudioObjectPropertyScopeGlobal,
                mElement: kAudioObjectPropertyElementMain
            )
            AudioObjectRemovePropertyListenerBlock(clientBlackHoleDeviceId, &addr, roleQueue, block)
        }
        clientBlackHoleListener = nil
        clientBlackHoleDeviceId = 0
    }

    private func ensureClientCaptureActive() {
        roleQueue.async { [weak self] in
            guard let self = self else { return }
            self.stateLock.lock()
            let isClient = (self.activeRole == .client && self.running)
            self.stateLock.unlock()
            guard isClient else { return }
            let dev = self.clientBlackHoleDeviceId != 0 ? self.clientBlackHoleDeviceId : (Self.findDevice(matching: "blackhole", isInput: true) ?? 0)
            guard dev != 0 else { return }
            if self.inAU == nil {
                self.startClientCaptureUnit(deviceId: dev, bufferFrames: 192)
                self.emitSnapshot()
            } else if self.clientCaptureBufFrames > 192 {
                self.setClientBufferFrames(dev: dev, frames: 192)
            }
        }
    }

    private func setClientBufferFrames(dev: AudioDeviceID, frames: UInt32) {
        var bufFrames = frames
        var baddr = AudioObjectPropertyAddress(mSelector: kAudioDevicePropertyBufferFrameSize, mScope: kAudioDevicePropertyScopeInput, mElement: kAudioObjectPropertyElementMain)
        AudioObjectSetPropertyData(dev, &baddr, 0, nil, 4, &bufFrames)
        clientCaptureBufFrames = frames
    }

    private func stopClientCaptureIdle() {
        stateLock.lock()
        let keepForPixel = isAnyPixelStreamingLocked()
        stateLock.unlock()
        if keepForPixel { return }

        let bhDev = clientBlackHoleDeviceId
        if let iau = inAU {
            AudioOutputUnitStop(iau)
            AudioUnitUninitialize(iau)
            AudioComponentInstanceDispose(iau)
            inAU = nil
        }
        txSilentFrames = 0
        txAccumFrames = 0
        txRms = 0

        if bhDev != 0 {
            setClientBufferFrames(dev: bhDev, frames: 512)
            // Brief check: if another app (e.g. paused Chrome tab) still holds an output stream on BlackHole,
            // fall back to a low-CPU 512-frame (93.75 Hz, zero <2ms deadlines) monitor and re-probe every 15s;
            // otherwise stay 100% stopped (0 Hz coreaudiod, zero sleep assertion!) until DeviceIsRunningSomewhere fires.
            usleep(20_000)
            if Self.isDeviceRunningSomewhere(bhDev) {
                clientSilenceProbeAfter = Date().addingTimeInterval(15.0)
                startClientCaptureUnit(deviceId: bhDev, bufferFrames: 512)
                stateLock.lock()
                statusDetail = "Standby (512f idle → \(remotePeerName))"
                stateLock.unlock()
                return
            }
        }
        stateLock.lock()
        if activeRole == .client {
            statusDetail = "Standby (BlackHole → \(remotePeerName) on-demand)"
        }
        stateLock.unlock()
    }

    private func startClientSender() {
        stopAudioUnits(restoreOutput: false)
        guard let bhIn = Self.findDevice(matching: "blackhole", isInput: true) else {
            stateLock.lock()
            statusDetail = "BlackHole 2ch not found"
            stateLock.unlock()
            return
        }

        // BlackHole capture needs Microphone access. A denied grant makes capture return silence
        // instead of failing, so check it before the Mac output is switched away to BlackHole.
        switch AVCaptureDevice.authorizationStatus(for: .audio) {
        case .denied, .restricted:
            stateLock.lock()
            statusDetail = Self.microphoneDeniedStatus
            stateLock.unlock()
            return
        case .notDetermined:
            // Ask now. Capture stays silent until the user answers, so start the sender again on a yes.
            AVCaptureDevice.requestAccess(for: .audio) { [weak self] granted in
                guard granted, let self = self else { return }
                self.roleQueue.async {
                    self.stateLock.lock()
                    let stillClient = self.activeRole == .client
                    self.stateLock.unlock()
                    if stillClient { self.startClientSender() }
                }
            }
        default:
            break
        }

        // Remember the current default output by UID (in memory and in config.json, so a crash or kill
        // while Secondary can be undone at the next launch), then switch to silent BlackHole 2ch.
        let curDev = Self.defaultOutputDevice()
        if curDev != 0, !(Self.deviceName(curDev) ?? "").lowercased().contains("blackhole"),
           let uid = Self.deviceUID(curDev) {
            previousOutputBeforeClient = uid
            Self.persistRestoreOutput(uid)
        }
        if !Self.setDefaultOutput(deviceId: bhIn) {
            Self.switchMacOutput("BlackHole 2ch")
        }

        // Ensure BlackHole 2ch is at 48 kHz and unity 0 dB (100%, unmuted) so macOS doesn't attenuate by -28+ dB
        var sr: Double = Self.sampleRate
        var srAddr = AudioObjectPropertyAddress(mSelector: kAudioDevicePropertyNominalSampleRate, mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
        AudioObjectSetPropertyData(bhIn, &srAddr, 0, nil, 8, &sr)
        for scope in [kAudioDevicePropertyScopeOutput, kAudioDevicePropertyScopeInput] {
            var full: Float32 = 1.0
            var va = AudioObjectPropertyAddress(mSelector: kAudioDevicePropertyVolumeScalar, mScope: scope, mElement: 0)
            _ = AudioObjectSetPropertyData(bhIn, &va, 0, nil, 4, &full)
            var unmute: UInt32 = 0
            var ma = AudioObjectPropertyAddress(mSelector: kAudioDevicePropertyMute, mScope: scope, mElement: 0)
            _ = AudioObjectSetPropertyData(bhIn, &ma, 0, nil, 4, &unmute)
        }

        installBlackHoleActivityListener(deviceId: bhIn)

        stateLock.lock()
        let pxActive = isAnyPixelStreamingLocked()
        stateLock.unlock()

        if pxActive || Self.isDeviceRunningSomewhere(bhIn) {
            startClientCaptureUnit(deviceId: bhIn, bufferFrames: 192)
        } else {
            // Pure on-demand standby: ZERO AudioUnits, 0 Hz coreaudiod interrupts, macOS idle sleep unlocked!
            setClientBufferFrames(dev: bhIn, frames: 512)
            stateLock.lock()
            statusDetail = "Standby (BlackHole → \(remotePeerName) on-demand)"
            stateLock.unlock()
        }
    }

    static let microphoneDeniedStatus = "Microphone access is off for Beam: allow it in System Settings → Privacy & Security → Microphone, then choose Secondary again"

    private func startClientCaptureUnit(deviceId bhIn: AudioDeviceID, bufferFrames: UInt32) {
        let micAccess = AVCaptureDevice.authorizationStatus(for: .audio)
        if micAccess == .denied || micAccess == .restricted {
            stateLock.lock()
            statusDetail = Self.microphoneDeniedStatus
            stateLock.unlock()
            return
        }
        if let existing = inAU {
            AudioOutputUnitStop(existing)
            AudioUnitUninitialize(existing)
            AudioComponentInstanceDispose(existing)
            inAU = nil
        }

        var desc = AudioComponentDescription(
            componentType: kAudioUnitType_Output,
            componentSubType: kAudioUnitSubType_HALOutput,
            componentManufacturer: kAudioUnitManufacturer_Apple,
            componentFlags: 0,
            componentFlagsMask: 0
        )
        guard let comp = AudioComponentFindNext(nil, &desc) else { return }
        var au: AudioUnit?
        guard AudioComponentInstanceNew(comp, &au) == noErr, let iau = au else { return }

        var enableIO: UInt32 = 1
        var disableIO: UInt32 = 0
        AudioUnitSetProperty(iau, kAudioOutputUnitProperty_EnableIO, kAudioUnitScope_Input, 1, &enableIO, 4)
        AudioUnitSetProperty(iau, kAudioOutputUnitProperty_EnableIO, kAudioUnitScope_Output, 0, &disableIO, 4)

        var dev = bhIn
        AudioUnitSetProperty(iau, kAudioOutputUnitProperty_CurrentDevice, kAudioUnitScope_Global, 0, &dev, 4)

        // 192 frames (4.0 ms) matches Self.packetFrames 1:1 (zero extra latency, 3x fewer interrupts, 0 <2ms deadlines!)
        setClientBufferFrames(dev: dev, frames: bufferFrames)

        var fmt = AudioStreamBasicDescription(
            mSampleRate: Self.sampleRate,
            mFormatID: kAudioFormatLinearPCM,
            mFormatFlags: kAudioFormatFlagIsFloat | kAudioFormatFlagIsPacked,
            mBytesPerPacket: 8,
            mFramesPerPacket: 1,
            mBytesPerFrame: 8,
            mChannelsPerFrame: 2,
            mBitsPerChannel: 32,
            mReserved: 0
        )
        AudioUnitSetProperty(iau, kAudioUnitProperty_StreamFormat, kAudioUnitScope_Output, 1, &fmt, UInt32(MemoryLayout<AudioStreamBasicDescription>.size))

        txAccumFrames = 0
        txSilentFrames = 0
        let selfPtr = Unmanaged.passUnretained(self).toOpaque()
        var cb = AURenderCallbackStruct(
            inputProc: { refCon, ioActionFlags, inTimeStamp, inBusNumber, inNumberFrames, _ -> OSStatus in
                let me = Unmanaged<BeamLinkEngine>.fromOpaque(refCon).takeUnretainedValue()
                guard let iau = me.inAU else { return noErr }
                let n = Int(inNumberFrames)
                let needed = n * 2
                if me.captureBuf.count < needed { me.captureBuf = [Float](repeating: 0, count: needed) }
                let err = me.captureBuf.withUnsafeMutableBytes { raw -> OSStatus in
                    var abl = AudioBufferList(
                        mNumberBuffers: 1,
                        mBuffers: AudioBuffer(mNumberChannels: 2, mDataByteSize: UInt32(needed * 4), mData: raw.baseAddress)
                    )
                    return AudioUnitRender(iau, ioActionFlags, inTimeStamp, inBusNumber, inNumberFrames, &abl)
                }
                if err == noErr {
                    me.processCapturedFloatStereo(frameCount: n)
                }
                return err
            },
            inputProcRefCon: selfPtr
        )
        AudioUnitSetProperty(iau, kAudioOutputUnitProperty_SetInputCallback, kAudioUnitScope_Global, 0, &cb, UInt32(MemoryLayout<AURenderCallbackStruct>.size))

        if AudioUnitInitialize(iau) == noErr && AudioOutputUnitStart(iau) == noErr {
            inAU = iau
            stateLock.lock()
            statusDetail = (bufferFrames <= 192) ? "Streaming BlackHole → \(remotePeerName)" : "Standby (512f idle → \(remotePeerName))"
            stateLock.unlock()
        } else {
            AudioComponentInstanceDispose(iau)
            stateLock.lock()
            statusDetail = "BlackHole capture could not start (check BlackHole 2ch in Audio MIDI Setup)"
            stateLock.unlock()
        }
    }

    private func processCapturedFloatStereo(frameCount: Int) {
        // When Secondary (Client), mix Android/Pixel raw PCM into the outbound BlackHole stream -> peer host!
        let pxFill = captureBuf.withUnsafeMutableBufferPointer { buf -> Double in
            guard let base = buf.baseAddress else { return 0.0 }
            return pixelRing.pullAndMixFloatStereo(into: base, frameCount: frameCount, gain: pixelGain, muted: pixelMuted)
        }
        pixelBufferMs = pxFill

        var peak: Float = 0
        var sumSq: Float = 0
        for i in 0..<(frameCount * 2) {
            let v = captureBuf[i]
            let a = fabsf(v)
            if a > peak { peak = a }
            sumSq += v * v
        }
        let rms = sqrtf(sumSq / Float(max(1, frameCount * 2)))
        txRms = txRms * 0.7 + rms * 0.3

        // Silence gating after 1.5s of dead silence (wakes instantly on first non-zero sample)
        if peak < 1e-4 {
            txSilentFrames += frameCount
            if txSilentFrames > 72000 {
                txAccumFrames = 0
                return
            }
        } else {
            txSilentFrames = 0
            if clientCaptureBufFrames > 192 {
                let dev = clientBlackHoleDeviceId
                if dev != 0 {
                    roleQueue.async { [weak self] in
                        guard let self = self, self.inAU != nil, self.clientCaptureBufFrames > 192 else { return }
                        self.setClientBufferFrames(dev: dev, frames: 192)
                        self.stateLock.lock()
                        self.statusDetail = "Streaming BlackHole → \(self.remotePeerName)"
                        self.stateLock.unlock()
                        self.emitSnapshot()
                    }
                }
            }
        }

        for i in 0..<frameCount {
            let l = max(-1.0, min(1.0, captureBuf[i * 2]))
            let r = max(-1.0, min(1.0, captureBuf[i * 2 + 1]))
            txAccum[txAccumFrames * 2] = Int16(l * 32767.0)
            txAccum[txAccumFrames * 2 + 1] = Int16(r * 32767.0)
            txAccumFrames += 1
            if txAccumFrames >= Self.packetFrames {
                sendAudioPacket(frames: Self.packetFrames)
                txAccumFrames = 0
            }
        }
    }

    private func sendAudioPacket(frames: Int) {
        guard audioSock >= 0, linkUdpEnabled else { return }
        var addr = sockaddr_in()
        txAddrLock.lock()
        let ok = txAddrValid
        addr = txAddr
        txAddrLock.unlock()
        guard ok else { return }

        let totalBytes = 16 + frames * 4
        if txPacketBuf.count < totalBytes {
            txPacketBuf = [UInt8](repeating: 0, count: totalBytes)
        }
        txPacketBuf[0] = 0x42; txPacketBuf[1] = 0x4C; txPacketBuf[2] = 0x4E; txPacketBuf[3] = 0x4B // "BLNK"
        txPacketBuf[4] = 1 // version
        txPacketBuf[5] = 0 // int16 stereo
        let f16 = UInt16(frames)
        txPacketBuf[6] = UInt8(f16 & 0xFF)
        txPacketBuf[7] = UInt8((f16 >> 8) & 0xFF)
        let seq = txSeq
        txSeq &+= 1
        txPacketBuf[8] = UInt8(seq & 0xFF)
        txPacketBuf[9] = UInt8((seq >> 8) & 0xFF)
        txPacketBuf[10] = UInt8((seq >> 16) & 0xFF)
        txPacketBuf[11] = UInt8((seq >> 24) & 0xFF)
        let sr: UInt32 = 48000
        txPacketBuf[12] = UInt8(sr & 0xFF)
        txPacketBuf[13] = UInt8((sr >> 8) & 0xFF)
        txPacketBuf[14] = UInt8((sr >> 16) & 0xFF)
        txPacketBuf[15] = UInt8((sr >> 24) & 0xFF)

        txAccum.withUnsafeBytes { raw in
            guard let src = raw.baseAddress else { return }
            txPacketBuf.withUnsafeMutableBytes { dstRaw in
                guard let dst = dstRaw.baseAddress else { return }
                memcpy(dst.advanced(by: 16), src, frames * 4)
            }
        }

        if let codec = codec {
            let pcm = Data(txPacketBuf[16..<totalBytes])
            guard let sealed = codec.seal(magic: BeamLinkWire.audioMagic, flags: 0, frames: UInt16(frames), sender: audioSender,
                                          plaintext: pcm, unixSeconds: BeamLinkWire.nowUnixSeconds()) else { return }
            _ = sealed.withUnsafeBytes { raw in
                withUnsafePointer(to: &addr) {
                    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { sa in
                        Darwin.sendto(audioSock, raw.baseAddress, sealed.count, 0, sa, socklen_t(MemoryLayout<sockaddr_in>.size))
                    }
                }
            }
        } else {
            _ = txPacketBuf.withUnsafeBytes { raw in
                withUnsafePointer(to: &addr) {
                    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { sa in
                        Darwin.sendto(audioSock, raw.baseAddress, totalBytes, 0, sa, socklen_t(MemoryLayout<sockaddr_in>.size))
                    }
                }
            }
        }
        packetsTx &+= 1
    }

    private func stopAudioUnits(restoreOutput: Bool) {
        if let oau = outAU {
            AudioOutputUnitStop(oau)
            AudioUnitUninitialize(oau)
            AudioComponentInstanceDispose(oau)
            outAU = nil
            activeOutDeviceId = 0
            stateLock.lock()
            activeOutDeviceName = ""
            stateLock.unlock()
        }
        if let iau = inAU {
            AudioOutputUnitStop(iau)
            AudioUnitUninitialize(iau)
            AudioComponentInstanceDispose(iau)
            inAU = nil
        }
        ring.reset()
        if restoreOutput {
            removeBlackHoleActivityListener()
            // Only restore previous output if macOS is STILL on BlackHole (never clobber newly plugged-in Headphones!)
            Self.restoreOutputIfStillOnBlackHole(rememberedUID: previousOutputBeforeClient)
            previousOutputBeforeClient = nil
        }
    }

    // MARK: UDP Sockets & Control Loops

    private func makeUDPSocket(port: UInt16) -> Int32 {
        let fd = Darwin.socket(AF_INET, SOCK_DGRAM, 0)
        guard fd >= 0 else { return -1 }
        // No SO_REUSEADDR/SO_REUSEPORT: either would let another process co-bind the BeamLink ports
        // (on BSD sockets both permit duplicate UDP binds) and receive or race for datagrams.
        var rcvBuf: Int32 = 262144
        setsockopt(fd, SOL_SOCKET, SO_RCVBUF, &rcvBuf, socklen_t(MemoryLayout<Int32>.size))
        var tv = timeval(tv_sec: 1, tv_usec: 0)
        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = port.bigEndian
        addr.sin_addr.s_addr = INADDR_ANY
        let res = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        if res != 0 {
            Darwin.close(fd)
            return -1
        }
        return fd
    }

    private func sendUDP(_ fd: Int32, data: Data, ip: String, port: UInt16) {
        guard fd >= 0 else { return }
        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = port.bigEndian
        guard inet_pton(AF_INET, ip, &addr.sin_addr) == 1 else { return }
        _ = data.withUnsafeBytes { raw in
            withUnsafePointer(to: &addr) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { sa in
                    Darwin.sendto(fd, raw.baseAddress, data.count, 0, sa, socklen_t(MemoryLayout<sockaddr_in>.size))
                }
            }
        }
    }

    /// Sends one control message: sealed (v2) with a fresh nonce per datagram, or plain JSON in legacy v1.
    private func sendCtrl(_ json: Data, ip: String) {
        if let codec = codec {
            guard let sealed = codec.seal(magic: BeamLinkWire.controlMagic, flags: 0, frames: 0, sender: ctrlSender,
                                          plaintext: json, unixSeconds: BeamLinkWire.nowUnixSeconds()) else { return }
            sendUDP(ctrlSock, data: sealed, ip: ip, port: Self.ctrlPort)
        } else if legacyV1 {
            sendUDP(ctrlSock, data: json, ip: ip, port: Self.ctrlPort)
        }
    }

    private func isAllowedPeerIP(_ ip: String) -> Bool {
        // No implicit 127.0.0.1: every peer, local test setups included, is listed in link_peer_ips.
        stateLock.lock()
        let allowed = candidateIps.contains { $0.ip == ip }
        stateLock.unlock()
        return allowed
    }

    private func audioRecvLoop() {
        var buf = [UInt8](repeating: 0, count: 4096)
        var ipBuf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
        while running {
            guard audioSock >= 0 else { usleep(100_000); continue }
            var src = sockaddr_in()
            var srcLen = socklen_t(MemoryLayout<sockaddr_in>.size)
            let n = withUnsafeMutablePointer(to: &src) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { sa in
                    Darwin.recvfrom(audioSock, &buf, buf.count, 0, sa, &srcLen)
                }
            }
            if n < 20 { continue }
            guard buf[0] == 0x42 && buf[1] == 0x4C && buf[2] == 0x4E && buf[3] == 0x4B else { continue }
            let flags = buf[5]

            var sinAddr = src.sin_addr
            inet_ntop(AF_INET, &sinAddr, &ipBuf, socklen_t(INET_ADDRSTRLEN))
            let srcIp = String(cString: ipBuf)
            // Cheap source filter first (the header is cleartext), then authentication.
            guard flags == 1 ? isAllowedPixelIP(srcIp) : isAllowedPeerIP(srcIp) else { continue }

            let frames: Int
            let pcm: [UInt8]
            if let codec = codec {
                let nowSec = BeamLinkWire.nowUnixSeconds()
                guard let opened = buf.withUnsafeBytes({ raw in
                    codec.open(magic: BeamLinkWire.audioMagic, datagram: UnsafeRawBufferPointer(rebasing: raw[0..<n]), now: nowSec)
                }) else { continue }
                frames = Int(opened.header.frames)
                guard frames > 0, frames * 4 == opened.header.payloadLength else { continue }
                guard !audioSender.isOwnId(opened.header.senderId) else { continue } // our own packet reflected back
                let window = flags == 1 ? pixelAudioReplay : peerAudioReplay
                guard window.accept(opened.header, now: nowSec) else { continue }
                pcm = [UInt8](opened.plaintext)
            } else if legacyV1 {
                guard buf[4] == 1 else { continue }
                frames = Int(UInt16(buf[6]) | (UInt16(buf[7]) << 8))
                if frames <= 0 || 16 + frames * 4 > n { continue }
                pcm = Array(buf[16..<(16 + frames * 4)])
            } else {
                continue
            }

            // flags == 1: Direct Pixel UDP stream (BeamPixel Android app -> pixelRing, zero ADB required)
            if flags == 1 {
                let now = Date()
                var becameActive = false
                var needHostStart = false
                var needClientStart = false
                stateLock.lock()
                if !directPixelUdpActiveFlag {
                    directPixelUdpActiveFlag = true
                    becameActive = true
                }
                lastDirectPixelUdpTime = now
                lastPixelRxTime = now
                directPixelUdpSourceIp = srcIp
                directPixelUdpPacketsRx &+= 1
                needHostStart = (running && activeRole != .client && outAU == nil)
                needClientStart = (running && activeRole == .client && inAU == nil)
                stateLock.unlock()

                if needHostStart {
                    ensureHostReceiverActive(allowWhenIdle: true)
                } else if needClientStart {
                    ensureClientCaptureActive()
                }
                pcm.withUnsafeBytes { raw in
                    let pcmPtr = raw.baseAddress!.assumingMemoryBound(to: Int16.self)
                    pixelRing.pushInt16Stereo(pcmPtr, frameCount: frames)
                }
                if becameActive {
                    DispatchQueue.main.async { [weak self] in
                        self?.onDirectPixelUdpChanged?(true)
                    }
                    emitSnapshot()
                }
                continue
            }

            // flags == 0: Symmetrical Peer PC BeamLink UDP audio
            if activeRole == .host {
                stateLock.lock()
                lastAudioRxTime = Date()
                let needStart = (outAU == nil)
                stateLock.unlock()
                if needStart {
                    ensureHostReceiverActive()
                }
                pcm.withUnsafeBytes { raw in
                    let pcmPtr = raw.baseAddress!.assumingMemoryBound(to: Int16.self)
                    ring.pushInt16Stereo(pcmPtr, frameCount: frames)
                }
                packetsRx &+= 1
            }
        }
    }

    private func ctrlRecvLoop() {
        var buf = [UInt8](repeating: 0, count: 2048)
        while running {
            guard ctrlSock >= 0 else { usleep(100_000); continue }
            var src = sockaddr_in()
            var srcLen = socklen_t(MemoryLayout<sockaddr_in>.size)
            let n = withUnsafeMutablePointer(to: &src) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { sa in
                    Darwin.recvfrom(ctrlSock, &buf, buf.count, 0, sa, &srcLen)
                }
            }
            if n <= 0 { continue }
            var ipBuf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
            var sinAddr = src.sin_addr
            inet_ntop(AF_INET, &sinAddr, &ipBuf, socklen_t(INET_ADDRSTRLEN))
            let srcIp = String(cString: ipBuf)
            guard isAllowedPeerIP(srcIp) else { continue }

            let data: Data
            if let codec = codec {
                let nowSec = BeamLinkWire.nowUnixSeconds()
                guard let opened = buf.withUnsafeBytes({ raw in
                    codec.open(magic: BeamLinkWire.controlMagic, datagram: UnsafeRawBufferPointer(rebasing: raw[0..<n]), now: nowSec)
                }) else { continue }
                // Our own hb/pong/cmd reflected back (one key serves both directions) would otherwise be
                // obeyed, e.g. our "set_mode auto" sent while switching Off would switch us back on.
                guard !ctrlSender.isOwnId(opened.header.senderId) else { continue }
                guard ctrlReplay.accept(opened.header, now: nowSec) else { continue }
                data = opened.plaintext
            } else if legacyV1 {
                data = Data(buf[0..<n])
            } else {
                continue
            }
            guard let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
                  let kind = json["t"] as? String else { continue }

            let now = Date()
            if kind == "hb" {
                let ts = (json["ts"] as? Double) ?? 0
                let pName = LanText.sanitize(json["peer"] as? String)
                stateLock.lock()
                peerLastSeen = now
                peerHasSpdif = (json["has_spdif"] as? Bool) ?? false
                peerRole = LanText.sanitize(json["role"] as? String, fallback: "idle", maxLength: 16)
                peerMode = (json["mode"] as? String).flatMap { BeamLinkMode(rawValue: $0) }
                if !pName.isEmpty { remotePeerName = pName }
                let curRoute = activeRouteIp
                var updatedIp: String? = nil
                if curRoute.isEmpty {
                    activeRouteIp = srcIp
                    activeRouteLabel = labelForIp(srcIp)
                    updatedIp = srcIp
                }
                let localSpdif = advertisedSpdifLocked()
                let localRole = activeRole.rawValue
                let localMode = mode.rawValue
                stateLock.unlock()
                if let ip = updatedIp { updateTxTarget(ip) }

                // Reply immediately with pong for exact RTT measurement
                let pong: [String: Any] = [
                    "t": "pong",
                    "peer": localPeerName,
                    "has_spdif": localSpdif,
                    "role": localRole,
                    "mode": localMode,
                    "echo_ts": ts,
                ]
                if let pdata = try? JSONSerialization.data(withJSONObject: pong) {
                    sendCtrl(pdata, ip: srcIp)
                }
                evaluateRole()
            } else if kind == "pong" {
                let echoTs = (json["echo_ts"] as? Double) ?? 0
                let nowMs = now.timeIntervalSince1970 * 1000.0
                let rtt = max(0.1, min(500.0, nowMs - echoTs))
                let pName = LanText.sanitize(json["peer"] as? String)

                stateLock.lock()
                peerLastSeen = now
                peerHasSpdif = (json["has_spdif"] as? Bool) ?? false
                peerRole = LanText.sanitize(json["role"] as? String, fallback: "idle", maxLength: 16)
                peerMode = (json["mode"] as? String).flatMap { BeamLinkMode(rawValue: $0) }
                if !pName.isEmpty { remotePeerName = pName }
                routeStats[srcIp] = (rttMs: rtt, lastSeen: now, label: labelForIp(srcIp))
                pickBestRouteLocked(now: now)
                stateLock.unlock()
                evaluateRole()
            } else if kind == "cmd" {
                if let cmd = json["cmd"] as? String, cmd == "set_mode",
                   let val = json["value"] as? String, let parsed = BeamLinkMode(rawValue: val) {
                    // A peer may hand this Mac the receiving side, but it may not make it start
                    // capturing its audio unless the user opted in (link_allow_remote_capture).
                    if parsed == .client && !allowRemoteCapture {
                        stateLock.lock()
                        if activeRole != .client {
                            statusDetail = "\(remotePeerName) asked this Mac to send its audio · choose Secondary to allow"
                        }
                        stateLock.unlock()
                        emitSnapshot()
                    } else {
                        setMode(parsed, syncPeer: false)
                    }
                }
            }
        }
    }

    /// Same labels as NetRoutes.ClassifyRouteLabel in BeamWin.
    private static func classifyRouteLabel(_ ip: String, directLinkCIDR: String) -> String {
        if SonosDiscovery.isDirectLink(ip, directLinkCIDR: directLinkCIDR) { return "Direct Ethernet" }
        if ip.hasPrefix("100.") { return "Tailscale LAN" }
        if ip.hasPrefix("192.168.") || ip.hasPrefix("10.") || ip.hasPrefix("172.") { return "LAN Wi-Fi" }
        return "LAN"
    }

    private func labelForIp(_ ip: String) -> String {
        for c in candidateIps where c.ip == ip { return c.label }
        return Self.classifyRouteLabel(ip, directLinkCIDR: directLinkCIDR)
    }

    private func pickBestRouteLocked(now: Date) {
        let fresh = routeStats.filter { now.timeIntervalSince($0.value.lastSeen) < 4.0 }
        if let best = fresh.min(by: { $0.value.rttMs < $1.value.rttMs }) {
            let changed = (activeRouteIp != best.key)
            activeRouteIp = best.key
            activeRouteLabel = best.value.label
            activeRttMs = (best.value.rttMs * 10).rounded() / 10.0
            if changed { updateTxTarget(best.key) }
        }
    }

    private func sendPeerCommand(_ cmd: String, value: String) {
        let payload: [String: Any] = ["t": "cmd", "cmd": cmd, "value": value]
        guard let data = try? JSONSerialization.data(withJSONObject: payload) else { return }
        stateLock.lock()
        var targets = Set(candidateIps.map { $0.ip })
        if !activeRouteIp.isEmpty { targets.insert(activeRouteIp) }
        stateLock.unlock()
        for ip in targets { sendCtrl(data, ip: ip) }
    }

    private func heartbeatLoop() {
        while running {
            let now = Date()
            let nowMs = now.timeIntervalSince1970 * 1000.0
            var directUdpExpired = false
            stateLock.lock()
            let peerAlive = now.timeIntervalSince(peerLastSeen) < 6.5
            let pxUdpActiveNow = now.timeIntervalSince(lastDirectPixelUdpTime) < 3.5
            if directPixelUdpActiveFlag && !pxUdpActiveNow {
                directPixelUdpActiveFlag = false
                directUdpExpired = true
                pixelRing.reset()
                pixelBufferMs = 0
            }
            let hasActiveAudio = (outAU != nil || inAU != nil || pixelStreaming || pxUdpActiveNow)
            let hb: [String: Any] = [
                "t": "hb",
                "peer": localPeerName,
                "has_spdif": advertisedSpdifLocked(),
                "role": activeRole.rawValue,
                "mode": mode.rawValue,
                "ts": nowMs,
            ]
            let cands = candidateIps.map { $0.ip }
            pickBestRouteLocked(now: now)
            stateLock.unlock()

            if linkUdpEnabled, let data = try? JSONSerialization.data(withJSONObject: hb) {
                for ip in cands {
                    sendCtrl(data, ip: ip)
                }
            }
            if directUdpExpired {
                DispatchQueue.main.async { [weak self] in
                    self?.onDirectPixelUdpChanged?(false)
                }
            }
            evaluateRole()
            // Back off idle peer discovery heartbeat from 1 Hz -> 0.33 Hz when peer is offline and no stream is active
            usleep((peerAlive || hasActiveAudio) ? 1_000_000 : 3_000_000)
        }
    }

    // MARK: CoreAudio Device Lookup Helpers

    static func deviceName(_ dev: AudioDeviceID) -> String? {
        var naddr = AudioObjectPropertyAddress(mSelector: kAudioObjectPropertyName, mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
        var cfStr: Unmanaged<CFString>?
        var nsz = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
        guard AudioObjectGetPropertyData(dev, &naddr, 0, nil, &nsz, &cfStr) == noErr,
              let name = cfStr?.takeRetainedValue() as String? else { return nil }
        return name
    }

    static func findDevice(matching needle: String, isInput: Bool) -> AudioDeviceID? {
        var addr = AudioObjectPropertyAddress(mSelector: kAudioHardwarePropertyDevices, mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
        var sz: UInt32 = 0
        guard AudioObjectGetPropertyDataSize(AudioObjectID(kAudioObjectSystemObject), &addr, 0, nil, &sz) == noErr else { return nil }
        var devs = [AudioDeviceID](repeating: 0, count: Int(sz) / 4)
        guard AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &addr, 0, nil, &sz, &devs) == noErr else { return nil }
        let scope = isInput ? kAudioDevicePropertyScopeInput : kAudioDevicePropertyScopeOutput
        let lowerNeedle = needle.lowercased()
        var partialMatch: AudioDeviceID? = nil
        for d in devs {
            var saddr = AudioObjectPropertyAddress(mSelector: kAudioDevicePropertyStreams, mScope: scope, mElement: kAudioObjectPropertyElementMain)
            var ssz: UInt32 = 0
            if AudioObjectGetPropertyDataSize(d, &saddr, 0, nil, &ssz) != noErr || ssz == 0 { continue }
            var naddr = AudioObjectPropertyAddress(mSelector: kAudioObjectPropertyName, mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
            var cfStr: Unmanaged<CFString>?
            var nsz = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
            if AudioObjectGetPropertyData(d, &naddr, 0, nil, &nsz, &cfStr) == noErr,
               let name = cfStr?.takeRetainedValue() as String? {
                if name.lowercased() == lowerNeedle { return d }
                if partialMatch == nil && name.lowercased().contains(lowerNeedle) {
                    partialMatch = d
                }
            }
        }
        return partialMatch
    }

    /// CoreAudio UID of a device: stable across reboots and replugs, unlike AudioDeviceID or the name.
    static func deviceUID(_ dev: AudioDeviceID) -> String? {
        var uaddr = AudioObjectPropertyAddress(mSelector: kAudioDevicePropertyDeviceUID, mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
        var cfStr: Unmanaged<CFString>?
        var usz = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
        guard AudioObjectGetPropertyData(dev, &uaddr, 0, nil, &usz, &cfStr) == noErr,
              let uid = cfStr?.takeRetainedValue() as String?, !uid.isEmpty else { return nil }
        return uid
    }

    /// Every device that has output streams, in CoreAudio order.
    static func outputDeviceIds() -> [AudioDeviceID] {
        var addr = AudioObjectPropertyAddress(mSelector: kAudioHardwarePropertyDevices, mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
        var sz: UInt32 = 0
        guard AudioObjectGetPropertyDataSize(AudioObjectID(kAudioObjectSystemObject), &addr, 0, nil, &sz) == noErr else { return [] }
        var devs = [AudioDeviceID](repeating: 0, count: Int(sz) / 4)
        guard AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &addr, 0, nil, &sz, &devs) == noErr else { return [] }
        return devs.filter { d in
            var saddr = AudioObjectPropertyAddress(mSelector: kAudioDevicePropertyStreams, mScope: kAudioDevicePropertyScopeOutput, mElement: kAudioObjectPropertyElementMain)
            var ssz: UInt32 = 0
            return AudioObjectGetPropertyDataSize(d, &saddr, 0, nil, &ssz) == noErr && ssz > 0
        }
    }

    static func findOutputDevice(uid: String) -> AudioDeviceID? {
        guard !uid.isEmpty else { return nil }
        return outputDeviceIds().first { deviceUID($0) == uid }
    }

    /// The Mac's own speakers (or line out), found by transport type so it works on every model and language.
    static func builtInOutputDevice() -> AudioDeviceID? {
        return outputDeviceIds().first { d in
            var taddr = AudioObjectPropertyAddress(mSelector: kAudioDevicePropertyTransportType, mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
            var transport: UInt32 = 0
            var tsz = UInt32(MemoryLayout<UInt32>.size)
            guard AudioObjectGetPropertyData(d, &taddr, 0, nil, &tsz, &transport) == noErr else { return false }
            return transport == UInt32(kAudioDeviceTransportTypeBuiltIn)
        }
    }

    static func defaultOutputDevice() -> AudioDeviceID {
        var addr = AudioObjectPropertyAddress(mSelector: kAudioHardwarePropertyDefaultOutputDevice, mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
        var dev: AudioDeviceID = 0
        var sz = UInt32(MemoryLayout<AudioDeviceID>.size)
        guard AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &addr, 0, nil, &sz, &dev) == noErr else { return 0 }
        return dev
    }

    /// Makes `dev` the default output and the system (alert) output. True when the default output changed.
    @discardableResult
    static func setDefaultOutput(deviceId: AudioDeviceID) -> Bool {
        guard deviceId != 0 else { return false }
        var devId = deviceId
        var outAddr = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDefaultOutputDevice,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        let ok = AudioObjectSetPropertyData(
            AudioObjectID(kAudioObjectSystemObject),
            &outAddr,
            0,
            nil,
            UInt32(MemoryLayout<AudioDeviceID>.size),
            &devId
        ) == noErr
        var sysAddr = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDefaultSystemOutputDevice,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        _ = AudioObjectSetPropertyData(
            AudioObjectID(kAudioObjectSystemObject),
            &sysAddr,
            0,
            nil,
            UInt32(MemoryLayout<AudioDeviceID>.size),
            &devId
        )
        return ok
    }

    // MARK: Output restore after Secondary (client) role

    /// config.json key holding the CoreAudio UID of the output that was the default before Beam
    /// switched to BlackHole. It is written before the switch, so a crash, kill or forced quit while
    /// Secondary can still be undone at the next launch.
    static let restoreOutputConfigKey = "link_restore_output"

    static func persistRestoreOutput(_ uid: String) {
        let stored = (MacAudioHelper.loadConfig()[restoreOutputConfigKey] as? String) ?? ""
        guard stored != uid else { return }
        MacAudioHelper.updateConfig { $0[restoreOutputConfigKey] = uid }
    }

    /// Leaves BlackHole if it is still the default output (never clobbers an output the user picked
    /// meanwhile). Target order: the S/PDIF adapter (the Beam), the output that was the default before
    /// the switch (by UID, falling back to the persisted UID), the built-in output, then any real output.
    /// The persisted UID is cleared afterwards either way.
    static func restoreOutputIfStillOnBlackHole(rememberedUID: String?) {
        let persisted = (MacAudioHelper.loadConfig()[restoreOutputConfigKey] as? String) ?? ""
        let cur = defaultOutputDevice()
        if cur != 0, (deviceName(cur) ?? "").lowercased().contains("blackhole") {
            let outputs = outputDeviceIds()
            let uid = (rememberedUID?.isEmpty == false) ? rememberedUID! : persisted
            var target: AudioDeviceID? = findSpdifOutputDevice()
            if target == nil, let prev = findOutputDevice(uid: uid), !(deviceName(prev) ?? "").lowercased().contains("blackhole") {
                target = prev
            }
            if target == nil { target = builtInOutputDevice() }
            if target == nil {
                target = outputs.first { !MacAudioState.isVirtualName(deviceName($0) ?? "") }
            }
            if let t = target { setDefaultOutput(deviceId: t) }
        }
        if !persisted.isEmpty {
            MacAudioHelper.updateConfig { $0[restoreOutputConfigKey] = "" }
        }
    }

    /// Call once at launch, before the engine starts: undoes a BlackHole switch that an earlier run
    /// could not undo (crash, kill -9, forced quit). Does nothing when no restore target was saved.
    static func restoreOutputLeftByPreviousRun() {
        let persisted = (MacAudioHelper.loadConfig()[restoreOutputConfigKey] as? String) ?? ""
        guard !persisted.isEmpty else { return }
        restoreOutputIfStillOnBlackHole(rememberedUID: persisted)
    }

    static func switchMacOutput(_ name: String) {
        // Fast zero-subprocess native CoreAudio default output switching (matches Windows COM IPolicyConfig)
        if let devId = findDevice(matching: name, isInput: false) {
            if setDefaultOutput(deviceId: devId) { return }
        }
        // Fallback to SwitchAudioSource if installed
        let swPath = "/opt/homebrew/bin/SwitchAudioSource"
        guard FileManager.default.isExecutableFile(atPath: swPath) else { return }
        let p = Process()
        p.executableURL = URL(fileURLWithPath: swPath)
        p.arguments = ["-t", "output", "-s", name]
        p.standardOutput = Pipe()
        p.standardError = Pipe()
        try? p.run()
        p.waitUntilExit()
    }
}

// MARK: - BeamLink v2 Crypto (byte-for-byte the same as windows/BeamWin/Services/BeamLinkCrypto.cs)
//
//   0..3    magic    "BLNK" audio (:18422) | "BLNC" control (:18423)
//   4       version  2
//   5       flags    audio: 0 desktop peer, 1 Android Direct UDP; control: 0
//   6..7    frames   u16 LE, PCM frames in the payload (control: 0)
//   8..19   nonce    sender id (8 random bytes, new each time a sender starts) + counter u32 LE
//   20..23  time     u32 LE, sender clock in Unix seconds
//   24..    payload  AES-256-GCM ciphertext (audio: frames * 4 bytes int16 LE stereo; control: UTF-8 JSON)
//   last 16 tag      GCM tag; bytes 0..23 are the associated data
//
//   key = HMAC-SHA256(key: UTF-8(link_key trimmed), message: "BeamLink v2 AES-256-GCM")

enum BeamLinkWire {
    static let version: UInt8 = 2
    static let headerBytes = 24
    static let tagBytes = 16
    static let overhead = 40
    static let minKeyChars = 16
    static let maxClockSkewSeconds: Int64 = 300
    static let audioMagic: [UInt8] = [0x42, 0x4C, 0x4E, 0x4B] // "BLNK"
    static let controlMagic: [UInt8] = [0x42, 0x4C, 0x4E, 0x43] // "BLNC"

    /// AES-256 key for a pairing key, or nil when it is missing or shorter than minKeyChars.
    static func deriveKey(_ linkKey: String?) -> SymmetricKey? {
        let trimmed = (linkKey ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        guard trimmed.utf16.count >= minKeyChars else { return nil }
        let mac = HMAC<SHA256>.authenticationCode(
            for: Data("BeamLink v2 AES-256-GCM".utf8),
            using: SymmetricKey(data: Data(trimmed.utf8))
        )
        return SymmetricKey(data: Data(mac))
    }

    static func nowUnixSeconds() -> Int64 { Int64(Date().timeIntervalSince1970) }

    static func readLE(_ b: UnsafeRawBufferPointer, _ offset: Int, _ count: Int) -> UInt64 {
        var v: UInt64 = 0
        for i in 0..<count { v |= UInt64(b[offset + i]) << (8 * UInt64(i)) }
        return v
    }

    static func writeLE(_ b: inout [UInt8], _ offset: Int, _ value: UInt64, _ count: Int) {
        for i in 0..<count { b[offset + i] = UInt8(truncatingIfNeeded: value >> (8 * UInt64(i))) }
    }
}

struct BeamLinkHeader {
    let flags: UInt8
    let frames: UInt16
    let senderId: UInt64
    let counter: UInt32
    let unixSeconds: UInt32
    let payloadLength: Int
}

/// Nonce source of one sending socket: random sender id plus a counter that never repeats.
final class BeamLinkSender: @unchecked Sendable {
    private let lock = NSLock()
    private var senderId: UInt64 = UInt64.random(in: UInt64.min...UInt64.max)
    private var counter: UInt32 = 0

    func nextNonce() -> (senderId: UInt64, counter: UInt32) {
        lock.lock()
        defer { lock.unlock() }
        if counter == UInt32.max {
            senderId = UInt64.random(in: UInt64.min...UInt64.max)
            counter = 0
        }
        let c = counter
        counter += 1
        return (senderId, c)
    }

    /// True when `id` is this sender's own id. Both directions share one key, so receivers drop such
    /// datagrams: they are this Mac's own packets reflected back by a spoofer.
    func isOwnId(_ id: UInt64) -> Bool {
        lock.lock()
        defer { lock.unlock() }
        return id == senderId
    }
}

/// Seals and opens BeamLink v2 datagrams. Thread-safe (CryptoKit calls are stateless).
final class BeamLinkCodec: @unchecked Sendable {
    private let key: SymmetricKey

    init(key: SymmetricKey) {
        self.key = key
    }

    func seal(magic: [UInt8], flags: UInt8, frames: UInt16, sender: BeamLinkSender, plaintext: Data, unixSeconds: Int64) -> Data? {
        var header = [UInt8](repeating: 0, count: BeamLinkWire.headerBytes)
        for i in 0..<4 { header[i] = magic[i] }
        header[4] = BeamLinkWire.version
        header[5] = flags
        BeamLinkWire.writeLE(&header, 6, UInt64(frames), 2)
        let n = sender.nextNonce()
        BeamLinkWire.writeLE(&header, 8, n.senderId, 8)
        BeamLinkWire.writeLE(&header, 16, UInt64(n.counter), 4)
        BeamLinkWire.writeLE(&header, 20, UInt64(truncatingIfNeeded: unixSeconds), 4)
        guard let nonce = try? AES.GCM.Nonce(data: Data(header[8..<20])),
              let box = try? AES.GCM.seal(plaintext, using: key, nonce: nonce, authenticating: Data(header)) else {
            return nil
        }
        var out = Data(header)
        out.append(box.ciphertext)
        out.append(box.tag)
        return out
    }

    /// Authenticates and decrypts a datagram. nil for a wrong magic or version, a timestamp more
    /// than maxClockSkewSeconds from now, or a failed tag.
    func open(magic: [UInt8], datagram: UnsafeRawBufferPointer, now: Int64) -> (header: BeamLinkHeader, plaintext: Data)? {
        let n = datagram.count
        guard n >= BeamLinkWire.overhead else { return nil }
        for i in 0..<4 where datagram[i] != magic[i] { return nil }
        guard datagram[4] == BeamLinkWire.version else { return nil }
        let ts = UInt32(BeamLinkWire.readLE(datagram, 20, 4))
        guard abs(now - Int64(ts)) <= BeamLinkWire.maxClockSkewSeconds else { return nil }
        let len = n - BeamLinkWire.overhead
        let headerData = Data(datagram[0..<BeamLinkWire.headerBytes])
        guard let nonce = try? AES.GCM.Nonce(data: Data(datagram[8..<20])),
              let box = try? AES.GCM.SealedBox(
                nonce: nonce,
                ciphertext: Data(datagram[BeamLinkWire.headerBytes..<(BeamLinkWire.headerBytes + len)]),
                tag: Data(datagram[(BeamLinkWire.headerBytes + len)..<n])
              ),
              let plain = try? AES.GCM.open(box, using: key, authenticating: headerData) else {
            return nil
        }
        let header = BeamLinkHeader(
            flags: datagram[5],
            frames: UInt16(BeamLinkWire.readLE(datagram, 6, 2)),
            senderId: BeamLinkWire.readLE(datagram, 8, 8),
            counter: UInt32(BeamLinkWire.readLE(datagram, 16, 4)),
            unixSeconds: ts,
            payloadLength: len
        )
        return (header, plain)
    }
}

/// Replay filter for one authenticated stream (peer audio, phone audio or control): a 64-counter
/// sliding window per sender id; a new sender id (restart) is accepted only with a newer timestamp
/// than the current one, or after the current one has been silent longer than the clock-skew window.
/// Not thread-safe: each receive loop owns its windows.
final class BeamLinkReplayWindow {
    private var has = false
    private var senderId: UInt64 = 0
    private var highest: UInt32 = 0
    private var seen: UInt64 = 0 // bit i set: counter (highest - i) was accepted
    private var lastTs: UInt32 = 0
    private var lastAcceptLocal: Int64 = 0

    func accept(_ h: BeamLinkHeader, now: Int64) -> Bool {
        if !has || h.senderId != senderId {
            if has && h.unixSeconds <= lastTs && now - lastAcceptLocal <= BeamLinkWire.maxClockSkewSeconds {
                return false
            }
            has = true
            senderId = h.senderId
            highest = h.counter
            seen = 1
            lastTs = h.unixSeconds
            lastAcceptLocal = now
            return true
        }
        if h.counter > highest {
            let shift = h.counter - highest
            seen = shift >= 64 ? 1 : ((seen << UInt64(shift)) | 1)
            highest = h.counter
        } else {
            let back = highest - h.counter
            if back >= 64 { return false }
            let bit: UInt64 = 1 << UInt64(back)
            if seen & bit != 0 { return false }
            seen |= bit
        }
        if h.unixSeconds > lastTs { lastTs = h.unixSeconds }
        lastAcceptLocal = now
        return true
    }
}
