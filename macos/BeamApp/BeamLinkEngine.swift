import AudioToolbox
import CoreAudio
import Darwin
import Foundation

// MARK: - BeamLink Symmetrical Low-Latency UDP PCM Audio Bridge (macOS CoreAudio)
// Wire Protocol v1 (identical on macOS Beam.app & Windows BeamWin):
//   UDP :18422  Audio: 16-byte header ["BLNK"(4), ver=1(1), flags=0(1), frames(u16LE), seq(u32LE), sr(u32LE)] + interleaved int16 LE stereo
//   UDP :18423  Control/Heartbeat JSON (1 Hz RTT probing across Direct Ethernet > LAN Wi-Fi > Tailscale + remote role swap)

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
    var packetsLost: UInt64 = 0
    var underruns: UInt64 = 0
    var wireBits: Int = 16
    var blackHoleReady: Bool = false
    var statusDetail: String = "Standby"
}

// Lock-free-style ring buffer with smooth fractional clock-drift compensation (10-50 ppm crystal match)
final class AdaptiveAudioRingBuffer: @unchecked Sendable {
    private let capacity: Int
    private let maxCreepFrames: Int
    private var left: [Float]
    private var right: [Float]
    private var writeIdx: Int = 0
    private var readPos: Double = 0.0
    private var availableFrames: Int = 0
    private var pullQuantumFrames: Int
    private var prevPullFrames: Int = 0
    private var avgFill: Double
    private var primed: Bool = false
    private var fadeInRemaining: Int = 0
    private var lastL: Float = 0
    private var lastR: Float = 0
    private var lock = os_unfair_lock_s()

    var targetFrames: Int
    var underrunCount: UInt64 = 0
    var currentRms: Float = 0

    init(capacity: Int = 8192, targetFrames: Int = 480, maxCreepFrames: Int = 1920, pullQuantumFrames: Int = 64) {
        self.capacity = capacity
        self.targetFrames = targetFrames
        self.maxCreepFrames = maxCreepFrames
        self.pullQuantumFrames = max(32, min(960, pullQuantumFrames))
        self.avgFill = Double(targetFrames)
        self.left = [Float](repeating: 0, count: capacity)
        self.right = [Float](repeating: 0, count: capacity)
    }

    func setPullQuantumFrames(_ frames: Int) {
        os_unfair_lock_lock(&lock)
        pullQuantumFrames = max(32, min(960, frames))
        prevPullFrames = 0
        os_unfair_lock_unlock(&lock)
    }

    func reset() {
        os_unfair_lock_lock(&lock)
        for i in 0..<capacity {
            left[i] = 0
            right[i] = 0
        }
        writeIdx = 0
        readPos = 0.0
        availableFrames = 0
        prevPullFrames = 0
        primed = false
        fadeInRemaining = 0
        avgFill = Double(targetFrames)
        lastL = 0
        lastR = 0
        currentRms = 0
        underrunCount = 0
        os_unfair_lock_unlock(&lock)
    }

    private func preparePushLocked(frameCount: Int) {
        let cap = capacity
        let effectiveTarget = targetFrames + pullQuantumFrames
        let maxAllowed = min(cap - 256, effectiveTarget + maxCreepFrames)
        if availableFrames + frameCount > maxAllowed {
            // Trim oldest excess back to effectiveTarget cleanly
            let drop = (availableFrames + frameCount) - effectiveTarget
            let actualDrop = min(drop, availableFrames)
            readPos = (readPos + Double(actualDrop)).truncatingRemainder(dividingBy: Double(cap))
            availableFrames -= actualDrop
        }
    }

    private func finishPushLocked(frameCount: Int, sumSq: Float) {
        availableFrames += frameCount
        let primeThreshold = targetFrames + pullQuantumFrames
        if !primed && availableFrames >= primeThreshold {
            primed = true
            avgFill = Double(targetFrames)
            fadeInRemaining = 96 // 2 ms de-click ramp
        }
        let rms = sqrtf(sumSq / Float(max(1, frameCount * 2)))
        currentRms = currentRms * 0.7 + rms * 0.3
    }

    func pushInt16Stereo(_ samples: UnsafePointer<Int16>, frameCount: Int) {
        guard frameCount > 0 else { return }
        os_unfair_lock_lock(&lock)
        let cap = capacity
        preparePushLocked(frameCount: frameCount)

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
        finishPushLocked(frameCount: frameCount, sumSq: sumSq)
        os_unfair_lock_unlock(&lock)
    }

    func pushInt24Stereo(_ bytes: UnsafePointer<UInt8>, frameCount: Int) {
        guard frameCount > 0 else { return }
        os_unfair_lock_lock(&lock)
        let cap = capacity
        preparePushLocked(frameCount: frameCount)

        let scale: Float = 1.0 / 8388608.0
        var sumSq: Float = 0
        for i in 0..<frameCount {
            let o = i * 6
            let uL: UInt32 = (UInt32(bytes[o]) << 8) | (UInt32(bytes[o + 1]) << 16) | (UInt32(bytes[o + 2]) << 24)
            let uR: UInt32 = (UInt32(bytes[o + 3]) << 8) | (UInt32(bytes[o + 4]) << 16) | (UInt32(bytes[o + 5]) << 24)
            let l = Float(Int32(bitPattern: uL) >> 8) * scale
            let r = Float(Int32(bitPattern: uR) >> 8) * scale
            left[writeIdx] = l
            right[writeIdx] = r
            writeIdx += 1
            if writeIdx >= cap { writeIdx = 0 }
            sumSq += l * l + r * r
        }
        finishPushLocked(frameCount: frameCount, sumSq: sumSq)
        os_unfair_lock_unlock(&lock)
    }

    private static func softClip(_ x: Float) -> Float {
        // Bit-transparent up to -0.17 dBFS (0.98); smoothly catches mixed-stream overs < 1.0
        let knee: Float = 0.98
        let a = fabsf(x)
        if a <= knee { return x }
        let excess = a - knee
        let shaped = knee + 0.019 * (excess / (0.019 + excess))
        return x < 0 ? -shaped : shaped
    }

    private static func cubicHermite(_ ym1: Float, _ y0: Float, _ y1: Float, _ y2: Float, _ t: Float) -> Float {
        let c1 = 0.5 * (y1 - ym1)
        let c2 = ym1 - 2.5 * y0 + 2.0 * y1 - 0.5 * y2
        let c3 = 0.5 * (y2 - ym1) + 1.5 * (y0 - y1)
        return ((c3 * t + c2) * t + c1) * t + y0
    }

    private func observePullQuantumLocked(frameCount: Int) {
        if frameCount >= 32 && frameCount <= 960 {
            if frameCount == prevPullFrames {
                pullQuantumFrames = frameCount
            }
            prevPullFrames = frameCount
        }
    }

    private func computeDriftStepLocked(availNow: Int, frameCount: Int) -> Double {
        // Regulate POST-PULL headroom (availNow - frameCount) to targetFrames so large pull blocks
        // (e.g. Bluetooth 512f or Windows 480f) always retain targetFrames of genuine jitter cushion.
        let predictedPostAvail = max(0, availNow - frameCount)
        let dt = max(0.0005, min(0.05, Double(frameCount) / 48000.0))
        let alpha = 1.0 - exp(-dt / 0.5) // callback-size-invariant 500ms EMA
        avgFill += (Double(predictedPostAvail) - avgFill) * alpha
        let err = avgFill - Double(targetFrames)
        if abs(err) < 72.0 { return 1.0 } // +/- 1.5ms unity deadband
        return 1.0 + max(-0.0006, min(0.0006, err / 1_200_000.0)) // +/- 600 ppm pitch-transparent lock
    }

    func pullFloatStereo(outPtr: UnsafeMutablePointer<Float>, frameCount: Int, gain: Float, muted: Bool) -> Double {
        os_unfair_lock_lock(&lock)
        observePullQuantumLocked(frameCount: frameCount)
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
            os_unfair_lock_unlock(&lock)
            return 0.0
        }

        let step = computeDriftStepLocked(availNow: availNow, frameCount: frameCount)
        let effectiveGain: Float = muted ? 0.0 : gain
        var consumed = 0
        var rp = readPos
        var didUnderrunThisBlock = false

        for i in 0..<frameCount {
            let rem = availableFrames - consumed
            if rem < 2 {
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
            let frac = Float(rp - floor(rp))
            var l: Float
            var r: Float
            if frac < 1e-6 {
                l = left[idx0] * effectiveGain
                r = right[idx0] * effectiveGain
            } else if rem >= 3 {
                let idxM1 = idx0 == 0 ? cap - 1 : idx0 - 1
                let idx1 = idx0 + 1 == cap ? 0 : idx0 + 1
                let idx2 = idx1 + 1 == cap ? 0 : idx1 + 1
                l = Self.cubicHermite(left[idxM1], left[idx0], left[idx1], left[idx2], frac) * effectiveGain
                r = Self.cubicHermite(right[idxM1], right[idx0], right[idx1], right[idx2], frac) * effectiveGain
            } else {
                let idx1 = idx0 + 1 == cap ? 0 : idx0 + 1
                l = (left[idx0] * (1.0 - frac) + left[idx1] * frac) * effectiveGain
                r = (right[idx0] * (1.0 - frac) + right[idx1] * frac) * effectiveGain
            }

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
        os_unfair_lock_unlock(&lock)
        return fillMs
    }

    /// Zero-allocation additive mixer into an already-populated float stereo buffer (with smooth soft-clip knee).
    func pullAndMixFloatStereo(into outPtr: UnsafeMutablePointer<Float>, frameCount: Int, gain: Float, muted: Bool) -> Double {
        os_unfair_lock_lock(&lock)
        observePullQuantumLocked(frameCount: frameCount)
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
            os_unfair_lock_unlock(&lock)
            return 0.0
        }

        let step = computeDriftStepLocked(availNow: availNow, frameCount: frameCount)
        let effectiveGain: Float = muted ? 0.0 : gain
        var consumed = 0
        var rp = readPos
        var didUnderrunThisBlock = false

        for i in 0..<frameCount {
            let rem = availableFrames - consumed
            if rem < 2 {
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
            let frac = Float(rp - floor(rp))
            var l: Float
            var r: Float
            if frac < 1e-6 {
                l = left[idx0] * effectiveGain
                r = right[idx0] * effectiveGain
            } else if rem >= 3 {
                let idxM1 = idx0 == 0 ? cap - 1 : idx0 - 1
                let idx1 = idx0 + 1 == cap ? 0 : idx0 + 1
                let idx2 = idx1 + 1 == cap ? 0 : idx1 + 1
                l = Self.cubicHermite(left[idxM1], left[idx0], left[idx1], left[idx2], frac) * effectiveGain
                r = Self.cubicHermite(right[idxM1], right[idx0], right[idx1], right[idx2], frac) * effectiveGain
            } else {
                let idx1 = idx0 + 1 == cap ? 0 : idx0 + 1
                l = (left[idx0] * (1.0 - frac) + left[idx1] * frac) * effectiveGain
                r = (right[idx0] * (1.0 - frac) + right[idx1] * frac) * effectiveGain
            }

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
        os_unfair_lock_unlock(&lock)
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

    private var routeStats: [String: (rttMs: Double, lastSeen: Date, label: String)] = [:]
    private let stateLock = NSLock()
    private let roleQueue = DispatchQueue(label: "us.thisness.beamlink.role")
    private var txAddrLock = os_unfair_lock_s()
    private var txAddr = sockaddr_in()
    private var txAddrValid = false
    private var txPacketBuf = [UInt8](repeating: 0, count: 16 + 192 * 6)

    private var mode: BeamLinkMode = .auto
    private var hostOutputMode: String = "follow" // follow | spdif
    private var activeRole: BeamLinkActiveRole = .idle
    private var activeOutDeviceName: String = ""
    private var localHasSpdif: Bool = false
    private var peerHasSpdif: Bool = false
    private var peerRole: String = "idle"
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
    private var packetsLost: UInt64 = 0
    private var txSeq: UInt32 = 0
    private var hasRxSeq: Bool = false
    private var expectedRxSeq: UInt32 = 0
    private var lastPeerPktTime: CFAbsoluteTime = 0
    private var peerSupportsPcm24: Bool = false
    private var activeWireBits: Int = 16
    private var txRms: Float = 0
    private var statusDetail: String = "Standby"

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
    private var allowedPixelIPs: Set<String> = ["127.0.0.1"]
    private var outAU: AudioUnit?
    private var inAU: AudioUnit?
    private var activeOutDeviceId: AudioDeviceID = 0
    private var clientBlackHoleDeviceId: AudioDeviceID = 0
    private var clientBlackHoleListener: AudioObjectPropertyListenerBlock?
    private var clientCaptureBufFrames: UInt32 = 192
    private var lastBufEnforceTime: CFAbsoluteTime = 0
    private var clientSilenceProbeAfter: Date = .distantPast
    private var clientSilenceProbeBackoffSec: Double = 30.0
    private var previousOutputBeforeClient: String?
    private var lastAudioRxTime: Date = .distantPast
    private var cachedBlackHoleReady: Bool = false
    private var lastEmittedKey: String = ""

    // Capture packetizer staging buffer
    private var txAccum = [Float](repeating: 0, count: 192 * 2)
    private var txAccumFrames: Int = 0
    private var txSilentFrames: Int = 0
    private var ditherRng: UInt32 = 0x9E3779B9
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
            let trimmed = pn.trimmingCharacters(in: .whitespacesAndNewlines)
            if !trimmed.isEmpty { remotePeerName = trimmed }
        }
        var seenPeerIps: Set<String> = []
        func addPeerCandidate(_ raw: String) {
            let ip = raw.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !ip.isEmpty, seenPeerIps.insert(ip).inserted else { return }
            candidateIps.append((ip, Self.classifyRouteLabel(ip)))
        }
        if let customIp = cfg["link_peer_ip"] as? String {
            addPeerCandidate(customIp)
        }
        if let peerIps = cfg["link_peer_ips"] as? [String] {
            for ip in peerIps { addPeerCandidate(ip) }
        }
        cachedBlackHoleReady = Self.findDevice(matching: "blackhole", isInput: true) != nil
        refreshAllowedPixelIPs(cfg: cfg)
    }

    func refreshAllowedPixelIPs(cfg: [String: Any]? = nil) {
        let config = cfg ?? MacAudioHelper.loadConfig()
        var ips: Set<String> = ["127.0.0.1"]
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
        let bridgePath = NSHomeDirectory() + "/.config/pixel-bridge/config.json"
        if let data = FileManager.default.contents(atPath: bridgePath),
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
        installCoreAudioListeners()

        DispatchQueue.global(qos: .userInteractive).async { [weak self] in self?.audioRecvLoop() }
        DispatchQueue.global(qos: .userInitiated).async { [weak self] in self?.ctrlRecvLoop() }
        DispatchQueue.global(qos: .utility).async { [weak self] in self?.heartbeatLoop() }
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
            let hasSpdif = Self.findDevice(matching: "spdif", isInput: false) != nil || Self.findDevice(matching: "optical", isInput: false) != nil
            self.notifyLocalHardware(hasSpdif: hasSpdif)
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

    static func isSpdifName(_ name: String) -> Bool {
        let low = name.lowercased()
        return low.contains("spdif") || low.contains("optical") || low.contains("toslink")
    }

    static func shortenDeviceName(_ name: String) -> String {
        if name.isEmpty { return "Output" }
        if isSpdifName(name) { return "Beam" }
        let low = name.lowercased()
        if low.contains("blackhole") { return "BlackHole" }
        if low.contains("external headphones") { return "Headphones" }
        if low.contains("macbook pro speakers") { return "Mac Speakers" }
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
        stateLock.unlock()
        MacAudioHelper.updateConfig { $0["link_mode"] = newMode.rawValue }
        if syncPeer {
            if newMode == .host { sendPeerCommand("set_mode", value: "client") }
            else if newMode == .client { sendPeerCommand("set_mode", value: "host") }
            else if newMode == .auto { sendPeerCommand("set_mode", value: "auto") }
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
            if hostOutputMode == "spdif" && localHasSpdif { return "USB SPDIF Adapter" }
            if let defDev = preferredHostOutputDeviceLocked(mode: hostOutputMode), let n = Self.deviceName(defDev) { return n }
            return localHasSpdif ? "USB SPDIF Adapter" : "Output"
        }()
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
            activeOutDeviceShortName: Self.shortenDeviceName(effName),
            isOutputtingToSpdif: Self.isSpdifName(effName),
            rttMs: peerAlive ? activeRttMs : 0,
            targetBufferMs: targetBufferMs,
            currentBufferMs: currentBufferMs,
            remoteGain: Double(remoteGain),
            remoteMuted: remoteMuted,
            rxRms: ring.currentRms,
            txRms: txRms,
            packetsRx: packetsRx,
            packetsTx: packetsTx,
            packetsLost: packetsLost,
            underruns: ring.underrunCount,
            wireBits: activeWireBits,
            blackHoleReady: cachedBlackHoleReady,
            statusDetail: statusDetail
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
        os_unfair_lock_lock(&txAddrLock)
        txAddr = addr
        txAddrValid = ok
        os_unfair_lock_unlock(&txAddrLock)
    }

    func statusJSON() -> Data {
        let s = snapshot()
        let pxUdp = directPixelUdpStats()
        let dict: [String: Any] = [
            "local_peer": localPeerName,
            "remote_peer": s.peerName,
            "mode": s.mode.rawValue,
            "host_output_mode": s.hostOutputMode,
            "active_role": s.activeRole.rawValue,
            "peer_online": s.peerOnline,
            "peer_has_spdif": s.peerHasSpdif,
            "peer_role": s.peerRole,
            "route_ip": s.activeRouteIp,
            "route_label": s.activeRouteLabel,
            "output_device": s.activeOutDeviceName,
            "output_short": s.activeOutDeviceShortName,
            "output_is_spdif": s.isOutputtingToSpdif,
            "rtt_ms": s.rttMs,
            "target_buffer_ms": s.targetBufferMs,
            "current_buffer_ms": (s.currentBufferMs * 10).rounded() / 10.0,
            "remote_gain": s.remoteGain,
            "remote_muted": s.remoteMuted,
            "rx_rms": Double(s.rxRms),
            "tx_rms": Double(s.txRms),
            "packets_rx": s.packetsRx,
            "packets_tx": s.packetsTx,
            "packets_lost": s.packetsLost,
            "underruns": s.underruns,
            "wire_bits": s.wireBits,
            "blackhole_ready": s.blackHoleReady,
            "pixel_direct_udp_active": pxUdp.active,
            "pixel_direct_udp_ip": pxUdp.sourceIp,
            "pixel_direct_udp_packets": pxUdp.packetsRx,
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
        let oldRole = activeRole
        stateLock.unlock()

        guard isRunning else { return }

        let desired: BeamLinkActiveRole
        switch m {
        case .off:
            desired = .idle
        case .host:
            desired = .host
        case .client:
            desired = pAlive ? .client : .idle
        case .auto:
            if spdif {
                desired = .host
            } else if pAlive && (pSpdif || pRole == "host") {
                desired = .client
            } else {
                desired = .idle
            }
        }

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
                statusDetail = (m == .off) ? "Disabled" : (m == .client ? "Waiting for \(remotePeerName)…" : "Waiting for peer / USB SPDIF")
                txRms = 0
                currentBufferMs = 0
                stateLock.unlock()
            }
        }
        emitSnapshot()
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
        if let spdif = Self.findDevice(matching: "spdif", isInput: false) { return spdif }
        if let opt = Self.findDevice(matching: "optical", isInput: false) { return opt }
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
        hasRxSeq = false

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
            ring.setPullQuantumFrames(64)
            pixelRing.setPullQuantumFrames(64)
        } else {
            ring.setPullQuantumFrames(512)
            pixelRing.setPullQuantumFrames(512)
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

    private func setClientBufferFrames(dev: AudioDeviceID, frames: UInt32, audioUnit: AudioUnit? = nil) {
        var bufFrames = frames
        if let au = audioUnit ?? inAU {
            AudioUnitSetProperty(au, kAudioDevicePropertyBufferFrameSize, kAudioUnitScope_Global, 0, &bufFrames, 4)
        }
        var gaddr = AudioObjectPropertyAddress(mSelector: kAudioDevicePropertyBufferFrameSize, mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
        AudioObjectSetPropertyData(dev, &gaddr, 0, nil, 4, &bufFrames)
        var iaddr = AudioObjectPropertyAddress(mSelector: kAudioDevicePropertyBufferFrameSize, mScope: kAudioDevicePropertyScopeInput, mElement: kAudioObjectPropertyElementMain)
        AudioObjectSetPropertyData(dev, &iaddr, 0, nil, 4, &bufFrames)

        // Read back the actual negotiated device buffer size instead of assuming CoreAudio honored it.
        var actual: UInt32 = frames
        var sz: UInt32 = 4
        if AudioObjectGetPropertyData(dev, &gaddr, 0, nil, &sz, &actual) == noErr, actual > 0 {
            clientCaptureBufFrames = actual
        } else {
            clientCaptureBufFrames = frames
        }
    }

    private func stopClientCaptureIdle() {
        stateLock.lock()
        let keepForPixel = isAnyPixelStreamingLocked()
        stateLock.unlock()
        if keepForPixel { return }

        guard let iau = inAU else { return }
        let bhDev = clientBlackHoleDeviceId

        // Pause existing AUHAL without disposing first: prevents CoreAudio AUHAL constructor
        // Malloc Small leaks (~55 MB/hr) when another app holds an idle stream on BlackHole.
        AudioOutputUnitStop(iau)
        txSilentFrames = 0
        txAccumFrames = 0
        txRms = 0

        if bhDev != 0 {
            // Allow coreaudiod 150ms (was 20ms) to clear Beam's own IOProc before probing DeviceIsRunningSomewhere.
            usleep(150_000)
            if Self.isDeviceRunningSomewhere(bhDev) {
                // Another app holds BlackHole open: reuse the existing AUHAL in low-CPU 512f standby
                // with exponential probe backoff (30s -> 60s -> 120s) instead of churning AudioComponentInstanceNew!
                if clientCaptureBufFrames < 512 {
                    setClientBufferFrames(dev: bhDev, frames: 512)
                }
                if AudioOutputUnitStart(iau) == noErr {
                    clientSilenceProbeAfter = Date().addingTimeInterval(clientSilenceProbeBackoffSec)
                    clientSilenceProbeBackoffSec = min(120.0, clientSilenceProbeBackoffSec * 2.0)
                    stateLock.lock()
                    statusDetail = "Standby (512f idle → \(remotePeerName))"
                    stateLock.unlock()
                    return
                }
            }
        }

        // Truly idle: dispose AUHAL completely so coreaudiod drops to 0 Hz and releases sleep assertions.
        AudioUnitUninitialize(iau)
        AudioComponentInstanceDispose(iau)
        inAU = nil
        clientSilenceProbeBackoffSec = 30.0
        if bhDev != 0 {
            setClientBufferFrames(dev: bhDev, frames: 512)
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

        // Remember current macOS default output & switch to silent BlackHole 2ch
        let curOut = MacAudioHelper.inspect().defaultOutputName
        if !curOut.lowercased().contains("blackhole") {
            previousOutputBeforeClient = curOut
        }
        Self.switchMacOutput("BlackHole 2ch")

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

    private func startClientCaptureUnit(deviceId bhIn: AudioDeviceID, bufferFrames: UInt32) {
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
        setClientBufferFrames(dev: dev, frames: bufferFrames, audioUnit: iau)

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
        clientSilenceProbeBackoffSec = 30.0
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
            statusDetail = "Grant Microphone access to Beam.app"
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
            clientSilenceProbeBackoffSec = 30.0
            // Detect BOTH internal 512f standby AND external apps (e.g. Chrome) bumping BlackHole back to 512f!
            if frameCount > 192 || clientCaptureBufFrames > 192 {
                let nowT = CFAbsoluteTimeGetCurrent()
                if nowT - lastBufEnforceTime >= 2.0 {
                    lastBufEnforceTime = nowT
                    let dev = clientBlackHoleDeviceId
                    if dev != 0 {
                        roleQueue.async { [weak self] in
                            guard let self = self, self.inAU != nil else { return }
                            self.setClientBufferFrames(dev: dev, frames: 192, audioUnit: self.inAU)
                            self.stateLock.lock()
                            self.statusDetail = "Streaming BlackHole → \(self.remotePeerName)"
                            self.stateLock.unlock()
                            self.emitSnapshot()
                        }
                    }
                }
            }
        }

        for i in 0..<frameCount {
            txAccum[txAccumFrames * 2] = max(-1.0, min(1.0, captureBuf[i * 2]))
            txAccum[txAccumFrames * 2 + 1] = max(-1.0, min(1.0, captureBuf[i * 2 + 1]))
            txAccumFrames += 1
            if txAccumFrames >= Self.packetFrames {
                sendAudioPacket(frames: Self.packetFrames)
                txAccumFrames = 0
            }
        }
    }

    private func nextTpdfDither16() -> Float {
        var x = ditherRng
        x ^= x &<< 13; x ^= x &>> 17; x ^= x &<< 5
        let r1 = Int32(x & 0xFFFF)
        x ^= x &<< 13; x ^= x &>> 17; x ^= x &<< 5
        let r2 = Int32(x & 0xFFFF)
        ditherRng = (x == 0) ? 0x9E3779B9 : x
        return Float(r1 - r2) * (1.0 / 65536.0)
    }

    private func sendAudioPacket(frames: Int) {
        guard audioSock >= 0 else { return }
        var addr = sockaddr_in()
        os_unfair_lock_lock(&txAddrLock)
        let ok = txAddrValid
        addr = txAddr
        os_unfair_lock_unlock(&txAddrLock)
        guard ok else { return }

        let use24 = peerSupportsPcm24
        activeWireBits = use24 ? 24 : 16
        let totalBytes = 16 + frames * (use24 ? 6 : 4)
        if txPacketBuf.count < totalBytes {
            txPacketBuf = [UInt8](repeating: 0, count: totalBytes)
        }
        txPacketBuf[0] = 0x42; txPacketBuf[1] = 0x4C; txPacketBuf[2] = 0x4E; txPacketBuf[3] = 0x4B // "BLNK"
        txPacketBuf[4] = 1 // version
        txPacketBuf[5] = use24 ? 2 : 0 // 2 = int24 LE stereo, 0 = int16 LE stereo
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

        var dst = 16
        if use24 {
            for i in 0..<(frames * 2) {
                let s24 = Int32(max(-8388608, min(8388607, Int(lrintf(txAccum[i] * 8388607.0)))))
                let u24 = UInt32(bitPattern: s24)
                txPacketBuf[dst] = UInt8(u24 & 0xFF)
                txPacketBuf[dst + 1] = UInt8((u24 >> 8) & 0xFF)
                txPacketBuf[dst + 2] = UInt8((u24 >> 16) & 0xFF)
                dst += 3
            }
        } else {
            for i in 0..<(frames * 2) {
                let s16 = Int16(max(-32768, min(32767, Int(lrintf(txAccum[i] * 32767.0 + nextTpdfDither16())))))
                let u16 = UInt16(bitPattern: s16)
                txPacketBuf[dst] = UInt8(u16 & 0xFF)
                txPacketBuf[dst + 1] = UInt8((u16 >> 8) & 0xFF)
                dst += 2
            }
        }

        _ = txPacketBuf.withUnsafeBytes { raw in
            withUnsafePointer(to: &addr) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { sa in
                    Darwin.sendto(audioSock, raw.baseAddress, totalBytes, 0, sa, socklen_t(MemoryLayout<sockaddr_in>.size))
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
        hasRxSeq = false
        if restoreOutput {
            removeBlackHoleActivityListener()
            // Only restore previous output if macOS is STILL on BlackHole (never clobber newly plugged-in Headphones!)
            if MacAudioHelper.inspect().isBlackHoleSelected {
                let target: String
                if Self.findDevice(matching: "spdif", isInput: false) != nil {
                    target = "USB SPDIF Adapter"
                } else if let prev = previousOutputBeforeClient, !prev.lowercased().contains("blackhole") {
                    target = prev
                } else {
                    target = "MacBook Pro Speakers"
                }
                Self.switchMacOutput(target)
            }
            previousOutputBeforeClient = nil
        }
    }

    // MARK: UDP Sockets & Control Loops

    private func makeUDPSocket(port: UInt16) -> Int32 {
        let fd = Darwin.socket(AF_INET, SOCK_DGRAM, 0)
        guard fd >= 0 else { return -1 }
        var yes: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &yes, socklen_t(MemoryLayout<Int32>.size))
        setsockopt(fd, SOL_SOCKET, SO_REUSEPORT, &yes, socklen_t(MemoryLayout<Int32>.size))
        var rcvBuf: Int32 = 524288
        setsockopt(fd, SOL_SOCKET, SO_RCVBUF, &rcvBuf, socklen_t(MemoryLayout<Int32>.size))
        var sndBuf: Int32 = 262144
        setsockopt(fd, SOL_SOCKET, SO_SNDBUF, &sndBuf, socklen_t(MemoryLayout<Int32>.size))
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

    private func isAllowedPeerIP(_ ip: String) -> Bool {
        if ip == "127.0.0.1" {
            return true
        }
        stateLock.lock()
        let allowed = candidateIps.contains { $0.ip == ip }
        stateLock.unlock()
        return allowed
    }

    private func audioRecvLoop() {
        var buf = [UInt8](repeating: 0, count: 4096)
        var ipBuf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
        while running {
            autoreleasepool {
                guard audioSock >= 0 else { usleep(100_000); return }
                var src = sockaddr_in()
                var srcLen = socklen_t(MemoryLayout<sockaddr_in>.size)
                let n = withUnsafeMutablePointer(to: &src) {
                    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { sa in
                        Darwin.recvfrom(audioSock, &buf, buf.count, 0, sa, &srcLen)
                    }
                }
                if n < 20 { return }
                guard buf[0] == 0x42 && buf[1] == 0x4C && buf[2] == 0x4E && buf[3] == 0x4B && buf[4] == 1 else { return }
                let flags = buf[5]
                let frames = Int(UInt16(buf[6]) | (UInt16(buf[7]) << 8))
                let bytesPerFrame = (flags == 2) ? 6 : 4
                if frames <= 0 || 16 + frames * bytesPerFrame > n { return }

                var sinAddr = src.sin_addr
                inet_ntop(AF_INET, &sinAddr, &ipBuf, socklen_t(INET_ADDRSTRLEN))
                let srcIp = String(cString: ipBuf)

                // flags == 1: Direct Pixel UDP stream (BeamPixel Android app -> pixelRing, zero ADB required)
                if flags == 1 {
                    guard isAllowedPixelIP(srcIp) else { return }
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
                    buf.withUnsafeBytes { raw in
                        let pcmPtr = raw.baseAddress!.advanced(by: 16).assumingMemoryBound(to: Int16.self)
                        pixelRing.pushInt16Stereo(pcmPtr, frameCount: frames)
                    }
                    if becameActive {
                        DispatchQueue.main.async { [weak self] in
                            self?.onDirectPixelUdpChanged?(true)
                        }
                        emitSnapshot()
                    }
                    return
                }

                // flags == 0 (int16) or flags == 2 (int24): Symmetrical Peer PC BeamLink UDP audio
                guard flags == 0 || flags == 2 else { return }
                guard isAllowedPeerIP(srcIp) else { return }
                if activeRole == .host {
                    let seq: UInt32 = UInt32(buf[8]) | (UInt32(buf[9]) << 8) | (UInt32(buf[10]) << 16) | (UInt32(buf[11]) << 24)
                    let nowT = CFAbsoluteTimeGetCurrent()
                    if !hasRxSeq || (nowT - lastPeerPktTime) > 0.25 {
                        hasRxSeq = true
                        expectedRxSeq = seq &+ 1
                    } else {
                        let delta = Int32(bitPattern: seq &- expectedRxSeq)
                        if delta == 0 {
                            expectedRxSeq = seq &+ 1
                        } else if delta > 0 && delta < 500 {
                            packetsLost &+= UInt64(delta)
                            expectedRxSeq = seq &+ 1
                        } else if delta < 0 && delta > -64 {
                            // Stale/duplicate/reordered packet — drop cleanly
                            return
                        } else {
                            expectedRxSeq = seq &+ 1
                        }
                    }
                    lastPeerPktTime = nowT

                    stateLock.lock()
                    lastAudioRxTime = Date()
                    let needStart = (outAU == nil)
                    stateLock.unlock()
                    if needStart {
                        ensureHostReceiverActive()
                    }
                    activeWireBits = (flags == 2) ? 24 : 16
                    buf.withUnsafeBytes { raw in
                        guard let base = raw.baseAddress else { return }
                        if flags == 2 {
                            let pcm24Ptr = base.advanced(by: 16).assumingMemoryBound(to: UInt8.self)
                            ring.pushInt24Stereo(pcm24Ptr, frameCount: frames)
                        } else {
                            let pcm16Ptr = base.advanced(by: 16).assumingMemoryBound(to: Int16.self)
                            ring.pushInt16Stereo(pcm16Ptr, frameCount: frames)
                        }
                    }
                    packetsRx &+= 1
                }
            }
        }
    }

    private func ctrlRecvLoop() {
        var buf = [UInt8](repeating: 0, count: 2048)
        while running {
            autoreleasepool {
                guard ctrlSock >= 0 else { usleep(100_000); return }
                var src = sockaddr_in()
                var srcLen = socklen_t(MemoryLayout<sockaddr_in>.size)
                let n = withUnsafeMutablePointer(to: &src) {
                    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { sa in
                        Darwin.recvfrom(ctrlSock, &buf, buf.count, 0, sa, &srcLen)
                    }
                }
                if n <= 0 { return }
                var ipBuf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
                var sinAddr = src.sin_addr
                inet_ntop(AF_INET, &sinAddr, &ipBuf, socklen_t(INET_ADDRSTRLEN))
                let srcIp = String(cString: ipBuf)
                guard isAllowedPeerIP(srcIp) else { return }

                let data = Data(buf[0..<n])
                guard let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
                      let kind = json["t"] as? String else { return }

                let now = Date()
                if kind == "hb" {
                    let ts = (json["ts"] as? Double) ?? 0
                    let pName = (json["peer"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
                    if let p24 = json["pcm24"] as? Bool { peerSupportsPcm24 = p24 }
                    stateLock.lock()
                    peerLastSeen = now
                    peerHasSpdif = (json["has_spdif"] as? Bool) ?? false
                    peerRole = (json["role"] as? String) ?? "idle"
                    if !pName.isEmpty { remotePeerName = pName }
                    let curRoute = activeRouteIp
                    var updatedIp: String? = nil
                    if curRoute.isEmpty {
                        activeRouteIp = srcIp
                        activeRouteLabel = labelForIp(srcIp)
                        updatedIp = srcIp
                    }
                    let localSpdif = localHasSpdif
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
                        "pcm24": true,
                        "echo_ts": ts,
                    ]
                    if let pdata = try? JSONSerialization.data(withJSONObject: pong) {
                        sendUDP(ctrlSock, data: pdata, ip: srcIp, port: Self.ctrlPort)
                    }
                    evaluateRole()
                } else if kind == "pong" {
                    let echoTs = (json["echo_ts"] as? Double) ?? 0
                    let nowMs = now.timeIntervalSince1970 * 1000.0
                    let rtt = max(0.1, min(500.0, nowMs - echoTs))
                    let pName = (json["peer"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
                    if let p24 = json["pcm24"] as? Bool { peerSupportsPcm24 = p24 }

                    stateLock.lock()
                    peerLastSeen = now
                    peerHasSpdif = (json["has_spdif"] as? Bool) ?? false
                    peerRole = (json["role"] as? String) ?? "idle"
                    if !pName.isEmpty { remotePeerName = pName }
                    routeStats[srcIp] = (rttMs: rtt, lastSeen: now, label: labelForIp(srcIp))
                    pickBestRouteLocked(now: now)
                    stateLock.unlock()
                    evaluateRole()
                } else if kind == "cmd" {
                    if let cmd = json["cmd"] as? String, cmd == "set_mode",
                       let val = json["value"] as? String, let parsed = BeamLinkMode(rawValue: val) {
                        setMode(parsed, syncPeer: false)
                    }
                }
            }
        }
    }

    private static func classifyRouteLabel(_ ip: String) -> String {
        if ip.hasPrefix("10.99.") || ip.hasPrefix("169.254.") { return "Direct Ethernet" }
        if ip.hasPrefix("10.42.") { return "2.5GbE LAN" }
        if ip.hasPrefix("100.") { return "Tailscale LAN" }
        if ip.hasPrefix("192.168.") || ip.hasPrefix("10.") || ip.hasPrefix("172.") { return "LAN Wi-Fi" }
        return "LAN"
    }

    private func labelForIp(_ ip: String) -> String {
        for c in candidateIps where c.ip == ip { return c.label }
        return Self.classifyRouteLabel(ip)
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
        for ip in targets { sendUDP(ctrlSock, data: data, ip: ip, port: Self.ctrlPort) }
    }

    private func heartbeatLoop() {
        while running {
            let sleepUs: useconds_t = autoreleasepool {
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
                    "has_spdif": localHasSpdif,
                    "role": activeRole.rawValue,
                    "mode": mode.rawValue,
                    "pcm24": true,
                    "ts": nowMs,
                ]
                let cands = candidateIps.map { $0.ip }
                pickBestRouteLocked(now: now)
                stateLock.unlock()

                if let data = try? JSONSerialization.data(withJSONObject: hb) {
                    for ip in cands {
                        sendUDP(ctrlSock, data: data, ip: ip, port: Self.ctrlPort)
                    }
                }
                if directUdpExpired {
                    DispatchQueue.main.async { [weak self] in
                        self?.onDirectPixelUdpChanged?(false)
                    }
                }
                evaluateRole()
                return (peerAlive || hasActiveAudio) ? 1_000_000 : 3_000_000
            }
            // Back off idle peer discovery heartbeat from 1 Hz -> 0.33 Hz when peer is offline and no stream is active
            usleep(sleepUs)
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

    static func switchMacOutput(_ name: String) {
        // Fast zero-subprocess native CoreAudio default output switching (matches Windows COM IPolicyConfig)
        if var devId = findDevice(matching: name, isInput: false) {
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
            if ok { return }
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
