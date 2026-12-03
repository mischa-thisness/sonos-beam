// measure_latency.swift — Precision CoreAudio mHostTime acoustic latency measurer
// Emits 3 short, gentle logarithmic sine chirps to the S/PDIF adapter while recording a microphone.
// Cross-correlates via matched filter to measure exact end-to-end acoustic latency (sub-ms precision).
//
//   measure_latency [--output <name>] [--input <name>]
//
// --output: part of the output device name (default: the first output whose name matches the built-in
// S/PDIF patterns in config/device-patterns.json: spdif, s/pdif, optical, toslink).
// --input: part of the input device name (default: the system default input).
import AudioToolbox
import CoreAudio
import Darwin
import Foundation

final class AcousticMeasurer {
    let sampleRate: Double = 48000.0
    let chirpLen: Int = 3840 // 80 ms @ 48kHz
    let totalPlaySamples: Int = 48000 * 3 // 3.0 s
    let chirpStarts: [Int] = [19200, 57600, 96000] // 0.4s, 1.2s, 2.0s

    var chirp: [Float] = []
    var playBuf: [Float] = []
    var playPos: Int = 0
    var chirpWriteNowHost: [UInt64] = [0, 0, 0]
    var chirpStampHost: [UInt64] = [0, 0, 0]

    var recSamples: [Float] = []
    var recChunkStartIdx: [Int] = []
    var recChunkNowHost: [UInt64] = []
    var recChunkStampHost: [UInt64] = []
    let recLock = NSLock()

    var outAU: AudioUnit?
    var inAU: AudioUnit?
    var outChannels: Int = 2
    var inChannels: Int = 1

    var timebaseInfo = mach_timebase_info_data_t()

    init() {
        mach_timebase_info(&timebaseInfo)
        // Generate 80 ms log sine sweep 600 Hz -> 4500 Hz with Hann window, -12 dBFS (0.25)
        let f0 = 600.0, f1 = 4500.0
        let T = Double(chirpLen) / sampleRate
        let k = log(f1 / f0) / T
        chirp = (0..<chirpLen).map { i in
            let t = Double(i) / sampleRate
            let phase = 2.0 * Double.pi * f0 * (exp(k * t) - 1.0) / k
            let win = 0.5 * (1.0 - cos(2.0 * Double.pi * Double(i) / Double(chirpLen - 1)))
            return Float(0.25 * win * sin(phase))
        }
        playBuf = [Float](repeating: 0, count: totalPlaySamples)
        for s in chirpStarts {
            for i in 0..<chirpLen { playBuf[s + i] = chirp[i] }
        }
        recSamples.reserveCapacity(48000 * 4)
    }

    func hostToMs(_ ticks: Int64) -> Double {
        let ns = Double(ticks) * Double(timebaseInfo.numer) / Double(timebaseInfo.denom)
        return ns / 1_000_000.0
    }

    /// Built-in S/PDIF name patterns (plain substrings of config/device-patterns.json "spdif").
    static let spdifNeedles = ["spdif", "s/pdif", "optical", "toslink"]

    /// The value after `flag` on the command line, or nil.
    static func argument(_ flag: String) -> String? {
        let args = CommandLine.arguments
        guard let i = args.firstIndex(of: flag), i + 1 < args.count else { return nil }
        let v = args[i + 1].trimmingCharacters(in: .whitespacesAndNewlines)
        return v.isEmpty ? nil : v
    }

    static func defaultInputDevice() -> AudioDeviceID? {
        var addr = AudioObjectPropertyAddress(mSelector: kAudioHardwarePropertyDefaultInputDevice, mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
        var dev = AudioDeviceID(0)
        var sz = UInt32(MemoryLayout<AudioDeviceID>.size)
        guard AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &addr, 0, nil, &sz, &dev) == noErr, dev != 0 else { return nil }
        return dev
    }

    /// First device in `isInput` scope whose name contains any of `needles` (case-insensitive), or
    /// exactly `deviceID` when that is given.
    static func findDevice(_ needles: [String], isInput: Bool, deviceID: AudioDeviceID? = nil) -> (AudioDeviceID, Double, UInt32, UInt32, UInt32, UInt32)? {
        var addr = AudioObjectPropertyAddress(mSelector: kAudioHardwarePropertyDevices, mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
        var sz: UInt32 = 0
        guard AudioObjectGetPropertyDataSize(AudioObjectID(kAudioObjectSystemObject), &addr, 0, nil, &sz) == noErr else { return nil }
        var devs = [AudioDeviceID](repeating: 0, count: Int(sz) / 4)
        guard AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &addr, 0, nil, &sz, &devs) == noErr else { return nil }
        let scope = isInput ? kAudioDevicePropertyScopeInput : kAudioDevicePropertyScopeOutput

        for d in devs {
            var saddr = AudioObjectPropertyAddress(mSelector: kAudioDevicePropertyStreams, mScope: scope, mElement: kAudioObjectPropertyElementMain)
            var ssz: UInt32 = 0
            if AudioObjectGetPropertyDataSize(d, &saddr, 0, nil, &ssz) != noErr || ssz == 0 { continue }

            var naddr = AudioObjectPropertyAddress(mSelector: kAudioObjectPropertyName, mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
            var cfStr: Unmanaged<CFString>?
            var nsz = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
            guard AudioObjectGetPropertyData(d, &naddr, 0, nil, &nsz, &cfStr) == noErr,
                  let name = cfStr?.takeRetainedValue() as String? else { continue }
            if let want = deviceID {
                if d != want { continue }
            } else if !needles.contains(where: { name.lowercased().contains($0.lowercased()) }) {
                continue
            }

            var sr: Double = 48000
            var srSz: UInt32 = 8
            var srAddr = AudioObjectPropertyAddress(mSelector: kAudioDevicePropertyNominalSampleRate, mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
            AudioObjectGetPropertyData(d, &srAddr, 0, nil, &srSz, &sr)

            func getU32(_ sel: AudioObjectPropertySelector, _ sc: AudioObjectPropertyScope, _ obj: AudioObjectID = d) -> UInt32 {
                var a = AudioObjectPropertyAddress(mSelector: sel, mScope: sc, mElement: kAudioObjectPropertyElementMain)
                var v: UInt32 = 0
                var vsz: UInt32 = 4
                AudioObjectGetPropertyData(obj, &a, 0, nil, &vsz, &v)
                return v
            }
            var stms = [AudioStreamID](repeating: 0, count: Int(ssz) / 4)
            AudioObjectGetPropertyData(d, &saddr, 0, nil, &ssz, &stms)
            let dLat = getU32(kAudioDevicePropertyLatency, scope)
            let sLat = getU32(kAudioStreamPropertyLatency, kAudioObjectPropertyScopeGlobal, stms[0])
            let safe = getU32(kAudioDevicePropertySafetyOffset, scope)
            let bufF = getU32(kAudioDevicePropertyBufferFrameSize, scope)
            return (d, sr, dLat, sLat, safe, bufF)
        }
        return nil
    }

    func run() -> Int32 {
        let outArg = Self.argument("--output")
        let inArg = Self.argument("--input")
        guard let outInfo = Self.findDevice(outArg.map { [$0] } ?? Self.spdifNeedles, isInput: false) else {
            fputs("ERR: No output device matches \(outArg ?? "the S/PDIF patterns"); pass --output <name>\n", stderr)
            return 1
        }
        let inInfoFound: (AudioDeviceID, Double, UInt32, UInt32, UInt32, UInt32)?
        if let inArg = inArg {
            inInfoFound = Self.findDevice([inArg], isInput: true)
        } else if let def = Self.defaultInputDevice() {
            inInfoFound = Self.findDevice([], isInput: true, deviceID: def)
        } else {
            inInfoFound = nil
        }
        guard let inInfo = inInfoFound else {
            fputs("ERR: No input device \(inArg ?? "(no default input)"); pass --input <name>\n", stderr)
            return 1
        }
        var outDev = outInfo.0
        var inDev = inInfo.0

        print(String(format: "OUT Device: id=%u sr=%.0f devLat=%u stmLat=%u safety=%u buf=%u (hw=%.2fms)",
                     outDev, outInfo.1, outInfo.2, outInfo.3, outInfo.4, outInfo.5,
                     Double(outInfo.2 + outInfo.3 + outInfo.4) / outInfo.1 * 1000.0))
        print(String(format: "IN  Device: id=%u sr=%.0f devLat=%u stmLat=%u safety=%u buf=%u (hw=%.2fms)",
                     inDev, inInfo.1, inInfo.2, inInfo.3, inInfo.4, inInfo.5,
                     Double(inInfo.2 + inInfo.3 + inInfo.4) / inInfo.1 * 1000.0))

        var desc = AudioComponentDescription(
            componentType: kAudioUnitType_Output,
            componentSubType: kAudioUnitSubType_HALOutput,
            componentManufacturer: kAudioUnitManufacturer_Apple,
            componentFlags: 0,
            componentFlagsMask: 0
        )
        guard let comp = AudioComponentFindNext(nil, &desc) else { return 1 }

        // --- Setup Output AU ---
        guard AudioComponentInstanceNew(comp, &outAU) == noErr, let oau = outAU else { return 1 }
        AudioUnitSetProperty(oau, kAudioOutputUnitProperty_CurrentDevice, kAudioUnitScope_Global, 0, &outDev, 4)
        var outFmt = AudioStreamBasicDescription(
            mSampleRate: sampleRate,
            mFormatID: kAudioFormatLinearPCM,
            mFormatFlags: kAudioFormatFlagIsFloat | kAudioFormatFlagIsPacked,
            mBytesPerPacket: 8,
            mFramesPerPacket: 1,
            mBytesPerFrame: 8,
            mChannelsPerFrame: 2,
            mBitsPerChannel: 32,
            mReserved: 0
        )
        AudioUnitSetProperty(oau, kAudioUnitProperty_StreamFormat, kAudioUnitScope_Input, 0, &outFmt, UInt32(MemoryLayout<AudioStreamBasicDescription>.size))

        let selfPtr = Unmanaged.passUnretained(self).toOpaque()
        var renderCB = AURenderCallbackStruct(
            inputProc: { refCon, _, inTimeStamp, _, inNumberFrames, ioData -> OSStatus in
                let me = Unmanaged<AcousticMeasurer>.fromOpaque(refCon).takeUnretainedValue()
                guard let ioData = ioData else { return noErr }
                let now = mach_absolute_time()
                let stamp = inTimeStamp.pointee.mHostTime
                let n = Int(inNumberFrames)
                let startPos = me.playPos

                for (idx, cs) in me.chirpStarts.enumerated() {
                    if cs >= startPos && cs < startPos + n && me.chirpWriteNowHost[idx] == 0 {
                        let offFrames = Double(cs - startPos)
                        let offTicks = UInt64(offFrames / me.sampleRate * 1e9 * Double(me.timebaseInfo.denom) / Double(me.timebaseInfo.numer))
                        me.chirpWriteNowHost[idx] = now + offTicks
                        me.chirpStampHost[idx] = stamp + offTicks
                    }
                }

                let ab = ioData.pointee.mBuffers
                guard let ptr = ab.mData?.assumingMemoryBound(to: Float.self) else { return noErr }
                for i in 0..<n {
                    let s: Float = (startPos + i < me.playBuf.count) ? me.playBuf[startPos + i] : 0.0
                    ptr[i * 2] = s
                    ptr[i * 2 + 1] = s
                }
                me.playPos += n
                return noErr
            },
            inputProcRefCon: selfPtr
        )
        AudioUnitSetProperty(oau, kAudioUnitProperty_SetRenderCallback, kAudioUnitScope_Input, 0, &renderCB, UInt32(MemoryLayout<AURenderCallbackStruct>.size))

        // --- Setup Input AU ---
        guard AudioComponentInstanceNew(comp, &inAU) == noErr, let iau = inAU else { return 1 }
        var enableIO: UInt32 = 1
        var disableIO: UInt32 = 0
        AudioUnitSetProperty(iau, kAudioOutputUnitProperty_EnableIO, kAudioUnitScope_Input, 1, &enableIO, 4)
        AudioUnitSetProperty(iau, kAudioOutputUnitProperty_EnableIO, kAudioUnitScope_Output, 0, &disableIO, 4)
        AudioUnitSetProperty(iau, kAudioOutputUnitProperty_CurrentDevice, kAudioUnitScope_Global, 0, &inDev, 4)
        var inFmt = AudioStreamBasicDescription(
            mSampleRate: sampleRate,
            mFormatID: kAudioFormatLinearPCM,
            mFormatFlags: kAudioFormatFlagIsFloat | kAudioFormatFlagIsPacked,
            mBytesPerPacket: 4,
            mFramesPerPacket: 1,
            mBytesPerFrame: 4,
            mChannelsPerFrame: 1,
            mBitsPerChannel: 32,
            mReserved: 0
        )
        AudioUnitSetProperty(iau, kAudioUnitProperty_StreamFormat, kAudioUnitScope_Output, 1, &inFmt, UInt32(MemoryLayout<AudioStreamBasicDescription>.size))

        var inputCB = AURenderCallbackStruct(
            inputProc: { refCon, ioActionFlags, inTimeStamp, inBusNumber, inNumberFrames, _ -> OSStatus in
                let me = Unmanaged<AcousticMeasurer>.fromOpaque(refCon).takeUnretainedValue()
                guard let iau = me.inAU else { return noErr }
                let now = mach_absolute_time()
                let stamp = inTimeStamp.pointee.mHostTime
                let n = Int(inNumberFrames)
                var tmp = [Float](repeating: 0, count: n)
                let err = tmp.withUnsafeMutableBytes { raw -> OSStatus in
                    var abl = AudioBufferList(
                        mNumberBuffers: 1,
                        mBuffers: AudioBuffer(mNumberChannels: 1, mDataByteSize: UInt32(n * 4), mData: raw.baseAddress)
                    )
                    return AudioUnitRender(iau, ioActionFlags, inTimeStamp, inBusNumber, inNumberFrames, &abl)
                }
                if err == noErr {
                    me.recLock.lock()
                    me.recChunkStartIdx.append(me.recSamples.count)
                    me.recChunkNowHost.append(now)
                    me.recChunkStampHost.append(stamp)
                    me.recSamples.append(contentsOf: tmp)
                    me.recLock.unlock()
                }
                return err
            },
            inputProcRefCon: selfPtr
        )
        AudioUnitSetProperty(iau, kAudioOutputUnitProperty_SetInputCallback, kAudioUnitScope_Global, 0, &inputCB, UInt32(MemoryLayout<AURenderCallbackStruct>.size))

        guard AudioUnitInitialize(oau) == noErr, AudioUnitInitialize(iau) == noErr else {
            fputs("ERR: AudioUnitInitialize failed\n", stderr)
            return 1
        }
        guard AudioOutputUnitStart(iau) == noErr, AudioOutputUnitStart(oau) == noErr else {
            fputs("ERR: AudioOutputUnitStart failed\n", stderr)
            return 1
        }

        usleep(2_850_000)

        AudioOutputUnitStop(oau)
        AudioOutputUnitStop(iau)
        AudioUnitUninitialize(oau)
        AudioUnitUninitialize(iau)
        AudioComponentInstanceDispose(oau)
        AudioComponentInstanceDispose(iau)

        // Matched-filter analysis for each chirp
        recLock.lock()
        let samples = recSamples
        let chunkStarts = recChunkStartIdx
        let chunkNows = recChunkNowHost
        let chunkStamps = recChunkStampHost
        recLock.unlock()

        func sampleIndexToHost(_ idx: Int, stamps: [UInt64]) -> UInt64 {
            var lo = 0, hi = chunkStarts.count - 1
            while lo < hi {
                let mid = (lo + hi + 1) / 2
                if chunkStarts[mid] <= idx { lo = mid } else { hi = mid - 1 }
            }
            let off = Double(idx - chunkStarts[lo])
            let offTicks = UInt64(max(0, off) / sampleRate * 1e9 * Double(timebaseInfo.denom) / Double(timebaseInfo.numer))
            return stamps[lo] + offTicks
        }

        // Convert host time of chirp start to approximate sample index in recSamples
        var cbLatencies: [Double] = []
        var hwLatencies: [Double] = []
        var snrs: [Double] = []

        for k in 0..<chirpStarts.count {
            let tPlayNow = chirpWriteNowHost[k]
            let tPlayStamp = chirpStampHost[k]
            if tPlayNow == 0 || chunkStarts.isEmpty { continue }

            // Find sample index closest to tPlayNow
            let dtStartMs = hostToMs(Int64(tPlayNow) - Int64(chunkNows[0]))
            let estStart = Int((dtStartMs / 1000.0) * sampleRate)
            let searchLo = max(0, estStart - 2400) // -50ms safety
            let searchHi = min(samples.count - chirpLen - 1, estStart + 14400) // +300ms
            if searchHi <= searchLo { continue }

            var bestIdx = searchLo
            var bestVal: Double = -1.0
            var sumSq: Double = 0.0
            var count = 0

            for lag in searchLo..<searchHi {
                var acc: Double = 0.0
                for j in 0..<chirpLen {
                    acc += Double(samples[lag + j]) * Double(chirp[j])
                }
                let mag = abs(acc)
                sumSq += acc * acc
                count += 1
                if mag > bestVal {
                    bestVal = mag
                    bestIdx = lag
                }
            }
            let rms = sqrt(sumSq / Double(max(1, count)))
            let snr = rms > 0 ? (bestVal / rms) : 0
            let tRecNow = sampleIndexToHost(bestIdx, stamps: chunkNows)
            let tRecStamp = sampleIndexToHost(bestIdx, stamps: chunkStamps)

            let cbMs = hostToMs(Int64(tRecNow) - Int64(tPlayNow))
            let stampMs = hostToMs(Int64(tRecStamp) - Int64(tPlayStamp))
            print(String(format: "Chirp %d: app_to_mic_cb=%.2f ms | hostStamp_delta=%.2f ms | SNR=%.1fx", k + 1, cbMs, stampMs, snr))
            cbLatencies.append(cbMs)
            hwLatencies.append(stampMs)
            snrs.append(snr)
        }

        if cbLatencies.count == 3 {
            let sortedCb = cbLatencies.sorted()
            let sortedHw = hwLatencies.sorted()
            let inHwMs = Double(inInfo.2 + inInfo.3 + inInfo.4) / inInfo.1 * 1000.0
            let outHwMs = Double(outInfo.2 + outInfo.3 + outInfo.4) / outInfo.1 * 1000.0
            let outBufMs = Double(outInfo.5) / outInfo.1 * 1000.0
            let inBufMs = Double(inInfo.5) / inInfo.1 * 1000.0
            let medCb = sortedCb[1]
            let medHw = sortedHw[1]
            let spread = sortedHw[2] - sortedHw[0]
            print(String(format: "MEDIAN_CB_ROUNDTRIP_MS=%.2f", medCb))
            print(String(format: "MEDIAN_WIRE_DELTA_MS=%.2f", medHw))
            print(String(format: "SPREAD_MS=%.2f", spread))
            print(String(format: "EST_PURE_OPTICAL_PLUS_BEAM_DSP_MS=%.2f (wire_delta - inHw %.2fms - outHw %.2fms - ~1.8ms room_air)",
                         medHw - inHwMs - outHwMs - 1.8, inHwMs, outHwMs))
            print(String(format: "EST_APP_TO_BEAM_SPEAKER_MS=%.2f (512f app buf %.2fms + outHw %.2fms + pure_beam_dsp)",
                         outBufMs + outHwMs + max(0, medHw - inHwMs - outHwMs - 1.8), outBufMs, outHwMs))
            print(String(format: "NOTE_IN_BUF_MS=%.2f", inBufMs))
        }
        return 0
    }
}

exit(AcousticMeasurer().run())
