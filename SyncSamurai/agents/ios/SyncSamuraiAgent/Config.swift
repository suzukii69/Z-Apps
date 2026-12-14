import Foundation
import Security

/// Something on this device to back up: the photo library, or a folder picked in the Files app.
struct Resource: Codable, Identifiable, Equatable {
    var id = UUID()
    var name: String            // folder name on the PC, e.g. "Photos" or "Documents"
    var kind: String            // "photos" or "folder"
    var bookmark: Data?         // security-scoped bookmark for "folder"
    var enabled = true
    var mirrorDeletes = false   // move files deleted here to the PC's Recycle folder
    var extraTargets: [Data]? = nil   // multi-target: bookmarks of further folders (the PC is the first target)
    var maxFill: Double? = nil        // never fill the targets' drives beyond this percent (nil = 85, at most 99.5)

    var fillLimit: Double { min(99.5, max(50, maxFill ?? 85)) }
}

/// Settings live in UserDefaults; the device token lives in the Keychain (this device only, after first unlock,
/// so background backups can use it).
final class Config: ObservableObject {
    static let shared = Config()
    private let d = UserDefaults.standard

    @Published var server: String { didSet { d.set(server, forKey: "server") } }
    @Published var fingerprint: String? { didSet { d.set(fingerprint, forKey: "fingerprint") } }
    @Published var serverName: String { didSet { d.set(serverName, forKey: "serverName") } }
    @Published var deviceId: String { didSet { d.set(deviceId, forKey: "deviceId") } }
    @Published var resources: [Resource] { didSet { d.set(try? JSONEncoder().encode(resources), forKey: "resources") } }
    @Published var everyHours: Int { didSet { d.set(everyHours, forKey: "everyHours") } }
    @Published var wifiOnly: Bool { didSet { d.set(wifiOnly, forKey: "wifiOnly") } }
    @Published var chargingOnly: Bool { didSet { d.set(chargingOnly, forKey: "chargingOnly") } }
    /// The Active Job panel stays on the file being copied.
    @Published var keepInView: Bool { didSet { d.set(keepInView, forKey: "keepInView") } }
    /// "Pause all": nothing starts by itself; "Back up now" still works.
    @Published var paused: Bool { didSet { d.set(paused, forKey: "paused") } }
    @Published var lastRun: Date? { didSet { d.set(lastRun, forKey: "lastRun") } }
    @Published var lastResult: String { didSet { d.set(lastResult, forKey: "lastResult") } }

    private init() {
        server = d.string(forKey: "server") ?? ""
        fingerprint = d.string(forKey: "fingerprint")
        serverName = d.string(forKey: "serverName") ?? ""
        deviceId = d.string(forKey: "deviceId") ?? ""
        resources = (d.data(forKey: "resources")).flatMap { try? JSONDecoder().decode([Resource].self, from: $0) } ?? []
        everyHours = d.object(forKey: "everyHours") as? Int ?? 24
        paused = d.bool(forKey: "paused")
        keepInView = d.object(forKey: "keepInView") as? Bool ?? true
        wifiOnly = d.object(forKey: "wifiOnly") as? Bool ?? true
        chargingOnly = d.object(forKey: "chargingOnly") as? Bool ?? true
        lastRun = d.object(forKey: "lastRun") as? Date
        lastResult = d.string(forKey: "lastResult") ?? ""
    }

    var isPaired: Bool { token != nil && fingerprint != nil && !server.isEmpty }

    var token: String? {
        get { Keychain.read("deviceToken") }
        set { if let newValue { Keychain.write("deviceToken", newValue) } else { Keychain.delete("deviceToken") } }
    }

    func unpair() {
        token = nil
        fingerprint = nil
        deviceId = ""
        serverName = ""
    }
}

enum Keychain {
    private static func query(_ key: String) -> [String: Any] {
        [kSecClass as String: kSecClassGenericPassword,
         kSecAttrService as String: "com.syncsamurai.agent",
         kSecAttrAccount as String: key]
    }

    static func read(_ key: String) -> String? {
        var q = query(key)
        q[kSecReturnData as String] = true
        q[kSecMatchLimit as String] = kSecMatchLimitOne
        var out: AnyObject?
        guard SecItemCopyMatching(q as CFDictionary, &out) == errSecSuccess, let data = out as? Data else { return nil }
        return String(data: data, encoding: .utf8)
    }

    static func write(_ key: String, _ value: String) {
        delete(key)
        var q = query(key)
        q[kSecValueData as String] = Data(value.utf8)
        q[kSecAttrAccessible as String] = kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
        SecItemAdd(q as CFDictionary, nil)
    }

    static func delete(_ key: String) { SecItemDelete(query(key) as CFDictionary) }
}

/// A short log kept in the app's private Application Support folder (shown on the Log screen).
enum AgentLog {
    private static var url: URL {
        FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0].appendingPathComponent("agent.log")
    }

    static func write(_ line: String) {
        let f = DateFormatter()
        f.dateFormat = "MM-dd HH:mm:ss"
        let text = f.string(from: Date()) + " " + line + "\n"
        try? FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        if let h = try? FileHandle(forWritingTo: url) {
            defer { try? h.close() }
            _ = try? h.seekToEnd()
            try? h.write(contentsOf: Data(text.utf8))
        } else {
            try? Data(text.utf8).write(to: url)
        }
        trim()
    }

    static func recent(_ n: Int = 60) -> [String] {
        guard let s = try? String(contentsOf: url, encoding: .utf8) else { return [] }
        return Array(s.split(separator: "\n").suffix(n).map(String.init))
    }

    private static func trim() {
        guard let attrs = try? FileManager.default.attributesOfItem(atPath: url.path),
              let size = attrs[.size] as? Int, size > 512 * 1024 else { return }
        let keep = recent(2000).joined(separator: "\n") + "\n"
        try? Data(keep.utf8).write(to: url)
    }
}
