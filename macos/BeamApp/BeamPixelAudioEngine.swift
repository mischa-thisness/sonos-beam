import Darwin
import Foundation

// MARK: - Native Android / Pixel Raw-PCM Audio Receiver (scrcpy-server -> BeamLinkEngine CoreAudio Mixer)
//
// Zero SDL3, zero macOS default-output hijacking (1:1 parity with Windows BeamPixelAudioEngine.cs):
//   1. On-demand ADB resolution of the chosen phone only (pinned pixel_usb_serial, else the single USB
//      device or one at pixel_lan_ip / pixel_tailscale_ip; Wireless debugging via `adb mdns services` / dns-sd)
//      plus an optional pixel-bridge config.json named by pixel_bridge_config_path.
//   2. Pushes scrcpy-server to a dedicated path (/data/local/tmp/beam-scrcpy-server.jar)
//      so it never collides with Pixel.app mirror sessions, with auto-detected scrcpy version.
//   3. Connects via adb forward TCP socket to scrcpy-server's raw 48 kHz int16 LE stereo PCM stream
//      (\0raw codec, 1024 stereo frames / 21.33 ms per packet) and feeds BeamLinkEngine's pixelRing,
//      with 3x automatic reconnect backoff and transparent Direct Pixel UDP (BLNK flags=1) telemetry.

enum PixelAudioState: String {
    case idle = "idle"
    case connecting = "connecting"
    case streaming = "streaming"
    case error = "error"
}

struct PixelAudioSnapshot: Equatable {
    var state: PixelAudioState = .idle
    var serial: String = ""
    var transportLabel: String = "Standby"
    var outputRouteLabel: String = "→ Beam"
    var gain: Double = 1.0
    var muted: Bool = false
    var duplicateOnPixel: Bool = false
    var targetBufferMs: Int = 50
    var currentBufferMs: Double = 0
    var rxRms: Float = 0
    var packetsRx: UInt64 = 0
    var underruns: UInt64 = 0
    var statusDetail: String = "Standby (on-demand)"

    var isStreaming: Bool { state == .streaming }
    var isConnecting: Bool { state == .connecting }
}

/// Drains a child process's pipe on a background queue, so reading its output never blocks the caller.
/// `availableData` and `readDataToEndOfFile()` both wait for bytes or EOF, and a child that is still
/// running (adb shell while scrcpy-server lives) or a grandchild that inherited the pipe holds the
/// write end open. Draining continuously also keeps a chatty child from stalling on a full pipe.
private final class PipeCollector: @unchecked Sendable {
    private let lock = NSLock()
    private var data = Data()
    private let maxBytes: Int
    private let eof = DispatchSemaphore(value: 0)
    private let handle: FileHandle

    init(_ pipe: Pipe, maxBytes: Int = 262_144) {
        self.maxBytes = maxBytes
        handle = pipe.fileHandleForReading
        // Holds self until EOF (or stop()), which is when the handler removes itself.
        handle.readabilityHandler = { h in
            let chunk = h.availableData
            if chunk.isEmpty {
                h.readabilityHandler = nil
                self.eof.signal()
                return
            }
            self.lock.lock()
            if self.data.count < self.maxBytes {
                self.data.append(chunk.prefix(self.maxBytes - self.data.count))
            }
            self.lock.unlock()
        }
    }

    /// Waits at most `timeout` seconds for the writer side to close. True when it has.
    @discardableResult
    func waitForEOF(timeout: Double) -> Bool {
        guard eof.wait(timeout: .now() + timeout) == .success else { return false }
        eof.signal() // stay signalled for any later caller
        return true
    }

    /// What has arrived so far.
    var text: String {
        lock.lock()
        defer { lock.unlock() }
        return String(decoding: data, as: UTF8.self)
    }

    /// Stops draining; the read end closes when the pipe is released.
    func stop() {
        handle.readabilityHandler = nil
    }
}

final class BeamPixelAudioBridge: @unchecked Sendable {
    static let changedNotification = NSNotification.Name("us.thisness.beam.pixelAudioChanged")

    private let remoteJarPath = "/data/local/tmp/beam-scrcpy-server.jar"
    private let defaultServerVersion = "5.0.1"
    private let maxAutoReconnects = 3

    private weak var linkEngine: BeamLinkEngine?
    private let stateLock = NSLock()
    private let opQueue = DispatchQueue(label: "us.thisness.beam.pixelAudio.op", qos: .userInitiated)

    private var state: PixelAudioState = .idle
    private var serial: String = ""
    private var transportLabel: String = "Standby"
    private var statusDetail: String = "Standby (on-demand)"
    private var duplicateOnPixel: Bool = false
    private var packetsRx: UInt64 = 0
    private var userWantsStreaming: Bool = false
    private var reconnectAttempt: Int = 0
    private var isShutDown: Bool = false

    // Live stream handles (guarded by stateLock)
    private var sessionToken: UInt64 = 0
    private var serverProc: Process?
    private var tcpSock: Int32 = -1
    private var forwardedPort: UInt16 = 0
    private var forwardedSerial: String = ""
    private var jarPushedForSerial: String = ""
    private var lastEmittedKey: String = ""

    // Android/Pixel endpoints loaded from ~/.config/sonos-beam/config.json and the optional pixel-bridge
    // config.json named by pixel_bridge_config_path (read only when that key is set).
    private var usbSerial = ""
    private var tailscaleIP = ""
    private var lanIP = ""
    // Why the last device pick found nothing usable (several phones, pinned phone missing), or nil.
    private var pickRefusal: String?

    var onStateChanged: ((PixelAudioSnapshot) -> Void)?
    var onStreamStarted: (() -> Void)?

    init(linkEngine: BeamLinkEngine) {
        self.linkEngine = linkEngine
        let cfg = MacAudioHelper.loadConfig()
        if let dup = cfg["pixel_dup"] as? Bool {
            self.duplicateOnPixel = dup
        }
        if let s = cfg["pixel_usb_serial"] as? String, !s.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            usbSerial = s.trimmingCharacters(in: .whitespacesAndNewlines)
        }
        if let l = cfg["pixel_lan_ip"] as? String, let ip = Self.ipv4Literal(l) {
            lanIP = ip
        }
        if let t = cfg["pixel_tailscale_ip"] as? String, let ip = Self.ipv4Literal(t) {
            tailscaleIP = ip
        }
        loadPixelBridgeConfig()
        linkEngine.onDirectPixelUdpChanged = { [weak self] active in
            guard let self = self else { return }
            self.emitSnapshot(force: true, broadcastIPC: true)
            if active {
                DispatchQueue.main.async { [weak self] in
                    self?.onStreamStarted?()
                }
            }
        }
    }

    private func loadPixelBridgeConfig() {
        let path = BeamConfigStore.expandUserPath(MacAudioHelper.loadConfig()["pixel_bridge_config_path"])
        guard !path.isEmpty, let data = FileManager.default.contents(atPath: path),
              let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { return }
        if let s = obj["usb_serial"] as? String, !s.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            usbSerial = s.trimmingCharacters(in: .whitespacesAndNewlines)
        }
        if let ts = obj["tailscale_ip"] as? String, let ip = Self.ipv4Literal(ts) {
            tailscaleIP = ip
        }
        if let lan = obj["lan_ip"] as? String, let ip = Self.ipv4Literal(lan) {
            lanIP = ip
        }
        // adb_port (legacy plaintext `adb tcpip` port) is no longer used: see resolveOrReconnectADB.
    }

    /// `value` trimmed when it is a dotted-quad IPv4 literal, else nil. The phone addresses come from
    /// config files and end up in adb arguments, so nothing else (host names, shell text) is used.
    static func ipv4Literal(_ value: String) -> String? {
        let trimmed = value.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty, trimmed.utf8.count <= 15,
              trimmed.allSatisfy({ $0 == "." || ("0"..."9").contains($0) }) else { return nil }
        var addr = in_addr()
        return inet_pton(AF_INET, trimmed, &addr) == 1 ? trimmed : nil
    }

    // MARK: - Public Controls

    func start() {
        stateLock.lock()
        if isShutDown || (state == .connecting && userWantsStreaming) {
            stateLock.unlock()
            return
        }
        userWantsStreaming = true
        reconnectAttempt = 0
        state = .connecting
        statusDetail = "Connecting Pixel…"
        stateLock.unlock()
        emitSnapshot(force: true, broadcastIPC: true)
        opQueue.async { [weak self] in
            self?.startSync(isReconnect: false)
        }
    }

    func stop() {
        stateLock.lock()
        userWantsStreaming = false
        reconnectAttempt = 0
        sessionToken &+= 1
        state = .idle
        statusDetail = "Stopping…"
        stateLock.unlock()
        closeActiveSocketOnly()
        emitSnapshot(force: true, broadcastIPC: true)
        opQueue.async { [weak self] in
            self?.stopSync(reason: "Standby (on-demand)", asError: false)
        }
    }

    func toggle() {
        stateLock.lock()
        let active = (state == .streaming || state == .connecting)
        stateLock.unlock()
        if active {
            stop()
        } else {
            start()
        }
    }

    func shutdown() {
        stateLock.lock()
        isShutDown = true
        userWantsStreaming = false
        sessionToken &+= 1
        stateLock.unlock()
        closeActiveSocketOnly()
        // Bounded, so Quit never hangs behind an operation stuck on adb. On timeout the server process
        // is killed directly; the queued stopSync still runs if the queue frees up before exit.
        let done = DispatchSemaphore(value: 0)
        opQueue.async {
            self.stopSync(reason: "Stopped", asError: false, suppressNotify: true)
            done.signal()
        }
        if done.wait(timeout: .now() + 5.0) == .timedOut {
            stateLock.lock()
            let proc = serverProc
            stateLock.unlock()
            if let p = proc, p.isRunning { p.terminate() }
        }
    }

    func setGain(_ gain: Double) {
        linkEngine?.setPixelGain(gain)
        emitSnapshot(force: true, broadcastIPC: true)
    }

    func setMuted(_ muted: Bool) {
        linkEngine?.setPixelMuted(muted)
        emitSnapshot(force: true, broadcastIPC: true)
    }

    func setTargetBufferMs(_ ms: Int) {
        linkEngine?.setPixelTargetBufferMs(ms)
        emitSnapshot(force: true, broadcastIPC: true)
    }

    func setDuplicateOnPixel(_ dup: Bool) {
        stateLock.lock()
        let changed = (duplicateOnPixel != dup)
        duplicateOnPixel = dup
        let wasActive = (state == .streaming || state == .connecting)
        if wasActive {
            userWantsStreaming = true
            reconnectAttempt = 0
        }
        stateLock.unlock()
        guard changed else { return }
        MacAudioHelper.updateConfig { $0["pixel_dup"] = dup }
        emitSnapshot(force: true, broadcastIPC: true)
        if wasActive {
            opQueue.async { [weak self] in
                self?.startSync(isReconnect: false)
            }
        }
    }

    func snapshot() -> PixelAudioSnapshot {
        let mix = linkEngine?.pixelMixStats() ?? (rms: 0, fillMs: 0, underruns: 0, gain: 1.0, muted: false, targetBufferMs: 50, routeLabel: "→ Beam")
        let udp = linkEngine?.directPixelUdpStats() ?? (active: false, sourceIp: "", packetsRx: 0)
        stateLock.lock()
        let useUdpView = udp.active && state != .streaming && state != .connecting
        let snap = PixelAudioSnapshot(
            state: useUdpView ? .streaming : state,
            serial: useUdpView ? udp.sourceIp : serial,
            transportLabel: useUdpView ? "Direct UDP" : transportLabel,
            outputRouteLabel: mix.routeLabel,
            gain: mix.gain,
            muted: mix.muted,
            duplicateOnPixel: duplicateOnPixel,
            targetBufferMs: mix.targetBufferMs,
            currentBufferMs: mix.fillMs,
            rxRms: mix.rms,
            packetsRx: useUdpView ? udp.packetsRx : packetsRx,
            underruns: mix.underruns,
            statusDetail: useUdpView ? "48kHz PCM · Direct UDP (\(udp.sourceIp))" : statusDetail
        )
        stateLock.unlock()
        return snap
    }

    func statusJSON(ok: Bool = true) -> Data {
        let s = snapshot()
        let udp = linkEngine?.directPixelUdpStats() ?? (active: false, sourceIp: "", packetsRx: 0)
        let dict: [String: Any] = [
            "ok": ok,
            "state": s.state.rawValue,
            "streaming": s.isStreaming,
            "connecting": s.isConnecting,
            "direct_udp_active": udp.active,
            "direct_udp_ip": udp.sourceIp,
            "serial": s.serial,
            "transport": s.transportLabel,
            "output_route": s.outputRouteLabel,
            "gain": (s.gain * 100).rounded() / 100.0,
            "muted": s.muted,
            "duplicate_on_pixel": s.duplicateOnPixel,
            "target_buffer_ms": s.targetBufferMs,
            "current_buffer_ms": (s.currentBufferMs * 10).rounded() / 10.0,
            "rx_rms": (Double(s.rxRms) * 10_000).rounded() / 10_000.0,
            "packets_rx": s.packetsRx,
            "underruns": s.underruns,
            "status": s.statusDetail,
        ]
        return (try? JSONSerialization.data(withJSONObject: dict, options: [.sortedKeys])) ?? Data("{}".utf8)
    }

    // MARK: - Stream Lifecycle (opQueue)

    private func startSync(isReconnect: Bool) {
        let attemptLabel: Int
        stateLock.lock()
        attemptLabel = reconnectAttempt
        stateLock.unlock()

        stopSync(
            reason: isReconnect ? "Reconnecting Pixel (\(attemptLabel)/\(maxAutoReconnects))…" : "Connecting Pixel…",
            asError: false,
            suppressNotify: true
        )
        loadPixelBridgeConfig()

        guard let adbPath = resolveAdbPath() else {
            clearWantsStreamingAndError("adb missing (install android-platform-tools)")
            return
        }

        let (jarPathOpt, serverVersion) = resolveScrcpyServer()
        guard let jarPath = jarPathOpt else {
            clearWantsStreamingAndError("scrcpy-server missing (install scrcpy)")
            return
        }

        stateLock.lock()
        guard userWantsStreaming && !isShutDown else {
            stateLock.unlock()
            return
        }
        sessionToken &+= 1
        let myToken = sessionToken
        state = .connecting
        packetsRx = 0
        statusDetail = isReconnect
            ? "Reconnecting Pixel (\(reconnectAttempt)/\(maxAutoReconnects))…"
            : "Finding Pixel (ADB / mDNS)…"
        let dup = duplicateOnPixel
        stateLock.unlock()
        emitSnapshot(force: true, broadcastIPC: true)

        guard let targetSerial = resolveOrReconnectADB(adbPath: adbPath) else {
            if isCurrentSession(myToken) {
                if isReconnect && shouldAutoReconnect(myToken) {
                    scheduleAutoReconnect(myToken, note: "Pixel unreachable — retrying…")
                } else {
                    clearWantsStreamingAndError(pickRefusal ?? "Pixel unreachable — check USB or Wireless ADB")
                }
            }
            return
        }
        guard isCurrentSession(myToken) else { return }

        let transport: String
        if targetSerial.caseInsensitiveCompare(usbSerial) == .orderedSame {
            transport = "USB"
        } else if targetSerial.hasPrefix("100.") {
            transport = "Tailscale"
        } else {
            transport = "Wi-Fi LAN"
        }

        stateLock.lock()
        serial = targetSerial
        transportLabel = transport
        statusDetail = "Starting raw 48kHz PCM (\(transport))…"
        stateLock.unlock()
        emitSnapshot(force: true)

        // Push server jar once per serial (dedicated path avoids colliding with Pixel.app mirror)
        if jarPushedForSerial.caseInsensitiveCompare(targetSerial) != .orderedSame {
            let (pushCode, pushOut) = runProcess(adbPath, ["-s", targetSerial, "push", jarPath, remoteJarPath], timeoutSec: 8.0)
            if pushCode != 0 {
                if isCurrentSession(myToken) {
                    let trimmed = pushOut.trimmingCharacters(in: .whitespacesAndNewlines)
                    clearWantsStreamingAndError(trimmed.isEmpty ? "Failed to push audio server to Pixel" : "Push failed: \(trimmed.prefix(48))")
                }
                return
            }
            jarPushedForSerial = targetSerial
        }
        guard isCurrentSession(myToken) else { return }

        // Pick unique scid + local TCP port
        let scid = UInt32.random(in: 1...0x7FFF_FFFF)
        let scidHex = String(format: "%08x", scid)
        let sockName = "scrcpy_\(scidHex)"
        let localPort = pickFreeLocalPort()

        let (fwdCode, _) = runProcess(adbPath, ["-s", targetSerial, "forward", "tcp:\(localPort)", "localabstract:\(sockName)"], timeoutSec: 4.0)
        if fwdCode != 0 {
            if isCurrentSession(myToken) { clearWantsStreamingAndError("ADB port forward failed") }
            return
        }

        stateLock.lock()
        forwardedPort = localPort
        forwardedSerial = targetSerial
        stateLock.unlock()

        // Launch scrcpy-server in audio-only raw 48kHz S16LE stereo mode
        var serverOpts = [
            "scid=\(scidHex)",
            "log_level=error",
            "video=false",
            "audio=true",
            "control=false",
            "cleanup=false",
            "audio_codec=raw",
            "tunnel_forward=true",
            "send_device_meta=false",
            "send_frame_meta=true",
            "send_dummy_byte=true",
        ]
        if dup {
            serverOpts += ["audio_source=playback", "audio_dup=true"]
        } else {
            serverOpts += ["audio_source=output"]
        }

        let shellCmd = "CLASSPATH=\(remoteJarPath) app_process / com.genymobile.scrcpy.Server \(serverVersion) \(serverOpts.joined(separator: " "))"
        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: adbPath)
        proc.arguments = ["-s", targetSerial, "shell", shellCmd]
        var env = ProcessInfo.processInfo.environment
        env["PATH"] = "/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin"
        proc.environment = env
        proc.standardInput = FileHandle.nullDevice
        proc.standardOutput = FileHandle.nullDevice
        let errPipe = Pipe()
        proc.standardError = errPipe
        // Drained in the background for the life of the process: a blocking read here would wait for
        // as long as the server keeps adb shell (and so the pipe) open.
        let errCollector = PipeCollector(errPipe, maxBytes: 16_384)

        do {
            try proc.run()
        } catch {
            errCollector.stop()
            removeForwardSync(adbPath: adbPath)
            if isCurrentSession(myToken) { clearWantsStreamingAndError("Launch failed: \(error.localizedDescription)") }
            return
        }

        stateLock.lock()
        serverProc = proc
        stateLock.unlock()

        // Connect TCP socket & complete scrcpy-server handshake (1-byte dummy + 4-byte '\0raw' codec ID)
        var connectedFD: Int32 = -1
        for _ in 0..<40 {
            if !isCurrentSession(myToken) || !proc.isRunning { break }
            let fd = connectLoopbackTCP(port: localPort)
            if fd >= 0 {
                var dummy: UInt8 = 0
                if recvExact(fd, &dummy, 1) {
                    connectedFD = fd
                    break
                }
                Darwin.close(fd)
            }
            usleep(100_000)
        }

        guard connectedFD >= 0, isCurrentSession(myToken) else {
            if connectedFD >= 0 { Darwin.close(connectedFD) }
            if isCurrentSession(myToken) {
                // A server that exited has written all it will; give the drain a moment to reach EOF.
                // One that is still running is not waited for: whatever it has said so far is used.
                if !proc.isRunning { errCollector.waitForEOF(timeout: 0.5) }
                let errText = errCollector.text.trimmingCharacters(in: .whitespacesAndNewlines)
                // scrcpy-server aborts when the version argument differs from its own
                // ("The server version (x) does not match the client (y)").
                if errText.isEmpty {
                    clearWantsStreamingAndError("Audio handshake timed out (is mirror audio busy?)")
                } else if errText.range(of: "does not match", options: .caseInsensitive) != nil {
                    clearWantsStreamingAndError("scrcpy version mismatch (sent \(serverVersion)) — run scrcpy --version")
                } else {
                    clearWantsStreamingAndError("Pixel audio error: \(errText.prefix(60))")
                }
            }
            return
        }

        var codecHdr = [UInt8](repeating: 0, count: 4)
        guard recvExact(connectedFD, &codecHdr, 4),
              codecHdr[0] == 0x00 && codecHdr[1] == 0x72 && codecHdr[2] == 0x61 && codecHdr[3] == 0x77 else {
            Darwin.close(connectedFD)
            if isCurrentSession(myToken) {
                clearWantsStreamingAndError("Unexpected codec header from Pixel")
            }
            return
        }

        // Switch receive timeout to 15s for steady streaming (closing socket wakes recv immediately)
        var longTv = timeval(tv_sec: 15, tv_usec: 0)
        setsockopt(connectedFD, SOL_SOCKET, SO_RCVTIMEO, &longTv, socklen_t(MemoryLayout<timeval>.size))

        stateLock.lock()
        tcpSock = connectedFD
        state = .streaming
        reconnectAttempt = 0
        statusDetail = dup ? "48kHz PCM · \(transport) · +Speaker" : "48kHz PCM · \(transport)"
        stateLock.unlock()

        linkEngine?.setPixelStreaming(true)
        emitSnapshot(force: true, broadcastIPC: true)
        DispatchQueue.main.async { [weak self] in
            self?.onStreamStarted?()
        }

        // Start a dedicated real-time reader thread (a real Thread, not a GCD worker: the loop
        // blocks in recv for the whole session).
        let reader = Thread { [weak self] in
            self?.readLoop(fd: connectedFD, token: myToken)
        }
        reader.name = "us.thisness.beam.pixelAudio.reader"
        reader.qualityOfService = .userInteractive
        reader.start()
    }

    private func readLoop(fd: Int32, token: UInt64) {
        var hdr = [UInt8](repeating: 0, count: 12)
        var payload = [UInt8](repeating: 0, count: 16384)
        var consecutiveTimeouts = 0

        while isCurrentSession(token) {
            let hdrStatus = recvExactWithTimeoutCheck(fd, &hdr, 12)
            if hdrStatus == .timeout {
                consecutiveTimeouts += 1
                if consecutiveTimeouts >= 2 { break }
                continue
            }
            if hdrStatus == .eofOrError { break }
            consecutiveTimeouts = 0

            let ptsFlags: UInt64 =
                (UInt64(hdr[0]) << 56) | (UInt64(hdr[1]) << 48) |
                (UInt64(hdr[2]) << 40) | (UInt64(hdr[3]) << 32) |
                (UInt64(hdr[4]) << 24) | (UInt64(hdr[5]) << 16) |
                (UInt64(hdr[6]) << 8)  | UInt64(hdr[7])
            let pktLen: Int =
                (Int(hdr[8]) << 24) | (Int(hdr[9]) << 16) |
                (Int(hdr[10]) << 8) | Int(hdr[11])

            if pktLen == 0 { continue }
            if pktLen < 0 || pktLen > 262_144 { break }
            if payload.count < pktLen {
                payload = [UInt8](repeating: 0, count: pktLen)
            }

            let bodyStatus = recvExactWithTimeoutCheck(fd, &payload, pktLen)
            if bodyStatus != .ok { break }

            let isConfig = (ptsFlags & (UInt64(1) << 63)) != 0
            if !isConfig && pktLen >= 4 {
                let frames = pktLen / 4
                payload.withUnsafeBytes { raw in
                    guard let base = raw.baseAddress else { return }
                    let pcmPtr = base.assumingMemoryBound(to: Int16.self)
                    linkEngine?.pushPixelPCM(pcmPtr, frameCount: frames)
                }
                stateLock.lock()
                packetsRx &+= 1
                stateLock.unlock()
            }
        }

        // If stream dropped unexpectedly while user still wants streaming, attempt clean auto-reconnect
        if isCurrentSession(token) {
            if shouldAutoReconnect(token) {
                scheduleAutoReconnect(token, note: "Pixel stream interrupted — reconnecting…")
            } else {
                opQueue.async { [weak self] in
                    guard let self = self, self.isCurrentSession(token) else { return }
                    self.stopSync(reason: "Pixel stream ended", asError: false)
                }
            }
        }
    }

    private func shouldAutoReconnect(_ token: UInt64) -> Bool {
        stateLock.lock()
        let ok = !isShutDown && sessionToken == token && userWantsStreaming && reconnectAttempt < maxAutoReconnects
        stateLock.unlock()
        return ok
    }

    private func scheduleAutoReconnect(_ token: UInt64, note: String) {
        let attempt: Int
        stateLock.lock()
        guard !isShutDown && sessionToken == token && userWantsStreaming else {
            stateLock.unlock()
            return
        }
        reconnectAttempt += 1
        attempt = reconnectAttempt
        state = .connecting
        statusDetail = "\(note) (\(attempt)/\(maxAutoReconnects))"
        stateLock.unlock()
        emitSnapshot(force: true, broadcastIPC: true)

        opQueue.async { [weak self] in
            guard let self = self, self.isCurrentSession(token) else { return }
            self.stopSync(reason: "Reconnecting Pixel (\(attempt)/\(self.maxAutoReconnects))…", asError: false, suppressNotify: true)
            self.stateLock.lock()
            guard self.userWantsStreaming && !self.isShutDown else {
                self.stateLock.unlock()
                return
            }
            self.state = .connecting
            self.jarPushedForSerial = "" // re-verify jar on reconnect in case device rebooted
            self.stateLock.unlock()
            self.emitSnapshot(force: true, broadcastIPC: true)

            let waitMs = attempt * 1500
            var waited = 0
            while waited < waitMs {
                self.stateLock.lock()
                let stillWant = self.userWantsStreaming && !self.isShutDown
                self.stateLock.unlock()
                if !stillWant { return }
                usleep(150_000)
                waited += 150
            }
            self.startSync(isReconnect: true)
        }
    }

    private func stopSync(reason: String, asError: Bool, suppressNotify: Bool = false) {
        stateLock.lock()
        sessionToken &+= 1
        let fd = tcpSock
        tcpSock = -1
        let proc = serverProc
        serverProc = nil
        state = asError ? .error : .idle
        statusDetail = reason
        if !asError {
            transportLabel = "Standby"
        }
        stateLock.unlock()

        if fd >= 0 {
            Darwin.shutdown(fd, SHUT_RDWR)
            Darwin.close(fd)
        }
        if let p = proc, p.isRunning {
            usleep(80_000)
            if p.isRunning {
                p.terminate()
                usleep(80_000)
            }
        }
        removeForwardSync()
        linkEngine?.setPixelStreaming(false)

        if !suppressNotify {
            emitSnapshot(force: true, broadcastIPC: true)
        }
    }

    private func clearWantsStreamingAndError(_ msg: String) {
        stateLock.lock()
        userWantsStreaming = false
        reconnectAttempt = 0
        stateLock.unlock()
        setError(msg)
    }

    private func setError(_ msg: String) {
        stopSync(reason: msg, asError: true)
    }

    private func closeActiveSocketOnly() {
        stateLock.lock()
        let fd = tcpSock
        tcpSock = -1
        stateLock.unlock()
        if fd >= 0 {
            Darwin.shutdown(fd, SHUT_RDWR)
            Darwin.close(fd)
        }
    }

    private func removeForwardSync(adbPath: String? = nil) {
        stateLock.lock()
        let port = forwardedPort
        let ser = forwardedSerial
        forwardedPort = 0
        forwardedSerial = ""
        stateLock.unlock()
        guard port > 0, !ser.isEmpty, let adb = (adbPath ?? resolveAdbPath()) else { return }
        _ = runProcess(adb, ["-s", ser, "forward", "--remove", "tcp:\(port)"], timeoutSec: 2.0)
    }

    private func isCurrentSession(_ token: UInt64) -> Bool {
        stateLock.lock()
        let ok = !isShutDown && (sessionToken == token)
        stateLock.unlock()
        return ok
    }

    // MARK: - Binary Resolution (Homebrew arm64 / Intel / PATH)

    private func resolveAdbPath() -> String? {
        let candidates = [
            "/opt/homebrew/bin/adb",
            "/usr/local/bin/adb",
            NSHomeDirectory() + "/Library/Android/sdk/platform-tools/adb",
        ]
        for c in candidates where FileManager.default.isExecutableFile(atPath: c) {
            return c
        }
        let (code, out) = runProcess("/usr/bin/which", ["adb"], timeoutSec: 2.0)
        if code == 0 {
            let p = out.trimmingCharacters(in: .whitespacesAndNewlines)
            if !p.isEmpty && FileManager.default.isExecutableFile(atPath: p) { return p }
        }
        return nil
    }

    private func resolveScrcpyServer() -> (jarPath: String?, version: String) {
        let fm = FileManager.default
        var jarPath: String? = nil

        let directCandidates = [
            "/opt/homebrew/share/scrcpy/scrcpy-server",
            "/usr/local/share/scrcpy/scrcpy-server",
        ]
        for c in directCandidates where fm.fileExists(atPath: c) {
            jarPath = c
            break
        }

        if jarPath == nil {
            for cellarRoot in ["/opt/homebrew/Cellar/scrcpy", "/usr/local/Cellar/scrcpy"] {
                if let entries = try? fm.contentsOfDirectory(atPath: cellarRoot) {
                    for verDir in entries.sorted(by: >) {
                        let candidate = "\(cellarRoot)/\(verDir)/share/scrcpy/scrcpy-server"
                        if fm.fileExists(atPath: candidate) {
                            jarPath = candidate
                            break
                        }
                    }
                }
                if jarPath != nil { break }
            }
        }

        guard let foundJar = jarPath else {
            return (nil, defaultServerVersion)
        }

        // Detect matching scrcpy version dynamically (scrcpy binary --version -> symlink path -> fallback)
        for scrcpyBin in ["/opt/homebrew/bin/scrcpy", "/usr/local/bin/scrcpy"] {
            if fm.isExecutableFile(atPath: scrcpyBin) {
                let (code, out) = runProcess(scrcpyBin, ["--version"], timeoutSec: 2.0)
                if code == 0 {
                    if let ver = extractVersion(from: out) {
                        return (foundJar, ver)
                    }
                }
            }
        }

        let resolvedPath = URL(fileURLWithPath: foundJar).resolvingSymlinksInPath().path
        if let ver = extractVersion(from: resolvedPath) {
            return (foundJar, ver)
        }
        return (foundJar, defaultServerVersion)
    }

    private func extractVersion(from text: String) -> String? {
        guard let re = try? NSRegularExpression(pattern: #"(?:scrcpy\s+|/scrcpy/)(\d+\.\d+(?:\.\d+)?)"#, options: [.caseInsensitive]) else {
            return nil
        }
        let range = NSRange(text.startIndex..<text.endIndex, in: text)
        if let m = re.firstMatch(in: text, options: [], range: range),
           m.numberOfRanges >= 2,
           let r = Range(m.range(at: 1), in: text) {
            return String(text[r])
        }
        return nil
    }

    // MARK: - ADB On-Demand Discovery (USB -> Wireless -> `adb mdns services` / dns-sd at known addresses)
    //
    // Capture only ever starts on the phone the user chose: the pinned pixel_usb_serial (checked
    // against ro.serialno for network connections), or, with no pin, the only USB-attached device or
    // a device at the configured pixel_lan_ip / pixel_tailscale_ip. Never "whatever is online first",
    // never every _adb-tls-connect advertiser on the LAN, and no plaintext `adb connect <ip>:5555`.
    // Same rules as SelectAdbDevice in BeamWin's BeamPixelAudioEngine.cs.

    /// adb serials of network connections: `ip:port` or an mDNS service name.
    static func isNetworkAdbSerial(_ serial: String) -> Bool {
        return serial.contains(":") || serial.range(of: "._adb", options: .caseInsensitive) != nil
    }

    /// Pure device choice. With a pinned serial: that device, or network connections to be checked
    /// against ro.serialno (`verify`), never anything else. Without a pin: the only USB device, else a
    /// device at the configured LAN / Tailscale address. Several USB devices without a pin is refused.
    static func selectAdbDevice(online: [String], pinnedSerial: String, lanIP: String, tailscaleIP: String)
        -> (pick: String?, verify: [String], refusal: String?) {
        if online.isEmpty { return (nil, [], nil) }
        if !pinnedSerial.isEmpty {
            if let exact = online.first(where: { $0.caseInsensitiveCompare(pinnedSerial) == .orderedSame }) {
                return (exact, [], nil)
            }
            return (nil, online.filter { isNetworkAdbSerial($0) }, "Pinned phone (pixel_usb_serial) is not connected")
        }
        let usb = online.filter { !isNetworkAdbSerial($0) }
        if usb.count == 1 { return (usb[0], [], nil) }
        if usb.count > 1 { return (nil, [], "Several Android devices attached — set pixel_usb_serial") }
        for ip in [lanIP, tailscaleIP] where !ip.isEmpty {
            if let match = online.first(where: { $0.hasPrefix(ip + ":") }) { return (match, [], nil) }
        }
        return (nil, [], "Connected phone is not the configured one — set pixel_usb_serial or pixel_lan_ip")
    }

    private func pickOnlineDevice(adbPath: String) -> String? {
        let (_, devOut) = runProcess(adbPath, ["devices"], timeoutSec: 4.0)
        var online: [String] = []
        for line in devOut.split(separator: "\n").dropFirst() {
            let parts = line.split(whereSeparator: { $0.isWhitespace })
            if parts.count >= 2 && parts[1] == "device" {
                online.append(String(parts[0]))
            }
        }
        let choice = Self.selectAdbDevice(online: online, pinnedSerial: usbSerial, lanIP: lanIP, tailscaleIP: tailscaleIP)
        pickRefusal = choice.refusal
        for candidate in choice.verify {
            // A network connection claims to be the pinned phone: ask it (a reused IP or another
            // phone's advertiser must not get the audio server or start capture).
            let (code, serialNo) = runProcess(adbPath, ["-s", candidate, "shell", "getprop", "ro.serialno"], timeoutSec: 3.0)
            if code == 0,
               serialNo.trimmingCharacters(in: .whitespacesAndNewlines).caseInsensitiveCompare(usbSerial) == .orderedSame {
                pickRefusal = nil
                return candidate
            }
        }
        return choice.pick
    }

    private func resolveOrReconnectADB(adbPath: String) -> String? {
        if let found = pickOnlineDevice(adbPath: adbPath) {
            return found
        }

        // 1. Android 11+ Wireless debugging (TLS, paired): rotating port, found via `adb mdns services`.
        //    Only advertisers that are the pinned phone or sit at a configured phone address are tried.
        let (mdnsCode, mdnsOut) = runProcess(adbPath, ["mdns", "services"], timeoutSec: 4.0)
        if mdnsCode == 0 && !mdnsOut.isEmpty,
           let re = try? NSRegularExpression(pattern: #"(\d{1,3}(?:\.\d{1,3}){3}):(\d{2,5})"#, options: []) {
            var candidates: [(endpoint: String, port: String, matchesPin: Bool)] = []
            for rawLine in mdnsOut.components(separatedBy: .newlines) {
                guard rawLine.localizedCaseInsensitiveContains("_adb-tls-connect._tcp") else { continue }
                let range = NSRange(rawLine.startIndex..<rawLine.endIndex, in: rawLine)
                if let m = re.firstMatch(in: rawLine, options: [], range: range),
                   m.numberOfRanges >= 3,
                   let epRange = Range(m.range(at: 0), in: rawLine),
                   let ipRange = Range(m.range(at: 1), in: rawLine),
                   let portRange = Range(m.range(at: 2), in: rawLine) {
                    let matchesPin = !usbSerial.isEmpty && rawLine.localizedCaseInsensitiveContains(usbSerial)
                    let ip = String(rawLine[ipRange])
                    let atKnownAddress = (!lanIP.isEmpty && ip == lanIP) || (!tailscaleIP.isEmpty && ip == tailscaleIP)
                    if matchesPin || atKnownAddress {
                        candidates.append((String(rawLine[epRange]), String(rawLine[portRange]), matchesPin))
                    }
                }
            }
            for cand in candidates.sorted(by: { $0.matchesPin && !$1.matchesPin }) {
                _ = runProcess(adbPath, ["connect", cand.endpoint], timeoutSec: 3.0)
                if let found = pickOnlineDevice(adbPath: adbPath) { return found }
                if cand.matchesPin && !tailscaleIP.isEmpty {
                    _ = runProcess(adbPath, ["connect", "\(tailscaleIP):\(cand.port)"], timeoutSec: 3.0)
                    if let found = pickOnlineDevice(adbPath: adbPath) { return found }
                }
            }
        }

        // 2. macOS Bonjour dns-sd fallback for rotating TLS wireless debugging port
        if !lanIP.isEmpty || !tailscaleIP.isEmpty {
            let script = """
            BOUT=$(perl -e 'alarm 2; exec @ARGV' dns-sd -B _adb-tls-connect._tcp local. 2>/dev/null || true)
            INST=$(echo "$BOUT" | awk '/Add/{print $7; exit}')
            if [ -n "$INST" ]; then
              LOUT=$(perl -e 'alarm 2; exec @ARGV' dns-sd -L "$INST" _adb-tls-connect._tcp local. 2>/dev/null || true)
              PORT=$(echo "$LOUT" | sed -n 's/.*can be reached at [^:]*:\\([0-9]*\\).*/\\1/p' | head -n 1)
              if [ -n "$PORT" ]; then
                CONNECTED=0
                if [ -n "$1" ] && "$3" connect "$1:$PORT" 2>/dev/null | grep -qi "connected"; then
                  CONNECTED=1
                fi
                if [ "$CONNECTED" -eq 0 ] && [ -n "$2" ]; then
                  "$3" connect "$2:$PORT" >/dev/null 2>&1 || true
                fi
              fi
            fi
            """
            // The script text is constant: the LAN IP, Tailscale IP and adb path go in as positional
            // parameters ($1, $2, $3), so nothing read from a config file is ever parsed as shell code.
            _ = runProcess("/bin/zsh", ["-c", script, "zsh", lanIP, tailscaleIP, adbPath], timeoutSec: 6.0)
            if let found = pickOnlineDevice(adbPath: adbPath) {
                return found
            }
        }

        return nil
    }

    // MARK: - Low-Level TCP & Process Helpers

    private enum RecvStatus {
        case ok
        case timeout
        case eofOrError
    }

    private func pickFreeLocalPort() -> UInt16 {
        for _ in 0..<20 {
            let candidate = UInt16.random(in: 27200...27500)
            let fd = Darwin.socket(AF_INET, SOCK_STREAM, 0)
            if fd < 0 { continue }
            var yes: Int32 = 1
            setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &yes, socklen_t(MemoryLayout<Int32>.size))
            var addr = sockaddr_in()
            addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
            addr.sin_family = sa_family_t(AF_INET)
            addr.sin_port = candidate.bigEndian
            addr.sin_addr.s_addr = inet_addr("127.0.0.1")
            let ok = withUnsafePointer(to: &addr) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    Darwin.bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) == 0
                }
            }
            Darwin.close(fd)
            if ok { return candidate }
        }
        return 27219
    }

    private func connectLoopbackTCP(port: UInt16) -> Int32 {
        let fd = Darwin.socket(AF_INET, SOCK_STREAM, 0)
        guard fd >= 0 else { return -1 }
        var noDelay: Int32 = 1
        setsockopt(fd, IPPROTO_TCP, TCP_NODELAY, &noDelay, socklen_t(MemoryLayout<Int32>.size))
        var noSigPipe: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &noSigPipe, socklen_t(MemoryLayout<Int32>.size))
        var tv = timeval(tv_sec: 1, tv_usec: 500_000)
        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = port.bigEndian
        addr.sin_addr.s_addr = inet_addr("127.0.0.1")

        let res = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.connect(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        if res != 0 {
            Darwin.close(fd)
            return -1
        }
        return fd
    }

    private func recvExact(_ fd: Int32, _ dst: UnsafeMutablePointer<UInt8>, _ count: Int) -> Bool {
        recvExactWithTimeoutCheck(fd, dst, count) == .ok
    }

    private func recvExactWithTimeoutCheck(_ fd: Int32, _ dst: UnsafeMutablePointer<UInt8>, _ count: Int) -> RecvStatus {
        var got = 0
        while got < count {
            let n = Darwin.recv(fd, dst.advanced(by: got), count - got, 0)
            if n > 0 {
                got += n
            } else if n == 0 {
                return .eofOrError
            } else {
                if errno == EINTR { continue }
                if errno == EAGAIN || errno == EWOULDBLOCK {
                    return got == 0 ? .timeout : .eofOrError
                }
                return .eofOrError
            }
        }
        return .ok
    }

    @discardableResult
    private func runProcess(_ executable: String, _ args: [String], timeoutSec: Double) -> (Int32, String) {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: executable)
        p.arguments = args
        var env = ProcessInfo.processInfo.environment
        env["PATH"] = "/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin"
        p.environment = env
        let pipe = Pipe()
        p.standardOutput = pipe
        p.standardError = pipe
        // Drained while the child runs (a full pipe would stall it), and never read with a blocking call.
        let collector = PipeCollector(pipe)
        let sem = DispatchSemaphore(value: 0)
        p.terminationHandler = { _ in sem.signal() }
        do {
            try p.run()
        } catch {
            collector.stop()
            return (-1, error.localizedDescription)
        }
        if sem.wait(timeout: .now() + timeoutSec) == .timedOut {
            p.terminate()
            collector.stop()
            return (-2, "timed out")
        }
        // The output is complete at EOF. A grandchild that inherited the pipe (adb starting its
        // server daemon) can keep it open, so this wait is bounded.
        if !collector.waitForEOF(timeout: 1.0) { collector.stop() }
        return (p.terminationStatus, collector.text)
    }

    // MARK: - State Notifications

    private func emitSnapshot(force: Bool = false, broadcastIPC: Bool = false) {
        let snap = snapshot()
        let key = "\(snap.state.rawValue)|\(snap.serial)|\(snap.transportLabel)|\(snap.outputRouteLabel)|\(Int((snap.gain * 100).rounded()))|\(snap.muted)|\(snap.duplicateOnPixel)|\(snap.targetBufferMs)|\(snap.statusDetail)"
        stateLock.lock()
        let changed = force || (key != lastEmittedKey)
        if changed { lastEmittedKey = key }
        stateLock.unlock()

        if broadcastIPC {
            DistributedNotificationCenter.default().postNotificationName(
                Self.changedNotification,
                object: nil,
                userInfo: nil,
                deliverImmediately: true
            )
        }
        guard changed else { return }
        DispatchQueue.main.async { [weak self] in
            self?.onStateChanged?(snap)
        }
    }
}
