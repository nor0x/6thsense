import FileProvider

/// Lists a folder (or the working set: everything) and reports changes since an anchor by diffing snapshots.
final class FileProviderEnumerator: NSObject, NSFileProviderEnumerator {
    private let container: NSFileProviderItemIdentifier
    private let provider: FileProviderExtension

    init(container: NSFileProviderItemIdentifier, provider: FileProviderExtension) {
        self.container = container
        self.provider = provider
    }

    func invalidate() {}

    private func inScope(_ item: FileProviderItem) -> Bool {
        container == .workingSet || item.parentItemIdentifier == container
    }

    func enumerateItems(for observer: NSFileProviderEnumerationObserver, startingAt page: NSFileProviderPage) {
        Task {
            do {
                let tree = try await provider.presentedTree()
                observer.didEnumerate(tree.items.values.filter(inScope).map { $0 as NSFileProviderItem })
                observer.finishEnumerating(upTo: nil)
            } catch {
                observer.finishEnumeratingWithError(FileProviderExtension.providerError(error))
            }
        }
    }

    func enumerateChanges(for observer: NSFileProviderChangeObserver, from anchor: NSFileProviderSyncAnchor) {
        Task {
            do {
                let tree = try await provider.presentedTree()
                guard let before = PresentedTree.load(anchor: anchor) else {
                    observer.finishEnumeratingWithError(NSFileProviderError(.syncAnchorExpired))
                    return
                }
                let updated = tree.items.values.filter { item in
                    guard let old = before[item.identifier] else { return true }
                    return old.parent != item.parent || old.name != item.name || old.contentHash != item.contentHash || old.state != item.state
                }
                let deleted = before.keys.filter { tree.items[$0] == nil }.map(FileProviderItem.fileProviderIdentifier)
                if !updated.isEmpty { observer.didUpdate(updated.map { $0 as NSFileProviderItem }) }
                if !deleted.isEmpty { observer.didDeleteItems(withIdentifiers: deleted) }
                observer.finishEnumeratingChanges(upTo: tree.anchor, moreComing: false)
            } catch {
                observer.finishEnumeratingWithError(FileProviderExtension.providerError(error))
            }
        }
    }

    func currentSyncAnchor(completionHandler: @escaping (NSFileProviderSyncAnchor?) -> Void) {
        Task { completionHandler(try? await provider.presentedTree().anchor) }
    }
}
