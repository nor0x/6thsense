import AppKit
import FileProvider
import Foundation

enum BackendMode: String, CaseIterable, Identifiable {
    case local, remote
    var id: String { rawValue }
}

/// Runs the backend (bundled `sixthsense serve` or a remote server), registers the File Provider domain
/// (Finder sidebar → Locations → SixthSense) and tells the extension when the server changed.
@MainActor
final class AppModel: ObservableObject {
    @Published var status = "Starting…"
    @Published var paused = UserDefaults.standard.bool(forKey: "paused")
    @Published var mode = BackendMode(rawValue: UserDefaults.standard.string(forKey: "mode") ?? "") ?? .local
    @Published var knowledgeFile = UserDefaults.standard.string(forKey: "knowledgeFile")
        ?? FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Library/Application Support/SixthSense/knowledge.db").path
    @Published var serverURL = UserDefaults.standard.string(forKey: "serverURL") ?? "https://6thsen.se"
    @Published var signedIn = Shared.apiKey != nil

    private let domain = NSFileProviderDomain(identifier: NSFileProviderDomainIdentifier(Shared.domainIdentifier), displayName: Shared.domainDisplayName)
    private var server: LocalServer?
    private var pollTask: Task<Void, Never>?

    init() {
        Task { await start() }
    }

    var manager: NSFileProviderManager? { NSFileProviderManager(for: domain) }

    func save() {
        let d = UserDefaults.standard
        d.set(mode.rawValue, forKey: "mode")
        d.set(knowledgeFile, forKey: "knowledgeFile")
        d.set(serverURL, forKey: "serverURL")
        d.set(paused, forKey: "paused")
    }

    func restart() async {
        save()
        pollTask?.cancel()
        server?.stop()
        server = nil
        await start()
    }

    func start() async {
        do {
            switch mode {
            case .local:
                status = "Starting local server…"
                let s = try LocalServer(knowledgeFile: knowledgeFile)
                try await s.start()
                server = s
                Shared.serverURL = s.baseURL
                Shared.apiKey = nil
            case .remote:
                guard let url = URL(string: serverURL), Shared.apiKey != nil else { status = "Not signed in"; return }
                Shared.serverURL = url
            }
            try await NSFileProviderManager.add(domain)
            if paused { try await manager?.disconnect(reason: "Paused", options: []) } else { try await manager?.reconnect() }
            pollTask = Task { await poll() }
            status = paused ? "Paused" : "Up to date"
        } catch {
            status = "Not running: \(error.localizedDescription)"
        }
    }

    /// Long-polls the server; every change makes the extension re-enumerate. Also nudges it while folders are pending.
    private func poll() async {
        var version: String?
        while !Task.isCancelled {
            guard let api = Shared.api() else { return }
            do {
                let r = try await api.wait(version: version)
                if r.changed || !ProviderState.load().pending.isEmpty {
                    version = r.version
                    try await manager?.signalEnumerator(for: .workingSet)
                }
                let tree = try await api.tree()
                let filing = tree.items.filter { $0.state == "processing" }.count
                if !paused { status = filing > 0 ? "Filing \(filing) item\(filing == 1 ? "" : "s")…" : "Up to date" }
            } catch is CancellationError {
                return
            } catch {
                status = "Offline — retrying"
                try? await Task.sleep(nanoseconds: 5_000_000_000)
            }
        }
    }

    func togglePause() async {
        paused.toggle()
        save()
        do {
            if paused { try await manager?.disconnect(reason: "Paused", options: []) } else { try await manager?.reconnect() }
            status = paused ? "Paused" : "Up to date"
        } catch { status = error.localizedDescription }
    }

    func openFolder() async {
        guard let url = try? await manager?.getUserVisibleURL(for: .rootContainer) else { return }
        NSWorkspace.shared.open(url)
    }

    func openWebApp() {
        if let url = Shared.serverURL { NSWorkspace.shared.open(url) }
    }

    func signIn() async {
        guard let url = URL(string: serverURL) else { return }
        status = "Waiting for the browser…"
        do {
            let key = try await LoopbackSignIn.signIn(server: url, machine: Host.current().localizedName ?? "Mac")
            Shared.apiKey = key
            signedIn = true
            await restart()
        } catch {
            status = "Sign-in failed: \(error.localizedDescription)"
        }
    }

    func signOut() async {
        Shared.apiKey = nil
        signedIn = false
        try? await NSFileProviderManager.remove(domain)
        status = "Not signed in"
    }

    func quit() {
        server?.stop()
        NSApp.terminate(nil)
    }
}
