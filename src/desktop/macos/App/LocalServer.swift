import Foundation

/// Runs the bundled `sixthsense serve <file> --no-open` (Contents/Helpers/sixthsense) on a free loopback port.
final class LocalServer {
    let baseURL: URL
    private let process = Process()
    private let executable: URL

    init(knowledgeFile: String) throws {
        let exe = Bundle.main.bundleURL.appendingPathComponent("Contents/Helpers/sixthsense")
        guard FileManager.default.isExecutableFile(atPath: exe.path)
        else { throw NSError(domain: "SixthSense", code: 1, userInfo: [NSLocalizedDescriptionKey: "The sixthsense server is not bundled (Contents/Helpers/sixthsense)."]) }
        executable = exe
        let port = Self.freePort()
        baseURL = URL(string: "http://127.0.0.1:\(port)/")!
        try FileManager.default.createDirectory(at: URL(fileURLWithPath: knowledgeFile).deletingLastPathComponent(), withIntermediateDirectories: true)
        process.executableURL = exe
        process.arguments = ["serve", knowledgeFile, "--no-open", "--port", String(port)]
        process.standardOutput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice
    }

    func start() async throws {
        try process.run()
        for _ in 0..<150 {
            if let (_, r) = try? await URLSession.shared.data(from: baseURL.appendingPathComponent("healthz")),
               (r as? HTTPURLResponse)?.statusCode == 200 { return }
            if !process.isRunning { throw NSError(domain: "SixthSense", code: 2, userInfo: [NSLocalizedDescriptionKey: "The local server exited."]) }
            try await Task.sleep(nanoseconds: 200_000_000)
        }
        throw NSError(domain: "SixthSense", code: 3, userInfo: [NSLocalizedDescriptionKey: "The local server did not start."])
    }

    func stop() {
        if process.isRunning { process.terminate() }
    }

    private static func freePort() -> Int {
        let fd = socket(AF_INET, SOCK_STREAM, 0)
        defer { close(fd) }
        var addr = sockaddr_in()
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_addr.s_addr = inet_addr("127.0.0.1")
        addr.sin_port = 0
        var len = socklen_t(MemoryLayout<sockaddr_in>.size)
        _ = withUnsafeMutablePointer(to: &addr) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(fd, $0, len) } }
        _ = withUnsafeMutablePointer(to: &addr) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { getsockname(fd, $0, &len) } }
        return Int(UInt16(bigEndian: addr.sin_port))
    }
}
