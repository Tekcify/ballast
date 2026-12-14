import Foundation

/// Idle Jupyter kernels, found and shut down through Jupyter's own server API.
///
/// Each running Jupyter server writes `jpserver-<pid>.json` to its runtime folder
/// with its local address and token. Ballast reads those files, asks each server
/// for its kernels, and offers to shut down the ones that are idle, have no
/// notebook connected, and haven't run anything for a while. The token is only
/// ever sent to the machine itself. Shutting a kernel down loses the variables it
/// held; the notebook file stays. Nothing happens without a confirm.
nonisolated enum JupyterKernels {
    struct Server: Decodable, Sendable, Equatable {
        var url: String
        var token: String
        var pid: Int32?
    }

    struct Kernel: Decodable, Sendable, Equatable, Identifiable {
        var id: String
        var name: String
        var lastActivity: String?
        var executionState: String?
        var connections: Int?

        private enum CodingKeys: String, CodingKey {
            case id, name, connections
            case lastActivity = "last_activity"
            case executionState = "execution_state"
        }
    }

    /// An idle kernel and the server that runs it.
    struct Idle: Sendable, Identifiable {
        var kernel: Kernel
        var server: Server
        var idleFor: TimeInterval
        var id: String { server.url + kernel.id }
    }

    static let idleAfter: TimeInterval = 30 * 60

    /// Where Jupyter keeps its runtime files on a Mac, most specific first.
    static func runtimeFolders(home: String, environment: [String: String] = ProcessInfo.processInfo.environment) -> [String] {
        var folders: [String] = []
        if let custom = environment["JUPYTER_RUNTIME_DIR"], !custom.isEmpty { folders.append(custom) }
        if let data = environment["JUPYTER_DATA_DIR"], !data.isEmpty { folders.append(data + "/runtime") }
        folders.append(home + "/Library/Jupyter/runtime")
        return folders
    }

    /// The token goes only to this machine, never to an address on the network.
    static func isLocal(_ url: String) -> Bool {
        guard let host = URL(string: url)?.host?.lowercased() else { return false }
        return ["localhost", "127.0.0.1", "::1", "[::1]"].contains(host)
    }

    /// Servers from runtime files whose process is still running.
    static func servers(home: String, isRunning: (Int32) -> Bool = { kill($0, 0) == 0 }) -> [Server] {
        var found: [Server] = []
        for folder in runtimeFolders(home: home) {
            let names = (try? FileManager.default.contentsOfDirectory(atPath: folder)) ?? []
            for name in names where name.hasPrefix("jpserver-") && name.hasSuffix(".json") {
                guard let data = FileManager.default.contents(atPath: folder + "/" + name),
                      let server = try? JSONDecoder().decode(Server.self, from: data),
                      isLocal(server.url), server.pid.map(isRunning) ?? true,
                      !found.contains(server) else { continue }
                found.append(server)
            }
        }
        return found
    }

    /// Kernels worth shutting down: idle, no notebook connected, nothing run for a while.
    static func idle(_ kernels: [Kernel], server: Server, now: Date, after: TimeInterval = idleAfter) -> [Idle] {
        kernels.compactMap { kernel in
            guard kernel.executionState == "idle", (kernel.connections ?? 0) == 0,
                  let stamp = kernel.lastActivity, let last = parseDate(stamp) else { return nil }
            let idleFor = now.timeIntervalSince(last)
            return idleFor >= after ? Idle(kernel: kernel, server: server, idleFor: idleFor) : nil
        }
    }

    static func parseDate(_ text: String) -> Date? {
        let withFraction = ISO8601DateFormatter()
        withFraction.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        if let date = withFraction.date(from: text) { return date }
        return ISO8601DateFormatter().date(from: text)
    }

    /// Every idle kernel across the running servers. A server that doesn't answer
    /// within a few seconds is skipped.
    static func findIdle(home: String, now: Date = Date()) async -> [Idle] {
        var found: [Idle] = []
        for server in servers(home: home) {
            guard let kernels = try? await list(server) else { continue }
            found += idle(kernels, server: server, now: now)
        }
        return found
    }

    static func list(_ server: Server) async throws -> [Kernel] {
        let (data, response) = try await session.data(for: request(server, path: "api/kernels", method: "GET"))
        guard (response as? HTTPURLResponse)?.statusCode == 200 else { throw URLError(.badServerResponse) }
        return try JSONDecoder().decode([Kernel].self, from: data)
    }

    /// Shuts one kernel down. Jupyter answers 204 when it's gone.
    static func shutDown(_ idle: Idle) async -> Bool {
        guard let (_, response) = try? await session.data(for: request(idle.server, path: "api/kernels/" + idle.kernel.id, method: "DELETE")) else { return false }
        return (response as? HTTPURLResponse).map { (200..<300).contains($0.statusCode) } ?? false
    }

    private static let session: URLSession = {
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForRequest = 4
        config.connectionProxyDictionary = [:]
        return URLSession(configuration: config)
    }()

    private static func request(_ server: Server, path: String, method: String) throws -> URLRequest {
        guard isLocal(server.url), var base = URL(string: server.url) else { throw URLError(.badURL) }
        if !base.path.hasSuffix("/") { base.appendPathComponent("") }
        guard let url = URL(string: path, relativeTo: base) else { throw URLError(.badURL) }
        var request = URLRequest(url: url)
        request.httpMethod = method
        if !server.token.isEmpty { request.setValue("token " + server.token, forHTTPHeaderField: "Authorization") }
        return request
    }
}
