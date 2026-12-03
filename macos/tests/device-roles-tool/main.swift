import Foundation

// Test driver for macos/BeamApp/DeviceRoles.swift. Reads
//   {"config": {...}, "devices": [{"id": "...", "name": "..."}]}
// on stdin and prints [{"id": "...", "role": "..."}] (the same contract as BeamWin.exe --devices
// classify), so tests/test_device_roles.py can run the shared fixtures through the Swift rules.
// Compiled together with DeviceRoles.swift only and run on CI:
//
//   swiftc -o device-roles-tool macos/BeamApp/DeviceRoles.swift macos/tests/device-roles-tool/main.swift
//   BEAM_SWIFT_DEVICE_ROLES_TOOL=./device-roles-tool python3 -m unittest discover -s tests -p test_device_roles.py

let input = FileHandle.standardInput.readDataToEndOfFile()
guard let root = (try? JSONSerialization.jsonObject(with: input)) as? [String: Any] else {
    FileHandle.standardError.write(Data("device-roles-tool: invalid JSON on stdin\n".utf8))
    exit(2)
}
let policy = DeviceRolePolicy(config: (root["config"] as? [String: Any]) ?? [:])
var result: [[String: String]] = []
for case let device as [String: Any] in (root["devices"] as? [Any]) ?? [] {
    let id = (device["id"] as? String) ?? ""
    let name = (device["name"] as? String) ?? ""
    result.append(["id": id, "role": policy.classify(name: name, uid: id)])
}
let out = try! JSONSerialization.data(withJSONObject: result, options: [.prettyPrinted, .sortedKeys])
FileHandle.standardOutput.write(out)
FileHandle.standardOutput.write(Data("\n".utf8))
