import AudioToolbox
import CoreAudio
import Darwin
import Foundation

// MARK: - Optical (S/PDIF) keep-alive, in process

/// Plays 48 kHz / 16-bit stereo digital silence to the USB S/PDIF (optical) adapter so the optical
/// link stays clock-locked and the Beam does not cut the start of sounds after a pause. It plays
/// only to that adapter, picked by its CoreAudio UID, never to speakers or headphones.
///
/// Beam.app no longer needs the separately compiled `sonos-spdif-keepalive` helper for this (it is
/// still what the optional Python CLI's `keepalive` command starts). Same AudioQueue setup as
/// macos/cli/spdif_keepalive.c; Windows twin: windows/BeamWin/Services/OpticalKeepAlive.cs.
///
/// While the user wants it on and the adapter is unplugged, it waits and starts again on the next
/// audio-state refresh that sees the adapter (`reconcile`). It runs as long as Beam.app runs.
final class OpticalKeepAlive: @unchecked Sendable {
    static let shared = OpticalKeepAlive()

    /// PID file of the helper the CLI starts (`sonos-beam keepalive on`). Still read so a helper
    /// started from a terminal shows as running in the app and can be switched off there.
    static let legacyPidPath = NSString(string: "~/.config/sonos-beam/keepalive.pid").expandingTildeInPath

    static let noAdapterProblem = "no USB S/PDIF (optical) adapter is connected to this Mac."

    private static let bufferCount = 3
    private static let bufferBytes: UInt32 = 48_000 * 4  // 1 s each, so the queue wakes about once a second
    private static let retryAfterFailure: TimeInterval = 10

    private let lock = NSLock()
    private var queue: AudioQueueRef?
    private var deviceUID = ""
    private var wanted = false
    private var lastFailure: Date?
    private let callbackQueue = DispatchQueue(label: "beam.optical-keepalive", qos: .utility)

    /// True while this app is playing silence to the adapter.
    var isRunning: Bool {
        lock.lock()
        defer { lock.unlock() }
        return queue != nil
    }

    /// True while this app's keep-alive or a CLI-started helper is running.
    var isActive: Bool { isRunning || Self.legacyHelperPID() != nil }

    /// File name of the helper binary the CLI starts (KEEPALIVE_BIN in macos/cli/sonos-beam).
    static let legacyHelperName = "sonos-spdif-keepalive"

    static func legacyHelperPID() -> pid_t? {
        guard let text = try? String(contentsOfFile: legacyPidPath, encoding: .utf8),
              let pid = Int32(text.trimmingCharacters(in: .whitespacesAndNewlines)), pid > 0,
              Darwin.kill(pid, 0) == 0, isLegacyHelper(pid) else { return nil }
        return pid
    }

    /// The PID file survives reboots and helper crashes, so its number may since belong to another
    /// process. It is trusted only while that process runs the helper binary, so the app never
    /// shows an unrelated process as the keep-alive or sends it SIGTERM.
    private static func isLegacyHelper(_ pid: pid_t) -> Bool {
        var buf = [CChar](repeating: 0, count: Int(MAXPATHLEN) * 4)
        guard proc_pidpath(pid, &buf, UInt32(buf.count)) > 0 else { return false }
        let path = buf.withUnsafeBufferPointer { String(cString: $0.baseAddress!) }
        return (path as NSString).lastPathComponent == legacyHelperName
    }

    /// Switches the keep-alive on for the adapter `uid` (empty: no adapter connected). Returns nil
    /// when it is playing, otherwise the reason it is not; with no adapter nothing is remembered.
    func enable(deviceUID uid: String) -> String? {
        guard !uid.isEmpty else { return Self.noAdapterProblem }
        lock.lock()
        wanted = true
        lastFailure = nil
        lock.unlock()
        return start(deviceUID: uid)
    }

    /// Switches the keep-alive off, including a helper started by the CLI.
    func disable() {
        lock.lock()
        wanted = false
        lock.unlock()
        stopQueue()
        if let pid = Self.legacyHelperPID() { _ = Darwin.kill(pid, SIGTERM) }
        try? FileManager.default.removeItem(atPath: Self.legacyPidPath)
    }

    /// Called with the adapter found by each audio-state refresh (nil: none). Stops playback when
    /// the adapter is gone or replaced, and starts it again when it is wanted and an adapter is back.
    func reconcile(spdifDeviceUID uid: String?) {
        lock.lock()
        let playingUID = queue != nil ? deviceUID : nil
        let shouldPlay = wanted
        let coolingDown = lastFailure.map { Date().timeIntervalSince($0) < Self.retryAfterFailure } ?? false
        lock.unlock()

        if let playing = playingUID, playing != uid {
            stopQueue()
        } else if playingUID != nil {
            return
        }
        if shouldPlay, let uid = uid, !uid.isEmpty, !coolingDown {
            _ = start(deviceUID: uid)
        }
    }

    private func start(deviceUID uid: String) -> String? {
        lock.lock()
        defer { lock.unlock() }
        // A refresh racing with disable() must not start it again.
        if queue != nil || !wanted { return nil }
        if let problem = Self.makeQueue(deviceUID: uid, callbackQueue: callbackQueue, into: &queue) {
            lastFailure = Date()
            return problem
        }
        deviceUID = uid
        return nil
    }

    /// Takes the queue out under the lock and disposes of it outside it, so a buffer callback that
    /// is running at that moment never waits on the lock.
    private func stopQueue() {
        lock.lock()
        let q = queue
        queue = nil
        deviceUID = ""
        lock.unlock()
        if let q = q {
            AudioQueueStop(q, true)
            AudioQueueDispose(q, true)
        }
    }

    private static func makeQueue(deviceUID uid: String, callbackQueue: DispatchQueue, into slot: inout AudioQueueRef?) -> String? {
        var format = AudioStreamBasicDescription(
            mSampleRate: 48_000,
            mFormatID: kAudioFormatLinearPCM,
            mFormatFlags: kAudioFormatFlagIsSignedInteger | kAudioFormatFlagIsPacked,
            mBytesPerPacket: 4,
            mFramesPerPacket: 1,
            mBytesPerFrame: 4,
            mChannelsPerFrame: 2,
            mBitsPerChannel: 16,
            mReserved: 0)
        var created: AudioQueueRef?
        var err = AudioQueueNewOutputWithDispatchQueue(&created, &format, 0, callbackQueue) { aq, buffer in
            fillSilence(buffer)
            _ = AudioQueueEnqueueBuffer(aq, buffer, 0, nil)
        }
        guard err == noErr, let q = created else { return "the audio queue could not be created (OSStatus \(err))." }

        var cfUID: CFString = uid as CFString
        err = AudioQueueSetProperty(q, kAudioQueueProperty_CurrentDevice, &cfUID, UInt32(MemoryLayout<CFString>.size))
        guard err == noErr else {
            AudioQueueDispose(q, true)
            return "the S/PDIF adapter refused playback (OSStatus \(err))."
        }
        for _ in 0..<bufferCount {
            var buffer: AudioQueueBufferRef?
            guard AudioQueueAllocateBuffer(q, bufferBytes, &buffer) == noErr, let b = buffer else {
                AudioQueueDispose(q, true)
                return "audio buffers could not be allocated."
            }
            fillSilence(b)
            _ = AudioQueueEnqueueBuffer(q, b, 0, nil)
        }
        err = AudioQueueStart(q, nil)
        guard err == noErr else {
            AudioQueueDispose(q, true)
            return "playback could not start (OSStatus \(err))."
        }
        slot = q
        return nil
    }

    private static func fillSilence(_ buffer: AudioQueueBufferRef) {
        memset(buffer.pointee.mAudioData, 0, Int(buffer.pointee.mAudioDataBytesCapacity))
        buffer.pointee.mAudioDataByteSize = buffer.pointee.mAudioDataBytesCapacity
    }
}
