import Foundation

// MARK: - Output device roles

/// Which output is the USB S/PDIF adapter that feeds the Beam, which are the speakers and which are
/// headphones. A device pinned by CoreAudio UID (device_role_spdif, device_role_speakers,
/// device_role_headphones) always wins; otherwise the name is matched against spdif_device_match /
/// speakers_device_match / headphones_device_match, or the built-in lists in
/// config/device-patterns.json when those keys are empty. Same rules, in the same order, as
/// windows/BeamWin/Services/DeviceRoles.cs and macos/cli/sonos-beam (docs/ARCHITECTURE.md, "Output
/// device roles"). Foundation only, so macos/tests/device-roles-tool compiles it on its own and
/// tests/test_device_roles.py runs it on tests/fixtures/device-roles.json.
struct DeviceRolePolicy {
    static let spdif = "spdif"
    static let speakers = "speakers"
    static let headphones = "headphones"
    static let virtual = "virtual"
    static let handsFree = "hands_free"
    static let other = "other"

    // Copies of config/device-patterns.json (tests/test_device_roles.py keeps them equal).
    static let builtinSpdif = ["spdif", "s/pdif", "optical", "toslink"]
    static let builtinSpeakers = ["speaker", "realtek"]
    static let builtinHeadphones = [
        "headphone", "headset", "earphone", "earbud", "buds", "airpods", "\\biems?\\b", "wh-1000", "wf-1000",
        "bose", "beats", "sennheiser", "jabra", "shokz", "fiio", "qudelix", "schiit", "audeze", "sundara"
    ]
    static let builtinVirtual = [
        "blackhole", "virtual", "steam streaming", "soundflower", "loopback", "cable input", "vb-audio", "voicemeeter", "mirroring"
    ]
    static let builtinHandsFree = ["hands-free", "\\bhfp\\b", "\\bag audio\\b"]

    private static let virtualPatterns = DeviceRolePolicy.compile(nil, DeviceRolePolicy.builtinVirtual)
    private static let handsFreePatterns = DeviceRolePolicy.compile(nil, DeviceRolePolicy.builtinHandsFree)

    private let spdifPatterns: [NSRegularExpression]
    private let speakersPatterns: [NSRegularExpression]
    private let headphonesPatterns: [NSRegularExpression]
    let pinnedSpdif: String
    let pinnedSpeakers: String
    /// Lower-cased UIDs.
    let pinnedHeadphones: Set<String>

    init(config: [String: Any]) {
        spdifPatterns = Self.compile(config["spdif_device_match"] as? [String], Self.builtinSpdif)
        speakersPatterns = Self.compile(config["speakers_device_match"] as? [String], Self.builtinSpeakers)
        headphonesPatterns = Self.compile(config["headphones_device_match"] as? [String], Self.builtinHeadphones)
        pinnedSpdif = ((config["device_role_spdif"] as? String) ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        pinnedSpeakers = ((config["device_role_speakers"] as? String) ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        let hp = (config["device_role_headphones"] as? [String]) ?? []
        pinnedHeadphones = Set(hp.map { $0.trimmingCharacters(in: .whitespacesAndNewlines).lowercased() }.filter { !$0.isEmpty })
    }

    var hasPins: Bool { !pinnedSpdif.isEmpty || !pinnedSpeakers.isEmpty || !pinnedHeadphones.isEmpty }

    /// The role the user pinned this CoreAudio UID to, or nil.
    func pinnedRole(uid: String) -> String? {
        guard !uid.isEmpty else { return nil }
        if uid.caseInsensitiveCompare(pinnedSpdif) == .orderedSame { return Self.spdif }
        if uid.caseInsensitiveCompare(pinnedSpeakers) == .orderedSame { return Self.speakers }
        if pinnedHeadphones.contains(uid.lowercased()) { return Self.headphones }
        return nil
    }

    /// One role per device: spdif, speakers, headphones, virtual, hands_free or other. Pinned UIDs
    /// first; a pinned S/PDIF or speakers device turns name matching off for that role, pinned
    /// headphones add to the name matches.
    func classify(name: String, uid: String) -> String {
        if let pinned = pinnedRole(uid: uid) { return pinned }
        if Self.matches(Self.virtualPatterns, name) { return Self.virtual }
        if Self.matches(Self.handsFreePatterns, name) { return Self.handsFree }
        if pinnedSpdif.isEmpty && Self.matches(spdifPatterns, name) { return Self.spdif }
        if Self.matches(headphonesPatterns, name) { return Self.headphones }
        if pinnedSpeakers.isEmpty && Self.matches(speakersPatterns, name) { return Self.speakers }
        return Self.other
    }

    static func isVirtualName(_ name: String) -> Bool { matches(virtualPatterns, name) }
    static func isHandsFreeName(_ name: String) -> Bool { matches(handsFreePatterns, name) }

    private static func matches(_ patterns: [NSRegularExpression], _ name: String) -> Bool {
        guard !name.isEmpty else { return false }
        let range = NSRange(name.startIndex..<name.endIndex, in: name)
        return patterns.contains { $0.firstMatch(in: name, options: [], range: range) != nil }
    }

    /// Case-insensitive patterns; an empty or missing list means the built-in one. An entry that is
    /// not a valid regular expression is matched as plain text, so a typo never matches everything.
    private static func compile(_ patterns: [String]?, _ builtin: [String]) -> [NSRegularExpression] {
        var list = (patterns ?? []).filter { !$0.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }
        if list.isEmpty { list = builtin }
        return list.compactMap { p in
            if let re = try? NSRegularExpression(pattern: p, options: [.caseInsensitive]) { return re }
            return try? NSRegularExpression(pattern: NSRegularExpression.escapedPattern(for: p), options: [.caseInsensitive])
        }
    }
}

/// The policy in effect, reloaded whenever config.json changes, plus the names of the pinned devices
/// last seen, so checks that only have a device name (the link engine's active output, the short
/// "Beam" label) agree with the pins.
enum DeviceRoles {
    private static let lock = NSLock()
    private static var current = DeviceRolePolicy(config: [:])
    private static var stamp: Date?
    private static var size: Int = -1
    private static var loaded = false
    private static var pinnedNames: [String: String] = [:]

    /// Reads the role keys from `load` when the file at `path` changed since the last look.
    static func policy(configPath: String, load: () -> [String: Any]) -> DeviceRolePolicy {
        let attrs = try? FileManager.default.attributesOfItem(atPath: configPath)
        let mtime = attrs?[.modificationDate] as? Date
        let bytes = (attrs?[.size] as? NSNumber)?.intValue ?? -1
        lock.lock()
        if loaded && mtime == stamp && bytes == size {
            let p = current
            lock.unlock()
            return p
        }
        lock.unlock()
        let next = DeviceRolePolicy(config: load())
        lock.lock()
        current = next
        stamp = mtime
        size = bytes
        loaded = true
        lock.unlock()
        return next
    }

    /// The last policy read (no file check).
    static var cached: DeviceRolePolicy {
        lock.lock(); defer { lock.unlock() }
        return current
    }

    /// Forces a reload at the next `policy` call (after this process changed the role keys).
    static func invalidate() {
        lock.lock(); loaded = false; lock.unlock()
    }

    /// Records which present devices are pinned (lower-cased name -> role), from a device enumeration.
    static func notePinnedNames(_ names: [String: String]) {
        lock.lock(); pinnedNames = names; lock.unlock()
    }

    /// The role of a device known only by name, using the last policy read.
    static func roleOfName(_ name: String) -> String {
        guard !name.isEmpty else { return DeviceRolePolicy.other }
        lock.lock()
        let pinned = pinnedNames[name.lowercased()]
        let p = current
        lock.unlock()
        return pinned ?? p.classify(name: name, uid: "")
    }
}
