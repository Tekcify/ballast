import AppKit
import Foundation
import Observation

@Observable
final class AnalyzeModel {
    enum Mode: Hashable { case folders, large }

    var root: DiskNode?
    var large: [LargeFile] = []
    var trail: [String] = []
    var mode: Mode = .folders
    var isScanning = false
    var progress: (files: Int, bytes: UInt64, current: String)?
    var scannedAt: Date?
    var confirming: String?
    var onToast: ((String, Monitor.Toast.Tone) -> Void)?

    private var counters: ScanCounters?
    private var task: Task<Void, Never>?
    private let home = NSHomeDirectory()

    var current: DiskNode? {
        guard var node = root else { return nil }
        for name in trail {
            guard let next = node.children.first(where: { !$0.isOther && $0.name == name }) else { return node }
            node = next
        }
        return node
    }

    func path(of child: DiskNode) -> String {
        ([home] + trail + [child.name]).joined(separator: "/")
    }

    func scanIfNeeded() {
        guard root == nil, !isScanning else { return }
        scan()
    }

    func scan() {
        guard !isScanning else { return }
        let counters = ScanCounters()
        self.counters = counters
        isScanning = true
        progress = (0, 0, "")
        task = Task { [weak self] in
            let poller = Task { @MainActor [weak self] in
                while !Task.isCancelled {
                    self?.progress = counters.snapshot()
                    try? await Task.sleep(for: .milliseconds(150))
                }
            }
            let result = await Self.run(counters)
            poller.cancel()
            guard let self else { return }
            self.isScanning = false
            self.progress = nil
            guard let result else { return }
            self.root = result.root
            self.large = result.large
            self.trail = []
            self.confirming = nil
            self.scannedAt = Date()
        }
    }

    func cancel() {
        counters?.cancel()
        task?.cancel()
    }

    @concurrent
    private static func run(_ counters: ScanCounters) async -> DiskAnalyzer.Result? {
        DiskAnalyzer.scan(counters: counters)
    }

    func open(_ child: DiskNode) {
        guard child.isDir, !child.isOther, !child.children.isEmpty else { return }
        confirming = nil
        trail.append(child.name)
    }

    func jump(to depth: Int) {
        confirming = nil
        trail = Array(trail.prefix(depth))
    }

    func refusal(for path: String) -> String? { TrashGuard.refusal(for: path, home: home) }

    func trash(_ path: String) {
        confirming = nil
        if let reason = refusal(for: path) {
            onToast?(reason + ".", .bad)
            return
        }
        do {
            try FileManager.default.trashItem(at: URL(fileURLWithPath: path), resultingItemURL: nil)
        } catch {
            onToast?("\((path as NSString).lastPathComponent) could not be moved to the Trash.", .bad)
            return
        }
        let relative = path.dropFirst(home.count + 1).split(separator: "/").map(String.init)
        var freed: UInt64 = 0
        if var tree = root {
            freed = DiskAnalyzer.remove(relative, from: &tree)
            root = tree
        }
        large.removeAll { $0.path == path || $0.path.hasPrefix(path + "/") }
        onToast?("\((path as NSString).lastPathComponent) is in the Trash. \(Fmt.bytes(freed)) set aside.", .good)
    }

    func reveal(_ path: String) {
        NSWorkspace.shared.activateFileViewerSelecting([URL(fileURLWithPath: path)])
    }

    func tilde(_ path: String) -> String {
        path.hasPrefix(home) ? "~" + path.dropFirst(home.count) : path
    }
}
