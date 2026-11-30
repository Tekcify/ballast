import AppKit
import Foundation
import Observation

@Observable
final class AppsModel {
    enum Filter: Hashable { case all, unused }
    enum Sort: Hashable { case size, recent, name }

    static let unusedDays = 90

    var apps: [InstalledApp] = []
    var isScanning = false
    var progress: (done: Int, total: Int, current: String)?
    var scannedAt: Date?
    var expanded: String?
    var confirming: String?
    var removing: String?
    var query = ""
    var filter: Filter = .all
    var sort: Sort = .size

    var onToast: ((String, Monitor.Toast.Tone) -> Void)?
    private var task: Task<Void, Never>?

    var visible: [InstalledApp] {
        var list = apps
        if filter == .unused { list = list.filter { $0.lockedReason == nil && $0.isUnused(since: Self.unusedDays) } }
        let needle = query.trimmingCharacters(in: .whitespaces).lowercased()
        if !needle.isEmpty {
            list = list.filter { $0.name.lowercased().contains(needle) || $0.bundleID.lowercased().contains(needle) }
        }
        switch sort {
        case .size: list.sort { $0.totalBytes > $1.totalBytes }
        case .recent: list.sort { ($0.lastUsed ?? .distantPast) > ($1.lastUsed ?? .distantPast) }
        case .name: list.sort { $0.name.localizedCaseInsensitiveCompare($1.name) == .orderedAscending }
        }
        return list
    }

    var unusedApps: [InstalledApp] {
        apps.filter { $0.lockedReason == nil && $0.isUnused(since: Self.unusedDays) }
    }

    var totalBytes: UInt64 { apps.reduce(0) { $0 + $1.totalBytes } }
    var unusedBytes: UInt64 { unusedApps.reduce(0) { $0 + $1.totalBytes } }

    func scanIfNeeded() {
        guard apps.isEmpty, !isScanning else { return }
        scan()
    }

    func scan() {
        guard !isScanning else { return }
        isScanning = true
        progress = nil
        task = Task { [weak self] in
            let found = await Self.discover { done, total, name in
                Task { @MainActor in self?.progress = (done, total, name) }
            }
            guard let self else { return }
            self.apps = found
            self.scannedAt = Date()
            self.isScanning = false
            self.progress = nil
            if let open = self.expanded, !found.contains(where: { $0.id == open }) { self.expanded = nil }
        }
    }

    func cancelScan() {
        task?.cancel()
        isScanning = false
        progress = nil
    }

    @concurrent
    private static func discover(progress: @escaping @Sendable (Int, Int, String) -> Void) async -> [InstalledApp] {
        AppCatalog.scan(progress: progress)
    }

    func isRunning(_ app: InstalledApp) -> Bool {
        NSWorkspace.shared.runningApplications.contains { $0.bundleIdentifier == app.bundleID }
    }

    func uninstall(_ app: InstalledApp) {
        confirming = nil
        guard removing == nil else { return }
        if isRunning(app) {
            onToast?("Quit \(app.name) first, then try again.", .bad)
            return
        }
        removing = app.id
        Task { [weak self] in
            let outcome = await Self.remove(app)
            guard let self else { return }
            self.removing = nil
            if outcome.removedApp {
                self.apps.removeAll { $0.id == app.id }
                if self.expanded == app.id { self.expanded = nil }
            }
            if let failure = outcome.failures.first {
                let extra = outcome.failures.count > 1 ? " (+\(outcome.failures.count - 1) more)" : ""
                let lead = outcome.removedApp ? "Removed \(app.name), but \(failure)" : failure
                self.onToast?(lead + extra, .bad)
            } else {
                self.onToast?("\(app.name) is in the Trash. \(Fmt.bytes(outcome.freedBytes)) set aside.", .good)
            }
        }
    }

    @concurrent
    private static func remove(_ app: InstalledApp) async -> AppRemoval.Outcome {
        AppRemoval.uninstall(app)
    }

    func reveal(_ path: String) {
        NSWorkspace.shared.activateFileViewerSelecting([URL(fileURLWithPath: path)])
    }
}
