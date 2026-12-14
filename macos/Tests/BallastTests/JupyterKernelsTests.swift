import Foundation
import Testing
@testable import Ballast

struct JupyterKernelsTests {
    private let server = JupyterKernels.Server(url: "http://localhost:8888/", token: "abc", pid: 42)
    private let now = Date(timeIntervalSince1970: 2_000_000_000)

    private func kernel(_ id: String, state: String = "idle", connections: Int = 0, minutesAgo: Double) -> JupyterKernels.Kernel {
        let stamp = ISO8601DateFormatter().string(from: now.addingTimeInterval(-minutesAgo * 60))
        return .init(id: id, name: "python3", lastActivity: stamp, executionState: state, connections: connections)
    }

    @Test func theTokenOnlyGoesToThisMachine() {
        #expect(JupyterKernels.isLocal("http://localhost:8888/"))
        #expect(JupyterKernels.isLocal("http://127.0.0.1:8890/lab/"))
        #expect(JupyterKernels.isLocal("http://[::1]:8888/"))
        #expect(!JupyterKernels.isLocal("http://192.168.1.4:8888/"))
        #expect(!JupyterKernels.isLocal("https://hub.example.com/user/me/"))
        #expect(!JupyterKernels.isLocal("http://localhost.example.com/"))
    }

    @Test func onlyIdleKernelsWithNoNotebookOpenForHalfAnHourCount() {
        let kernels = [
            kernel("old", minutesAgo: 45),
            kernel("recent", minutesAgo: 5),
            kernel("busy", state: "busy", minutesAgo: 90),
            kernel("watched", connections: 1, minutesAgo: 90),
        ]
        let idle = JupyterKernels.idle(kernels, server: server, now: now)
        #expect(idle.map(\.kernel.id) == ["old"])
        #expect(abs((idle.first?.idleFor ?? 0) - 45 * 60) < 1)
    }

    @Test func jupytersTimestampsParseWithOrWithoutFractions() {
        #expect(JupyterKernels.parseDate("2026-12-07T10:15:30.123456Z") != nil)
        #expect(JupyterKernels.parseDate("2026-12-07T10:15:30.123Z") != nil)
        #expect(JupyterKernels.parseDate("2026-12-07T10:15:30Z") != nil)
        #expect(JupyterKernels.parseDate("yesterday") == nil)
    }

    @Test func kernelsDecodeFromTheServersJSON() throws {
        let json = #"[{"id":"k1","name":"python3","last_activity":"2026-12-07T10:15:30.123456Z","execution_state":"idle","connections":0}]"#
        let kernels = try JSONDecoder().decode([JupyterKernels.Kernel].self, from: Data(json.utf8))
        #expect(kernels.first?.executionState == "idle")
        #expect(kernels.first?.connections == 0)
    }

    @Test func serversComeFromRuntimeFilesOfRunningLocalServersOnly() throws {
        let home = FileManager.default.temporaryDirectory.appendingPathComponent("ballast-jupyter-\(UUID().uuidString)").path
        defer { try? FileManager.default.removeItem(atPath: home) }
        let runtime = home + "/Library/Jupyter/runtime"
        try FileManager.default.createDirectory(atPath: runtime, withIntermediateDirectories: true)
        let files = [
            "jpserver-100.json": #"{"url":"http://localhost:8888/","token":"t1","pid":100}"#,
            "jpserver-200.json": #"{"url":"http://localhost:8889/","token":"t2","pid":200}"#,
            "jpserver-300.json": #"{"url":"http://10.0.0.5:8888/","token":"t3","pid":300}"#,
            "kernel-abc.json": #"{"key":"secret"}"#,
            "jpserver-400.json": "not json",
        ]
        for (name, body) in files { try Data(body.utf8).write(to: URL(fileURLWithPath: runtime + "/" + name)) }

        let found = JupyterKernels.servers(home: home) { $0 != 200 }
        #expect(found.map(\.url) == ["http://localhost:8888/"])
    }
}
