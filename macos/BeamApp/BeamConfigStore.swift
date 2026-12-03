import Darwin
import Foundation

/// Reader/writer for the shared ~/.config/sonos-beam/config.json.
///
/// Rules (the same in BeamWin's BeamConfig.cs and the two Python scripts):
///  - A missing or empty file means defaults; the first save creates it.
///  - A file that cannot be parsed or read is never overwritten. The last good in-memory config
///    keeps being used (or, when there is none, defaults with the agent API switched off), a copy
///    of the bad file is kept as config.json.corrupt-<timestamp>, and saves are refused until the
///    file is fixed or deleted.
///  - Writes are atomic (temp file + rename) and serialized: an in-process lock plus an advisory
///    flock() on config.json.lock shared with the Python scripts.
///  - The file holds tokens and keys: it is written mode 0600 and a new directory is made 0700.
///  - Keys this app does not know are carried through untouched.
///
/// Foundation only, so it compiles on its own for the config tests (macos/tests/config-tool).
enum BeamConfigStore {
    enum State: String {
        case ok, missing, corrupt, unreadable
    }

    /// Environment variable that overrides the config file location (tests, portable setups).
    static let pathEnvVar = "SONOS_BEAM_CONFIG"

    static let path: String = {
        let raw = ProcessInfo.processInfo.environment[pathEnvVar] ?? ""
        let override = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        if !override.isEmpty {
            let expanded = NSString(string: override).expandingTildeInPath
            return URL(fileURLWithPath: expanded).standardizedFileURL.path
        }
        return NSString(string: "~/.config/sonos-beam/config.json").expandingTildeInPath
    }()

    /// A path value from config.json (e.g. pixel_bridge_config_path) with a leading "~" expanded;
    /// "" when the value is missing, not a string or blank. Same rule as BeamConfig.ExpandUserPath.
    static func expandUserPath(_ value: Any?) -> String {
        let v = ((value as? String) ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        return v.isEmpty ? "" : NSString(string: v).expandingTildeInPath
    }

    /// Called (on the thread that noticed) whenever `problem` changes; nil means the file is fine again.
    static var onProblemChanged: ((String?) -> Void)?

    private static let lock = NSRecursiveLock()
    private static let maxCorruptBackups = 10
    private static var currentState: State = .missing
    private static var currentProblem: String?
    private static var lastGood: Data?
    private static var lastBad: Data?
    private static var fileLockDepth = 0

    /// What the most recent read found.
    static var state: State {
        lock.lock(); defer { lock.unlock() }
        return currentState
    }

    /// Why config.json is not being used or saved, or nil when it is fine.
    static var problem: String? {
        lock.lock(); defer { lock.unlock() }
        return currentProblem
    }

    static func load() -> [String: Any] {
        lock.lock(); defer { lock.unlock() }
        return readLocked()
    }

    /// Load, mutate, save as one step. Returns false and leaves the file untouched while it is
    /// corrupt or unreadable; `mutate` is not called in that case.
    @discardableResult
    static func update(_ mutate: (inout [String: Any]) -> Void) -> Bool {
        lock.lock(); defer { lock.unlock() }
        let token = acquireFileLock()
        defer { releaseFileLock(token) }
        var cfg = readLocked()
        guard currentState == .ok || currentState == .missing else { return false }
        mutate(&cfg)
        return writeLocked(cfg)
    }

    // MARK: Reading

    private static func readLocked() -> [String: Any] {
        var read = readRaw()
        if let failure = read.failure {
            setState(.unreadable, "Could not read \(path) (\(failure)). Settings are not being saved.")
            return fallback()
        }

        var parsed = parseIfPresent(read.raw)
        if parsed.config == nil, let first = read.raw, lastBad != first {
            // Writers that are not atomic (older builds, editors) can be caught mid-write:
            // look once more before deciding the file is empty or broken.
            usleep(120_000)
            read = readRaw()
            if let failure = read.failure {
                setState(.unreadable, "Could not read \(path) (\(failure)). Settings are not being saved.")
                return fallback()
            }
            parsed = parseIfPresent(read.raw)
        }

        guard let raw = read.raw, !(parsed.config == nil && isBlank(raw)) else {
            // No file, or an empty one: nothing to lose, defaults apply.
            lastGood = nil
            lastBad = read.raw
            setState(.missing, nil)
            return [:]
        }

        guard let cfg = parsed.config else {
            if lastBad != raw {
                lastBad = raw
                let backup = backupCorruptFile()
                var message = "\(path) is not valid config JSON (\(parsed.error)). Settings are not being saved "
                    + "and the agent API stays off until the file is fixed (or deleted to start over)."
                if let backup = backup {
                    message += " A copy was kept as \((backup as NSString).lastPathComponent)."
                }
                setState(.corrupt, message)
            }
            return fallback()
        }

        lastBad = nil
        lastGood = raw
        setState(.ok, nil)
        return cfg
    }

    /// File contents (nil when the file does not exist), or why it could not be read.
    private static func readRaw() -> (raw: Data?, failure: String?) {
        let fm = FileManager.default
        let url = URL(fileURLWithPath: path)
        var lastError = "unknown error"
        for attempt in 0..<4 {
            if !fm.fileExists(atPath: path) { return (nil, nil) }
            do {
                return (try Data(contentsOf: url), nil)
            } catch {
                let ns = error as NSError
                lastError = "\(ns.domain) \(ns.code)"
            }
            if attempt < 3 { usleep(30_000) }
        }
        return fm.fileExists(atPath: path) ? (nil, lastError) : (nil, nil)
    }

    private static func isBlank(_ data: Data) -> Bool {
        return data.allSatisfy { $0 == 0x20 || $0 == 0x09 || $0 == 0x0A || $0 == 0x0D }
    }

    private static func parseIfPresent(_ raw: Data?) -> (config: [String: Any]?, error: String) {
        guard let raw = raw, !isBlank(raw) else { return (nil, "") }
        return parse(raw)
    }

    /// The error text says where parsing failed; it never repeats the file.
    private static func parse(_ data: Data) -> (config: [String: Any]?, error: String) {
        do {
            let obj = try JSONSerialization.jsonObject(with: data, options: [])
            if let dict = obj as? [String: Any] { return (dict, "") }
            return (nil, "the top-level value must be a JSON object")
        } catch {
            let detail = (error as NSError).userInfo[NSDebugDescriptionErrorKey] as? String
            return (nil, detail ?? "invalid JSON")
        }
    }

    /// Config to run on while the file is corrupt or unreadable.
    private static func fallback() -> [String: Any] {
        if let good = lastGood, let cfg = parse(good).config { return cfg }
        // Nothing trustworthy to go on: do not fail open on the agent kill switch.
        return ["agent_mcp_enabled": false]
    }

    /// Copies the unparseable file next to itself, named after its modification time so the same
    /// bad file is copied once. The original stays in place for the user to fix.
    private static func backupCorruptFile() -> String? {
        let fm = FileManager.default
        guard let attrs = try? fm.attributesOfItem(atPath: path),
              let modified = attrs[.modificationDate] as? Date else { return nil }
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.dateFormat = "yyyyMMdd-HHmmss"
        let backup = path + ".corrupt-" + formatter.string(from: modified)
        if fm.fileExists(atPath: backup) { return backup }
        let dir = (path as NSString).deletingLastPathComponent
        let prefix = (path as NSString).lastPathComponent + ".corrupt-"
        let existing = ((try? fm.contentsOfDirectory(atPath: dir)) ?? []).filter { $0.hasPrefix(prefix) }
        if existing.count >= maxCorruptBackups { return nil }
        do {
            try fm.copyItem(atPath: path, toPath: backup)
            _ = chmod(backup, 0o600)  // a copy of a file that may hold tokens
            return backup
        } catch {
            return nil
        }
    }

    // MARK: Writing

    private static func writeLocked(_ cfg: [String: Any]) -> Bool {
        guard JSONSerialization.isValidJSONObject(cfg),
              var data = try? JSONSerialization.data(withJSONObject: cfg, options: [.prettyPrinted, .sortedKeys]) else {
            NSLog("BeamConfigStore: config is not JSON-serializable; not saved")
            return false
        }
        data.append(0x0A)
        do {
            try createConfigDirectory()
            try writeOwnerOnlyAtomically(data, to: path)
        } catch {
            let ns = error as NSError
            NSLog("BeamConfigStore: could not write %@ (%@ %ld)", path, ns.domain, ns.code)
            return false
        }
        lastGood = data
        lastBad = nil
        setState(.ok, nil)
        return true
    }

    /// The config directory, created owner-only (0700) when it does not exist yet.
    private static func createConfigDirectory() throws {
        let dir = (path as NSString).deletingLastPathComponent
        try FileManager.default.createDirectory(atPath: dir, withIntermediateDirectories: true,
                                                attributes: [.posixPermissions: 0o700])
    }

    /// Writes `data` to a temporary file created with mode 0600 (mkstemp) in the same directory,
    /// fsyncs it, then renames it over `target`. The config holds tokens and keys, so the result is
    /// owner-only whatever mode an older file had, and it is never world-readable, not even briefly.
    private static func writeOwnerOnlyAtomically(_ data: Data, to target: String) throws {
        var template = Array((target + ".tmp-XXXXXX").utf8CString)
        let fd = template.withUnsafeMutableBufferPointer { buf -> Int32 in mkstemp(buf.baseAddress!) }
        guard fd >= 0 else { throw NSError(domain: NSPOSIXErrorDomain, code: Int(errno), userInfo: nil) }
        let tmpPath = template.withUnsafeBufferPointer { String(cString: $0.baseAddress!) }
        var failure: Int32 = 0
        let wroteAll = data.withUnsafeBytes { (raw: UnsafeRawBufferPointer) -> Bool in
            guard let base = raw.baseAddress else { return true }
            var offset = 0
            while offset < raw.count {
                let n = write(fd, base + offset, raw.count - offset)
                if n < 0 && errno == EINTR { continue }
                if n <= 0 { failure = errno; return false }
                offset += n
            }
            return true
        }
        if wroteAll {
            _ = fchmod(fd, 0o600)
            if fsync(fd) != 0 { failure = errno }
        }
        close(fd)
        guard wroteAll, failure == 0, rename(tmpPath, target) == 0 else {
            let code = failure != 0 ? failure : errno
            unlink(tmpPath)
            throw NSError(domain: NSPOSIXErrorDomain, code: Int(code), userInfo: nil)
        }
    }

    private static func setState(_ state: State, _ problem: String?) {
        currentState = state
        guard problem != currentProblem else { return }
        currentProblem = problem
        if let problem = problem { NSLog("BeamConfigStore: %@", problem) }
        onProblemChanged?(problem)
    }

    // MARK: Cross-process writer lock

    private struct FileLockToken {
        let fd: Int32
        let counted: Bool
    }

    /// Advisory flock() on config.json.lock, the same lock the Python scripts take. The kernel
    /// drops it when the process ends. If it cannot be taken within 2 s the write still goes
    /// ahead (the rename stays atomic); only the read-modify-write window is then unprotected.
    private static func acquireFileLock() -> FileLockToken {
        if fileLockDepth > 0 {
            fileLockDepth += 1
            return FileLockToken(fd: -1, counted: true)
        }
        try? createConfigDirectory()
        let fd = open(path + ".lock", O_RDWR | O_CREAT, 0o600)
        guard fd >= 0 else { return FileLockToken(fd: -1, counted: false) }
        for _ in 0..<80 {
            if flock(fd, LOCK_EX | LOCK_NB) == 0 {
                fileLockDepth = 1
                return FileLockToken(fd: fd, counted: true)
            }
            usleep(25_000)
        }
        close(fd)
        return FileLockToken(fd: -1, counted: false)
    }

    private static func releaseFileLock(_ token: FileLockToken) {
        if token.counted { fileLockDepth -= 1 }
        guard token.fd >= 0 else { return }
        _ = flock(token.fd, LOCK_UN)
        close(token.fd)
    }
}
