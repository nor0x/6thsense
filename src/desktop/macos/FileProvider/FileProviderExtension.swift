import FileProvider

/// The SixthSense folder in Finder. Everything the user puts in is uploaded and filed by the server (it comes back in
/// the folder the server picked); moves, renames, edits and deletes go to the server; server changes arrive through
/// the working-set enumerator, which the menu bar app signals whenever the server reports a change.
final class FileProviderExtension: NSObject, NSFileProviderReplicatedExtension {
    private static let pendingGrace: TimeInterval = 5
    private let domain: NSFileProviderDomain
    private var cached: (tree: PresentedTree, at: Date)?
    private let cacheLock = NSLock()

    required init(domain: NSFileProviderDomain) {
        self.domain = domain
        super.init()
    }

    func invalidate() {}

    // ------------------------------------------------------------------ state

    private func api() throws -> SyncAPI {
        guard let api = Shared.api() else { throw NSFileProviderError(.serverUnreachable) }
        return api
    }

    /// Server tree + local pending folders as Finder should see them; remembered so changes can be diffed later.
    func presentedTree(fresh: Bool = false) async throws -> PresentedTree {
        cacheLock.lock()
        if !fresh, let cached, Date().timeIntervalSince(cached.at) < 1 { cacheLock.unlock(); return cached.tree }
        cacheLock.unlock()

        let api = try api()
        var server = try await api.tree()
        if try await resolvePendingFolders(api: api, server: server) { server = try await api.tree() }
        let tree = PresentedTree.build(server, ProviderState.load())
        tree.save()
        cacheLock.lock()
        cached = (tree, Date())
        cacheLock.unlock()
        return tree
    }

    private func invalidateCache() {
        cacheLock.lock()
        cached = nil
        cacheLock.unlock()
    }

    /// Folders made in Finder wait a moment: if files arrive in them they were dropped as containers and disappear once
    /// emptied; if they stay empty they become real folders on the server. Returns true if the server changed.
    private func resolvePendingFolders(api: SyncAPI, server: SyncTree) async throws -> Bool {
        let state = ProviderState.load()
        var changed = false
        for p in state.pending.values.sorted(by: { $0.created < $1.created }) where Date().timeIntervalSince(p.created) > Self.pendingGrace {
            let hasPendingChildren = state.pending.values.contains { $0.parentIdentifier == p.identifier }
            if p.receivedFiles {
                if state.uploadsInFlight == 0 && !hasPendingChildren { ProviderState.update { $0.pending[p.identifier] = nil } }
                continue
            }
            if state.pending[p.parentIdentifier] != nil { continue } // parent first
            // A skill only holds files: a folder made in one is synced once something is put in it.
            if SyncIds.isInSkill(state.serverId(forIdentifier: p.parentIdentifier)) { continue }
            let item = try await api.createFolder(parentId: state.serverId(forIdentifier: p.parentIdentifier), name: p.name)
            ProviderState.update { s in
                s.pending[p.identifier] = nil
                s.identifiers[item.id] = p.identifier
            }
            changed = true
        }
        return changed
    }

    private func item(_ identifier: String, in tree: PresentedTree) -> FileProviderItem? {
        identifier == SyncIds.root ? .root : tree.items[identifier]
    }

    /// "Trip 2024/receipts/hotel.pdf": where the user dropped a file, as a hint for the server.
    private func hint(parent: String, name: String, tree: PresentedTree) -> String {
        var parts = [name]
        var current = parent
        var seen = Set<String>()
        while current != SyncIds.root, seen.insert(current).inserted, let folder = tree.items[current] {
            parts.insert(folder.name, at: 0)
            current = folder.parent
        }
        return parts.joined(separator: "/")
    }

    static func providerError(_ error: Error) -> Error {
        if let e = error as? SyncAPIError {
            switch e.status {
            case 401, 403: return NSFileProviderError(.notAuthenticated)
            case 404: return NSFileProviderError(.noSuchItem)
            default: return NSError(domain: NSCocoaErrorDomain, code: NSFileWriteUnknownError, userInfo: [NSLocalizedDescriptionKey: e.message])
            }
        }
        if error is URLError { return NSFileProviderError(.serverUnreachable) }
        return error
    }

    private func run(_ progress: Progress = Progress(totalUnitCount: 1), _ body: @escaping () async throws -> Void, onError: @escaping (Error) -> Void) -> Progress {
        Task {
            do { try await body() } catch { onError(Self.providerError(error)) }
            progress.completedUnitCount = progress.totalUnitCount
        }
        return progress
    }

    // ------------------------------------------------------------------ reading

    func item(for identifier: NSFileProviderItemIdentifier, request: NSFileProviderRequest,
              completionHandler: @escaping (NSFileProviderItem?, Error?) -> Void) -> Progress {
        run({
            if identifier == .rootContainer { completionHandler(FileProviderItem.root, nil); return }
            let tree = try await self.presentedTree()
            if let item = self.item(FileProviderItem.raw(identifier), in: tree) { completionHandler(item, nil) }
            else { completionHandler(nil, NSFileProviderError(.noSuchItem)) }
        }, onError: { completionHandler(nil, $0) })
    }

    func enumerator(for containerItemIdentifier: NSFileProviderItemIdentifier, request: NSFileProviderRequest) throws -> NSFileProviderEnumerator {
        FileProviderEnumerator(container: containerItemIdentifier, provider: self)
    }

    func fetchContents(for itemIdentifier: NSFileProviderItemIdentifier, version requestedVersion: NSFileProviderItemVersion?,
                       request: NSFileProviderRequest, completionHandler: @escaping (URL?, NSFileProviderItem?, Error?) -> Void) -> Progress {
        run({
            let raw = FileProviderItem.raw(itemIdentifier)
            let serverId = ProviderState.load().serverId(forIdentifier: raw)
            let url = try await self.api().download(id: serverId)
            let tree = try await self.presentedTree(fresh: true)
            completionHandler(url, self.item(raw, in: tree), nil)
        }, onError: { completionHandler(nil, nil, $0) })
    }

    // ------------------------------------------------------------------ writing

    func createItem(basedOn itemTemplate: NSFileProviderItem, fields: NSFileProviderItemFields, contents url: URL?,
                    options: NSFileProviderCreateItemOptions = [], request: NSFileProviderRequest,
                    completionHandler: @escaping (NSFileProviderItem?, NSFileProviderItemFields, Bool, Error?) -> Void) -> Progress {
        run({
            let parent = FileProviderItem.raw(itemTemplate.parentItemIdentifier)
            let name = itemTemplate.filename
            var tree = try await self.presentedTree()

            // Re-import after a reset: don't upload twice.
            if options.contains(.mayAlreadyExist), let existing = tree.items.values.first(where: { $0.parent == parent && $0.name == name }) {
                completionHandler(existing, [], false, nil)
                return
            }

            if itemTemplate.contentType == .folder {
                let pending = PendingFolder(identifier: "local:" + UUID().uuidString, parentIdentifier: parent, name: name, created: Date(), receivedFiles: false)
                ProviderState.update { $0.pending[pending.identifier] = pending }
                self.invalidateCache()
                tree = try await self.presentedTree(fresh: true)
                completionHandler(tree.items[pending.identifier], [], false, nil)
                return
            }
            if itemTemplate.contentType == .symbolicLink || itemTemplate.contentType == .aliasFile {
                completionHandler(nil, [], false, NSError(domain: NSCocoaErrorDomain, code: NSFeatureUnsupportedError))
                return
            }

            // A file: upload it; the server files it (it comes back in Inbox, then moves to its folder).
            ProviderState.update { s in
                s.uploadsInFlight += 1
                var current: String? = parent
                while let c = current, s.pending[c] != nil { s.pending[c]!.receivedFiles = true; current = s.pending[c]!.parentIdentifier }
            }
            defer { ProviderState.update { $0.uploadsInFlight = max(0, $0.uploadsInFlight - 1) } }

            var file = url
            if file == nil {
                let empty = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
                FileManager.default.createFile(atPath: empty.path, contents: Data())
                file = empty
            }
            let uploaded = try await self.api().upload(file: file!, name: name, hint: self.hint(parent: parent, name: name, tree: tree), clientId: UUID().uuidString)
            self.invalidateCache()
            tree = try await self.presentedTree(fresh: true)
            let state = ProviderState.load()
            completionHandler(tree.items[state.identifier(forServerId: uploaded.id)], [], false, nil)
        }, onError: { completionHandler(nil, [], false, $0) })
    }

    func modifyItem(_ item: NSFileProviderItem, baseVersion version: NSFileProviderItemVersion, changedFields: NSFileProviderItemFields,
                    contents newContents: URL?, options: NSFileProviderModifyItemOptions = [], request: NSFileProviderRequest,
                    completionHandler: @escaping (NSFileProviderItem?, NSFileProviderItemFields, Bool, Error?) -> Void) -> Progress {
        run({
            let raw = FileProviderItem.raw(item.itemIdentifier)
            let newParent = FileProviderItem.raw(item.parentItemIdentifier)
            let movesOrRenames = changedFields.contains(.filename) || changedFields.contains(.parentItemIdentifier)

            // Not on the server yet: just update the local record.
            if ProviderState.load().pending[raw] != nil {
                ProviderState.update { s in
                    s.pending[raw]?.name = item.filename
                    s.pending[raw]?.parentIdentifier = newParent
                }
                self.invalidateCache()
                completionHandler(try await self.presentedTree(fresh: true).items[raw], [], false, nil)
                return
            }

            let api = try self.api()
            var state = ProviderState.load()
            let serverId = state.serverId(forIdentifier: raw)

            if changedFields.contains(.contents), let newContents, !(item.contentType == .folder) {
                _ = try await api.replaceContent(id: serverId, file: newContents, name: item.filename)
            }

            if movesOrRenames {
                // Moving into a folder that is still pending makes it a real folder first.
                if state.pending[newParent] != nil {
                    _ = try await self.resolvePendingNow(newParent, api: api)
                    state = ProviderState.load()
                }
                let before = try await api.tree()
                do {
                    let moved = try await api.patch(id: serverId,
                                                    parentId: changedFields.contains(.parentItemIdentifier) ? state.serverId(forIdentifier: newParent) : nil,
                                                    name: changedFields.contains(.filename) ? item.filename : nil)
                    if moved.id != serverId { try await self.remapRenamedFolder(from: serverId, to: moved, before: before, identifier: raw, api: api) }
                } catch let e as SyncAPIError where e.status == 409 {
                    // Refused (e.g. a topic folder into a user folder): report the server's version so Finder puts it back.
                }
            }

            self.invalidateCache()
            let tree = try await self.presentedTree(fresh: true)
            completionHandler(tree.items[raw], [], false, nil)
        }, onError: { completionHandler(nil, [], false, $0) })
    }

    /// Creates a pending folder (and its pending ancestors) on the server now.
    private func resolvePendingNow(_ identifier: String, api: SyncAPI) async throws -> String {
        let state = ProviderState.load()
        guard let p = state.pending[identifier] else { return state.serverId(forIdentifier: identifier) }
        let parent = try await resolvePendingNow(p.parentIdentifier, api: api)
        let created = try await api.createFolder(parentId: parent, name: p.name)
        ProviderState.update { s in
            s.pending[identifier] = nil
            s.identifiers[created.id] = identifier
        }
        return created.id
    }

    /// User folders are identified by path on the server; after a rename, keep Finder's identifiers for it and its subfolders.
    private func remapRenamedFolder(from oldId: String, to moved: SyncItem, before: SyncTree, identifier: String, api: SyncAPI) async throws {
        let after = try await api.tree()
        let oldPath = before.items.first { $0.id == oldId }?.path ?? ""
        let newPath = moved.path ?? ""
        ProviderState.update { s in
            s.identifiers[oldId] = nil
            s.identifiers[moved.id] = identifier
            for old in before.items where old.isFolder && old.id != oldId {
                guard let path = old.path, path.lowercased().hasPrefix(oldPath.lowercased() + "/") else { continue }
                let target = newPath + path.dropFirst(oldPath.count)
                if let new = after.items.first(where: { $0.isFolder && $0.path?.lowercased() == target.lowercased() }) {
                    let keep = s.identifier(forServerId: old.id)
                    s.identifiers[old.id] = nil
                    s.identifiers[new.id] = keep
                }
            }
        }
    }

    func deleteItem(identifier: NSFileProviderItemIdentifier, baseVersion version: NSFileProviderItemVersion,
                    options: NSFileProviderDeleteItemOptions = [], request: NSFileProviderRequest,
                    completionHandler: @escaping (Error?) -> Void) -> Progress {
        run({
            let raw = FileProviderItem.raw(identifier)
            if ProviderState.load().pending[raw] != nil {
                ProviderState.update { $0.pending[raw] = nil }
            } else {
                let serverId = ProviderState.load().serverId(forIdentifier: raw)
                try await self.api().delete(id: serverId, recursive: true)
                ProviderState.update { $0.identifiers[serverId] = nil }
            }
            self.invalidateCache()
            completionHandler(nil)
        }, onError: { completionHandler($0) })
    }
}
