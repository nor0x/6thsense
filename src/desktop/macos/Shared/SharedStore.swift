import Foundation
import Security

/// State shared by the menu bar app and the File Provider extension through the App Group container:
/// where the server is, the API key (keychain), and the extension's bookkeeping.
enum Shared {
    static let domainIdentifier = "default"
    static let domainDisplayName = "SixthSense"

    static var appGroup: String { Bundle.main.object(forInfoDictionaryKey: "SixthSenseAppGroup") as? String ?? "se.6thsen.desktop" }
    static var keychainGroup: String? { Bundle.main.object(forInfoDictionaryKey: "SixthSenseKeychainGroup") as? String }

    static var defaults: UserDefaults { UserDefaults(suiteName: appGroup) ?? .standard }

    static var container: URL {
        let url = FileManager.default.containerURL(forSecurityApplicationGroupIdentifier: appGroup)
            ?? FileManager.default.temporaryDirectory.appendingPathComponent("SixthSense")
        try? FileManager.default.createDirectory(at: url, withIntermediateDirectories: true)
        return url
    }

    /// Origin of the server the extension talks to (the app writes it: a local port changes on every launch).
    static var serverURL: URL? {
        get { defaults.string(forKey: "serverURL").flatMap(URL.init(string:)) }
        set { defaults.set(newValue?.absoluteString, forKey: "serverURL") }
    }

    static var apiKey: String? {
        get { Keychain.read(account: "api-key") }
        set { if let newValue { Keychain.write(account: "api-key", secret: newValue) } else { Keychain.delete(account: "api-key") } }
    }

    static func api() -> SyncAPI? {
        guard let url = serverURL else { return nil }
        return SyncAPI(baseURL: url, apiKey: apiKey)
    }
}

/// Generic passwords in the keychain group shared by the app and the extension.
enum Keychain {
    private static func query(_ account: String) -> [String: Any] {
        var q: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: "se.6thsen.desktop",
            kSecAttrAccount as String: account,
            kSecUseDataProtectionKeychain as String: true,
        ]
        if let group = Shared.keychainGroup { q[kSecAttrAccessGroup as String] = group }
        return q
    }

    static func read(account: String) -> String? {
        var q = query(account)
        q[kSecReturnData as String] = true
        q[kSecMatchLimit as String] = kSecMatchLimitOne
        var result: CFTypeRef?
        guard SecItemCopyMatching(q as CFDictionary, &result) == errSecSuccess, let data = result as? Data else { return nil }
        return String(data: data, encoding: .utf8)
    }

    static func write(account: String, secret: String) {
        delete(account: account)
        var q = query(account)
        q[kSecValueData as String] = Data(secret.utf8)
        q[kSecAttrAccessible as String] = kSecAttrAccessibleAfterFirstUnlock
        SecItemAdd(q as CFDictionary, nil)
    }

    static func delete(account: String) {
        SecItemDelete(query(account) as CFDictionary)
    }
}

/// A folder created in Finder that the server doesn't know yet. Dropped folders are only containers: their files are
/// filed by the server and the folder goes away once emptied; a folder that stays empty becomes a real folder.
struct PendingFolder: Codable {
    var identifier: String
    var parentIdentifier: String
    var name: String
    var created: Date
    var receivedFiles: Bool
}

/// The extension's persistent bookkeeping (JSON in the App Group container).
struct ProviderState: Codable {
    /// Server id → File Provider identifier, where they differ: user folders are identified by path on the server,
    /// so renaming one gives it a new server id while Finder must keep seeing the same item.
    var identifiers: [String: String] = [:]
    var pending: [String: PendingFolder] = [:]
    var uploadsInFlight: Int = 0

    private static var url: URL { Shared.container.appendingPathComponent("provider-state.json") }
    private static let lock = NSLock()

    static func load() -> ProviderState {
        guard let data = try? Data(contentsOf: url), let state = try? JSONDecoder().decode(ProviderState.self, from: data) else { return ProviderState() }
        return state
    }

    /// Read-modify-write under a lock (the extension handles requests concurrently).
    @discardableResult
    static func update<T>(_ change: (inout ProviderState) -> T) -> T {
        lock.lock()
        defer { lock.unlock() }
        var state = load()
        let result = change(&state)
        if let data = try? JSONEncoder().encode(state) { try? data.write(to: url, options: .atomic) }
        return result
    }

    func identifier(forServerId id: String) -> String { identifiers[id] ?? id }

    func serverId(forIdentifier identifier: String) -> String {
        identifiers.first(where: { $0.value == identifier })?.key ?? identifier
    }
}
