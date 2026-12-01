import Foundation

// Test seam for macos/BeamApp/BeamConfigStore.swift, driven by tests/test_config_*.py.
// It is compiled together with BeamConfigStore.swift only (no AppKit, no app code):
//
//   swiftc -o config-tool macos/BeamApp/BeamConfigStore.swift macos/tests/config-tool/main.swift
//
// It works on the file named by SONOS_BEAM_CONFIG and refuses to run without it, so it can
// never touch the real ~/.config/sonos-beam/config.json.
//
//   config-tool path
//   config-tool check                 exit 0 ok/missing, 3 corrupt/unreadable
//   config-tool get <key>             prints the value as JSON
//   config-tool set <key> <value>     value is JSON, or plain text for strings; exit 3 = not saved

let arguments = Array(CommandLine.arguments.dropFirst())

func fail(_ message: String, code: Int32) -> Never {
    FileHandle.standardError.write(Data((message + "\n").utf8))
    exit(code)
}

let overridePath = ProcessInfo.processInfo.environment[BeamConfigStore.pathEnvVar] ?? ""
if overridePath.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
    fail("config-tool: set \(BeamConfigStore.pathEnvVar) to a temporary config path", code: 2)
}

func usable() -> Bool {
    let state = BeamConfigStore.state
    return state == .ok || state == .missing
}

switch arguments.first ?? "check" {
case "path":
    print(BeamConfigStore.path)

case "check":
    _ = BeamConfigStore.load()
    print(BeamConfigStore.state.rawValue)
    exit(usable() ? 0 : 3)

case "get":
    guard arguments.count == 2 else { fail("usage: config-tool get <key>", code: 2) }
    let cfg = BeamConfigStore.load()
    let value: Any = cfg[arguments[1]] ?? NSNull()
    if let data = try? JSONSerialization.data(withJSONObject: value, options: [.fragmentsAllowed]),
       let text = String(data: data, encoding: .utf8) {
        print(text)
    }
    exit(usable() ? 0 : 3)

case "set":
    guard arguments.count == 3 else { fail("usage: config-tool set <key> <value>", code: 2) }
    let key = arguments[1]
    let raw = arguments[2]
    let parsed = try? JSONSerialization.jsonObject(with: Data(raw.utf8), options: [.fragmentsAllowed])
    let value: Any = parsed ?? raw
    let saved = BeamConfigStore.update { cfg in cfg[key] = value }
    exit(saved ? 0 : 3)

default:
    fail("usage: config-tool [path|check|get <key>|set <key> <value>]", code: 2)
}
