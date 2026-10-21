import Foundation

// Mirrors of the server's sync DTOs (src/core/SixthSense.Core/Views/FileTree.cs, src/api/Endpoints/SyncEndpoints.cs).

struct SyncItem: Codable, Hashable {
    var id: String
    var parentId: String?
    var name: String
    var kind: String
    var size: Int64
    var contentHash: String?
    var modifiedUtc: Date
    var noteId: String?
    var topicId: String?
    var path: String?
    var state: String
    var error: String?

    var isFolder: Bool { kind == SyncIds.folder }
}

struct SyncTree: Codable {
    var version: String
    var cursor: String
    var items: [SyncItem]
}

struct SyncWaitResponse: Codable {
    var changed: Bool
    var version: String
}

struct SyncErrorBody: Codable {
    var code: String
    var message: String
}

enum SyncIds {
    static let root = "root"
    static let inbox = "special:inbox"
    static let unsorted = "special:unsorted"
    /// The user's Agent Skills, one folder per skill (see FileTree on the server).
    static let skills = "special:skills"
    static let folder = "folder"
    static let file = "file"

    /// A skill or draft folder in Skills, or anything inside one (not Skills itself).
    static func isInSkill(_ id: String) -> Bool {
        ["skill:", "skillfile:", "skilldraft:", "skilldraftfile:"].contains { id.hasPrefix($0) }
    }
}

struct SyncAPIError: LocalizedError {
    var status: Int
    var code: String
    var message: String
    var errorDescription: String? { message }
}

/// Client for `/api/v1/sync` on a local (`sixthsense serve`) or hosted server.
final class SyncAPI {
    let baseURL: URL
    private let apiKey: String?
    private let session: URLSession

    private static let decoder: JSONDecoder = {
        let d = JSONDecoder()
        // .NET writes up to 7 fractional digits ("2026-09-27T01:13:38.1234567Z"); second precision is plenty here.
        let formatter = ISO8601DateFormatter()
        formatter.formatOptions = [.withInternetDateTime]
        d.dateDecodingStrategy = .custom { decoder in
            var s = try decoder.singleValueContainer().decode(String.self)
            if let dot = s.firstIndex(of: ".") {
                let end = s[dot...].firstIndex(where: { $0 == "Z" || $0 == "+" || $0 == "-" }) ?? s.endIndex
                s.removeSubrange(dot..<end)
            }
            if !(s.hasSuffix("Z") || s.dropFirst(19).contains("+") || s.dropFirst(19).contains("-")) { s += "Z" }
            return formatter.date(from: s) ?? Date(timeIntervalSince1970: 0)
        }
        return d
    }()

    init(baseURL: URL, apiKey: String?) {
        self.baseURL = baseURL
        self.apiKey = apiKey
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForRequest = 90
        config.timeoutIntervalForResource = 600
        session = URLSession(configuration: config)
    }

    private func request(_ path: String, method: String = "GET") -> URLRequest {
        var r = URLRequest(url: URL(string: "api/v1/sync/" + path, relativeTo: baseURL)!)
        r.httpMethod = method
        if let apiKey, !apiKey.isEmpty { r.setValue("Bearer \(apiKey)", forHTTPHeaderField: "Authorization") }
        r.setValue("SixthSense-Desktop-macOS/1.0", forHTTPHeaderField: "User-Agent")
        return r
    }

    private func send(_ r: URLRequest, body: Data? = nil) async throws -> Data {
        let (data, response): (Data, URLResponse)
        if let body { (data, response) = try await session.upload(for: r, from: body) }
        else { (data, response) = try await session.data(for: r) }
        let status = (response as? HTTPURLResponse)?.statusCode ?? 0
        guard (200..<300).contains(status) else {
            let e = try? JSONDecoder().decode(SyncErrorBody.self, from: data)
            throw SyncAPIError(status: status, code: e?.code ?? "\(status)", message: e?.message ?? String(decoding: data, as: UTF8.self))
        }
        return data
    }

    func tree() async throws -> SyncTree {
        try Self.decoder.decode(SyncTree.self, from: try await send(request("tree")))
    }

    func wait(version: String?) async throws -> SyncWaitResponse {
        let v = (version ?? "").addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) ?? ""
        return try Self.decoder.decode(SyncWaitResponse.self, from: try await send(request("wait?version=\(v)")))
    }

    /// Downloads the item's content to a temporary file.
    func download(id: String) async throws -> URL {
        let (url, response) = try await session.download(for: request("items/\(escape(id))/content"))
        let status = (response as? HTTPURLResponse)?.statusCode ?? 0
        guard (200..<300).contains(status) else { throw SyncAPIError(status: status, code: "\(status)", message: "Download failed") }
        return url
    }

    func upload(file: URL, name: String, hint: String?, clientId: String) async throws -> SyncItem {
        var fields = ["clientId": clientId]
        if let hint { fields["hint"] = hint }
        let (r, body) = try multipart(request("items", method: "POST"), file: file, name: name, fields: fields)
        return try Self.decoder.decode(SyncItem.self, from: try await send(r, body: body))
    }

    func replaceContent(id: String, file: URL, name: String) async throws -> SyncItem {
        let (r, body) = try multipart(request("items/\(escape(id))/content", method: "PUT"), file: file, name: name, fields: [:])
        return try Self.decoder.decode(SyncItem.self, from: try await send(r, body: body))
    }

    /// Move (`parentId`) and/or rename. Moving a file to the root asks the server to file it again.
    func patch(id: String, parentId: String?, name: String?) async throws -> SyncItem {
        var r = request("items/\(escape(id))", method: "PATCH")
        r.setValue("application/json", forHTTPHeaderField: "Content-Type")
        var body: [String: String] = [:]
        if let parentId { body["parentId"] = parentId }
        if let name { body["name"] = name }
        return try Self.decoder.decode(SyncItem.self, from: try await send(r, body: try JSONEncoder().encode(body)))
    }

    func createFolder(parentId: String, name: String) async throws -> SyncItem {
        var r = request("folders", method: "POST")
        r.setValue("application/json", forHTTPHeaderField: "Content-Type")
        return try Self.decoder.decode(SyncItem.self, from: try await send(r, body: try JSONEncoder().encode(["parentId": parentId, "name": name])))
    }

    func delete(id: String, recursive: Bool) async throws {
        do { _ = try await send(request("items/\(escape(id))?recursive=\(recursive)", method: "DELETE")) }
        catch let e as SyncAPIError where e.status == 404 { /* already gone */ }
    }

    private func escape(_ s: String) -> String {
        s.addingPercentEncoding(withAllowedCharacters: .urlPathAllowed.subtracting(CharacterSet(charactersIn: "/"))) ?? s
    }

    private func multipart(_ request: URLRequest, file: URL, name: String, fields: [String: String]) throws -> (URLRequest, Data) {
        var r = request
        let boundary = "sixthsense-\(UUID().uuidString)"
        r.setValue("multipart/form-data; boundary=\(boundary)", forHTTPHeaderField: "Content-Type")
        var body = Data()
        func add(_ s: String) { body.append(Data(s.utf8)) }
        for (k, v) in fields {
            add("--\(boundary)\r\nContent-Disposition: form-data; name=\"\(k)\"\r\n\r\n\(v)\r\n")
        }
        let quoted = name.replacingOccurrences(of: "\"", with: "'")
        add("--\(boundary)\r\nContent-Disposition: form-data; name=\"file\"; filename=\"\(quoted)\"\r\nContent-Type: application/octet-stream\r\n\r\n")
        body.append(try Data(contentsOf: file, options: .mappedIfSafe))
        add("\r\n--\(boundary)--\r\n")
        return (r, body)
    }
}
