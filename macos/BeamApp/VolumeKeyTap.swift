import AppKit
import ApplicationServices
import CoreGraphics

/// Global media volume keys (Volume Up / Down / Mute, rotary knobs that send them), the macOS twin of
/// Windows `VolumeKeyHook.cs`. An active `CGEventTap` on NX_SYSDEFINED events consumes the keys only while
/// `shouldIntercept` says the Sonos Beam is the active destination; otherwise they pass through to macOS.
/// Needs Accessibility permission (System Settings > Privacy & Security > Accessibility).
@MainActor
final class VolumeKeyTap {
    // NX_SYSDEFINED and its aux-control-button subtype (IOKit/hidsystem/IOLLEvent.h, ev_keymap.h).
    fileprivate static let systemDefinedType: UInt32 = 14
    private static let auxControlButtonSubtype: Int16 = 8
    private static let keySoundUp = 0    // NX_KEYTYPE_SOUND_UP
    private static let keySoundDown = 1  // NX_KEYTYPE_SOUND_DOWN
    private static let keyMute = 7       // NX_KEYTYPE_MUTE

    var shouldIntercept: @MainActor () -> Bool = { false }
    var onVolumeStep: @MainActor (Int) -> Void = { _ in }
    var onToggleMute: @MainActor () -> Void = { }

    private var tap: CFMachPort?
    private var runLoopSource: CFRunLoopSource?

    var isInstalled: Bool { tap != nil }

    /// True when Beam.app may install the tap. With `prompt` macOS shows its Accessibility request once.
    nonisolated static func hasAccessibilityPermission(prompt: Bool) -> Bool {
        let opts = ["AXTrustedCheckOptionPrompt": prompt] as CFDictionary
        return AXIsProcessTrustedWithOptions(opts)
    }

    /// Installs the tap on the main run loop. Returns false when macOS refuses it (no Accessibility permission).
    @discardableResult
    func install() -> Bool {
        if tap != nil { return true }
        let mask = CGEventMask(1) << CGEventMask(Self.systemDefinedType)
        let refcon = Unmanaged.passUnretained(self).toOpaque()
        guard let port = CGEvent.tapCreate(tap: .cgSessionEventTap,
                                           place: .headInsertEventTap,
                                           options: .defaultTap,
                                           eventsOfInterest: mask,
                                           callback: volumeKeyTapCallback,
                                           userInfo: refcon) else {
            return false
        }
        guard let src = CFMachPortCreateRunLoopSource(kCFAllocatorDefault, port, 0) else {
            CFMachPortInvalidate(port)
            return false
        }
        CFRunLoopAddSource(CFRunLoopGetMain(), src, .commonModes)
        CGEvent.tapEnable(tap: port, enable: true)
        tap = port
        runLoopSource = src
        return true
    }

    func uninstall() {
        guard let port = tap else { return }
        CGEvent.tapEnable(tap: port, enable: false)
        if let src = runLoopSource {
            CFRunLoopRemoveSource(CFRunLoopGetMain(), src, .commonModes)
        }
        CFMachPortInvalidate(port)
        tap = nil
        runLoopSource = nil
    }

    /// Returns true when the event is consumed (not passed on to macOS).
    fileprivate func handle(type: CGEventType, event: CGEvent) -> Bool {
        if type == .tapDisabledByTimeout || type == .tapDisabledByUserInput {
            // macOS switches a slow or interrupted tap off; switch it straight back on.
            if let port = tap { CGEvent.tapEnable(tap: port, enable: true) }
            return false
        }
        guard type.rawValue == Self.systemDefinedType,
              let ns = NSEvent(cgEvent: event),
              ns.subtype.rawValue == Self.auxControlButtonSubtype else { return false }
        let data1 = ns.data1
        let keyCode = (data1 & 0xFFFF_0000) >> 16
        let keyFlags = data1 & 0x0000_FFFF
        let isDown = ((keyFlags & 0xFF00) >> 8) == 0x0A
        let isRepeat = (keyFlags & 0x1) != 0
        guard keyCode == Self.keySoundUp || keyCode == Self.keySoundDown || keyCode == Self.keyMute else { return false }
        guard shouldIntercept() else { return false }
        if isDown {
            if keyCode == Self.keyMute {
                if !isRepeat { onToggleMute() }
            } else {
                // 1% step like the Windows hook; Option+Shift for 5%.
                let fast = event.flags.contains(.maskAlternate) && event.flags.contains(.maskShift)
                let step = fast ? 5 : 1
                onVolumeStep(keyCode == Self.keySoundUp ? step : -step)
            }
        }
        // Key-up is consumed as well, so macOS never shows its "volume can't be changed" symbol.
        return true
    }
}

/// C callback for `CGEvent.tapCreate`. The tap's run-loop source lives on the main run loop, so this runs
/// on the main thread.
private func volumeKeyTapCallback(proxy: CGEventTapProxy, type: CGEventType, event: CGEvent,
                                  refcon: UnsafeMutableRawPointer?) -> Unmanaged<CGEvent>? {
    guard let refcon = refcon else { return Unmanaged.passUnretained(event) }
    let consumed: Bool = MainActor.assumeIsolated {
        Unmanaged<VolumeKeyTap>.fromOpaque(refcon).takeUnretainedValue().handle(type: type, event: event)
    }
    return consumed ? nil : Unmanaged.passUnretained(event)
}
