import AppKit
import Foundation
import Network

/// Hosted sign-in: listen on a loopback port, open the web app with that port and a random state, and wait for the
/// web app (after the user confirms) to redirect to http://127.0.0.1:<port>/callback?state=…&key=… .
enum LoopbackSignIn {
    static func signIn(server: URL, machine: String) async throws -> String {
        let state = (0..<16).map { _ in String(format: "%02x", UInt8.random(in: 0...255)) }.joined()
        let listener = try NWListener(using: .tcp, on: .any)
        listener.parameters.requiredInterfaceType = .loopback
        defer { listener.cancel() }

        return try await withCheckedThrowingContinuation { continuation in
            var finished = false
            listener.stateUpdateHandler = { s in
                if case .ready = s, let port = listener.port?.rawValue {
                    var c = URLComponents(url: server, resolvingAgainstBaseURL: false)!
                    c.path = "/"
                    c.queryItems = [URLQueryItem(name: "desktop_port", value: String(port)),
                                    URLQueryItem(name: "desktop_state", value: state),
                                    URLQueryItem(name: "desktop_machine", value: machine)]
                    DispatchQueue.main.async { NSWorkspace.shared.open(c.url!) }
                } else if case .failed(let e) = s, !finished {
                    finished = true
                    continuation.resume(throwing: e)
                }
            }
            listener.newConnectionHandler = { connection in
                connection.start(queue: .global())
                connection.receive(minimumIncompleteLength: 1, maximumLength: 16_384) { data, _, _, _ in
                    let request = data.map { String(decoding: $0, as: UTF8.self) } ?? ""
                    let target = request.split(separator: " ").dropFirst().first.map(String.init) ?? ""
                    let items = URLComponents(string: "http://127.0.0.1" + target)?.queryItems ?? []
                    let key = items.first { $0.name == "key" }?.value
                    let ok = target.hasPrefix("/callback") && items.first { $0.name == "state" }?.value == state && key?.isEmpty == false
                    let message = ok ? "SixthSense is connected. You can close this tab." : "This sign-in link is not valid. Start again from the SixthSense app."
                    let body = "<!doctype html><meta charset=utf-8><title>SixthSense</title><body style=\"font-family:system-ui;padding:40px\"><p>\(message)</p>"
                    let response = "HTTP/1.1 \(ok ? "200 OK" : "400 Bad Request")\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: \(body.utf8.count)\r\nConnection: close\r\n\r\n\(body)"
                    connection.send(content: Data(response.utf8), completion: .contentProcessed { _ in connection.cancel() })
                    if ok, !finished, let key {
                        finished = true
                        continuation.resume(returning: key)
                    }
                }
            }
            listener.start(queue: .global())
        }
    }
}
