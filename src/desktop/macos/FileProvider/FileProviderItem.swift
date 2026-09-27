import CryptoKit
import FileProvider
import UniformTypeIdentifiers

/// What Finder sees for one item. Built from a server `SyncItem` (with ids mapped through `ProviderState`)
/// or from a `PendingFolder` that only exists locally for now.
final class FileProviderItem: NSObject, NSFileProviderItem, Codable {
    let identifier: String
    let parent: String
    let name: String
    let isFolder: Bool
    let size: Int64
    let contentHash: String
    let modified: Date
    let state: String

    init(identifier: String, parent: String, name: String, isFolder: Bool, size: Int64, contentHash: String, modified: Date, state: String) {
        self.identifier = identifier
        self.parent = parent
        self.name = name
        self.isFolder = isFolder
        self.size = size
        self.contentHash = contentHash
        self.modified = modified
        self.state = state
    }

    static let root = FileProviderItem(identifier: NSFileProviderItemIdentifier.rootContainer.rawValue, parent: NSFileProviderItemIdentifier.rootContainer.rawValue,
                                       name: Shared.domainDisplayName, isFolder: true, size: 0, contentHash: "", modified: Date(timeIntervalSince1970: 0), state: "ready")

    static func fileProviderIdentifier(_ raw: String) -> NSFileProviderItemIdentifier {
        raw == SyncIds.root ? .rootContainer : NSFileProviderItemIdentifier(raw)
    }

    static func raw(_ identifier: NSFileProviderItemIdentifier) -> String {
        identifier == .rootContainer ? SyncIds.root : identifier.rawValue
    }

    var itemIdentifier: NSFileProviderItemIdentifier { Self.fileProviderIdentifier(identifier) }
    var parentItemIdentifier: NSFileProviderItemIdentifier { Self.fileProviderIdentifier(parent) }
    var filename: String { name }
    var contentType: UTType { isFolder ? .folder : (UTType(filenameExtension: (name as NSString).pathExtension) ?? .data) }
    var documentSize: NSNumber? { isFolder ? nil : NSNumber(value: size) }
    var contentModificationDate: Date? { modified }
    var creationDate: Date? { modified }

    var capabilities: NSFileProviderItemCapabilities {
        var c: NSFileProviderItemCapabilities = [.allowsReading, .allowsRenaming, .allowsReparenting, .allowsDeleting]
        if isFolder { c.insert([.allowsContentEnumerating, .allowsAddingSubItems]) } else { c.insert(.allowsWriting) }
        // Inbox / Unsorted are managed by SixthSense.
        if identifier == SyncIds.inbox || identifier == SyncIds.unsorted { c.remove([.allowsRenaming, .allowsReparenting, .allowsDeleting, .allowsAddingSubItems]) }
        return c
    }

    var itemVersion: NSFileProviderItemVersion {
        NSFileProviderItemVersion(contentVersion: Data(contentHash.utf8), metadataVersion: Data("\(parent)/\(name)/\(state)".utf8))
    }

    /// Items still being analyzed show as syncing in Finder.
    var isUploaded: Bool { state != "processing" }
    var isUploading: Bool { state == "processing" }
}

/// The folder as Finder should see it: the server tree plus pending local folders, ids mapped.
struct PresentedTree {
    var version: String
    var items: [String: FileProviderItem]

    /// Anchor: changes whenever anything presented changes (server tree or local pending folders).
    var anchor: NSFileProviderSyncAnchor { NSFileProviderSyncAnchor(Data(version.utf8)) }

    static func build(_ tree: SyncTree, _ state: ProviderState) -> PresentedTree {
        var items: [String: FileProviderItem] = [:]
        for i in tree.items where i.id != SyncIds.root {
            let id = state.identifier(forServerId: i.id)
            let parent = i.parentId.map { state.identifier(forServerId: $0) } ?? SyncIds.root
            items[id] = FileProviderItem(identifier: id, parent: parent, name: i.name, isFolder: i.isFolder, size: i.size,
                                         contentHash: i.contentHash ?? "", modified: i.modifiedUtc, state: i.state)
        }
        for p in state.pending.values {
            items[p.identifier] = FileProviderItem(identifier: p.identifier, parent: p.parentIdentifier, name: p.name, isFolder: true,
                                                   size: 0, contentHash: "", modified: p.created, state: "processing")
        }
        let local = state.pending.keys.sorted().joined(separator: ",") + "|" + state.identifiers.map { "\($0.key)=\($0.value)" }.sorted().joined(separator: ",")
        return PresentedTree(version: tree.version + "-" + String(stableHash(local).prefix(12)), items: items)
    }

    // Snapshots of what was last reported, keyed by anchor, so changes can be computed as a diff.
    private static var dir: URL {
        let d = Shared.container.appendingPathComponent("snapshots", isDirectory: true)
        try? FileManager.default.createDirectory(at: d, withIntermediateDirectories: true)
        return d
    }

    private static func file(for version: String) -> URL {
        dir.appendingPathComponent(String(stableHash(version).prefix(24)) + ".json")
    }

    func save() {
        guard let data = try? JSONEncoder().encode(items) else { return }
        try? data.write(to: Self.file(for: version), options: .atomic)
        // Keep the 20 most recent snapshots.
        let files = (try? FileManager.default.contentsOfDirectory(at: Self.dir, includingPropertiesForKeys: [.contentModificationDateKey])) ?? []
        let sorted = files.sorted { (a, b) in
            let da = (try? a.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate) ?? .distantPast
            let db = (try? b.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate) ?? .distantPast
            return da > db
        }
        for old in sorted.dropFirst(20) { try? FileManager.default.removeItem(at: old) }
    }

    static func load(anchor: NSFileProviderSyncAnchor) -> [String: FileProviderItem]? {
        let version = String(decoding: anchor.rawValue, as: UTF8.self)
        guard let data = try? Data(contentsOf: file(for: version)) else { return nil }
        return try? JSONDecoder().decode([String: FileProviderItem].self, from: data)
    }
}

/// Hex SHA-256 (Swift's `hashValue` is randomized per process, so it can't name anything persisted).
func stableHash(_ s: String) -> String {
    SHA256.hash(data: Data(s.utf8)).map { String(format: "%02x", $0) }.joined()
}
