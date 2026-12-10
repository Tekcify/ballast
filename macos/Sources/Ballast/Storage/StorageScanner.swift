import Foundation

nonisolated struct ScanProgress: Sendable {
    var stage: String
    var completed: Int
    var total: Int
}

nonisolated struct ScanCandidate: Sendable {
    var path: String
    var target: CleanupTarget
    var projectRoot: String?
    var title: String?
    var category: String?
    var risk: Risk?
    var reason: String?
    var action: CleanupAction = .removePath
    var heldBy: String?
    var lastTouched: Date?
    var knownSize: UInt64?
    var note: String?
    var dormantAfterDays: Double?
    var holdPatterns: [String] = []

    var effectiveRisk: Risk { risk ?? target.risk }
    var isPathAction: Bool {
        switch action {
        case .removePath, .androidVirtualDevice: true
        case .simulatorDevice, .simulatorRuntime: false
        }
    }
}

nonisolated enum ScanPlanning {
    static func outermost<T>(_ items: [T], path: (T) -> String, swallows: (T) -> Bool) -> [T] {
        let ordered = items.enumerated().sorted { path($0.element).count < path($1.element).count }
        var owners: Set<String> = []
        var kept: [(Int, T)] = []
        for (index, item) in ordered {
            let itemPath = path(item)
            var parent = (itemPath as NSString).deletingLastPathComponent
            var covered = false
            while parent.count > 1 {
                if owners.contains(parent) { covered = true; break }
                parent = (parent as NSString).deletingLastPathComponent
            }
            if covered { continue }
            kept.append((index, item))
            if swallows(item) { owners.insert(itemPath) }
        }
        return kept.sorted { $0.0 < $1.0 }.map(\.1)
    }

    static func patternKey(root: String, pattern: String) -> String {
        root + "|" + pattern
    }

    static func classify(_ path: String, patterns: [String]) -> String? {
        let leaf = (path as NSString).lastPathComponent
        if patterns.contains(leaf) { return leaf }
        return patterns.first { $0.contains("/") && path.hasSuffix("/" + $0) }
    }
}

/// Measures every cleanup target. Sizes come from `du`, which is far quicker on
/// deep trees than walking them in process, and results are reported as each
/// batch lands so the list fills in rather than blocking on the slowest tree.
actor StorageScanner {
    private struct Context: Sendable {
        var live: [String: String]
        var running: RunningProcesses
        var activity: ProjectActivity
    }

    static let alwaysSkipped = [".git", ".openai", ".pnpm-store", ".claude", ".codex", ".cursor", ".agents", "DerivedData"]

    private let home: String
    private let fileManager = FileManager.default
    /// The same guard the cleaner uses, so nothing is offered that cleaning
    /// would then refuse.
    private let guardrail: DeletionGuard

    init(home: String = NSHomeDirectory()) {
        self.home = home
        self.guardrail = DeletionGuard(
            home: home, targets: CleanupTarget.all(home: home, includeDependencies: true)
        )
    }

    func scan(
        includeDependencies: Bool = false,
        activeProjectDays: Double = 10,
        onProgress: @Sendable @escaping (ScanProgress) -> Void,
        onItems: @Sendable @escaping ([CleanupItem]) -> Void
    ) async {
        let targets = CleanupTarget.all(home: home, includeDependencies: includeDependencies)
        onProgress(ScanProgress(stage: "Hunting for build caches", completed: 0, total: 1))

        let context = Context(
            live: Probes.liveWorkingDirectories(home: home),
            running: RunningProcesses.snapshot(),
            activity: ProjectActivity(home: home, activeDays: activeProjectDays)
        )
        let matches = runSearches(for: targets, includeDependencies: includeDependencies)
        if Task.isCancelled { return }

        onProgress(ScanProgress(stage: "Checking simulators and emulators", completed: 0, total: 1))
        var candidates: [ScanCandidate] = []
        for target in targets {
            if Task.isCancelled { return }
            candidates.append(contentsOf: expand(target, matches: matches, context: context))
        }

        candidates = ScanPlanning.outermost(dedupe(candidates), path: \.path) { $0.effectiveRisk.isSelectable }
        let total = candidates.count
        var completed = 0
        onProgress(ScanProgress(stage: "Sizing things up", completed: 0, total: total))

        let batches = stride(from: 0, to: candidates.count, by: 12).map {
            Array(candidates[$0..<min($0 + 12, candidates.count)])
        }

        await withTaskGroup(of: [CleanupItem].self) { group in
            var next = 0
            let limit = 4

            func addBatch() {
                guard next < batches.count else { return }
                let batch = batches[next]
                next += 1
                group.addTask { [self] in
                    measure(batch, context: context)
                }
            }

            for _ in 0..<min(limit, batches.count) { addBatch() }

            for await items in group {
                if Task.isCancelled { return }
                completed += items.count
                onProgress(ScanProgress(stage: "Sizing things up", completed: completed, total: total))
                if !items.isEmpty { onItems(items) }
                addBatch()
            }
        }

        onProgress(ScanProgress(stage: "Done", completed: total, total: total))
    }

    // MARK: Expansion

    /// A path can be reached by more than one target: `~/Library/Caches/go-build`
    /// is both an explicit target and a child of the caches sweep. Keep the more
    /// cautious classification and the more specific description.
    private func dedupe(_ candidates: [ScanCandidate]) -> [ScanCandidate] {
        var best: [String: ScanCandidate] = [:]
        for candidate in candidates {
            guard let existing = best[candidate.path] else {
                best[candidate.path] = candidate
                continue
            }
            if rank(candidate) > rank(existing) { best[candidate.path] = candidate }
        }
        return Array(best.values)
    }

    private func rank(_ candidate: ScanCandidate) -> Int {
        let specificity = switch candidate.target.shape {
        case .inventory: 5
        case .directory, .file: 4
        case .nested, .namedChildren, .olderVersions: 3
        case .search: 2
        case .children: 1
        }
        return candidate.effectiveRisk.rawValue * 10 + specificity
    }

    private func runSearches(for targets: [CleanupTarget], includeDependencies: Bool) -> [String: [String]] {
        var patternsByRoot: [String: Set<String>] = [:]
        var depthByRoot: [String: Int] = [:]
        for target in targets {
            guard case .search(let roots, let names, let maxDepth) = target.shape else { continue }
            for root in roots {
                patternsByRoot[root, default: []].formUnion(names)
                depthByRoot[root] = max(depthByRoot[root] ?? 0, maxDepth)
            }
        }

        var grouped: [String: [String]] = [:]
        for (root, patterns) in patternsByRoot {
            let sorted = patterns.sorted()
            let found = search(
                root: root, patterns: sorted, maxDepth: depthByRoot[root] ?? 4,
                pruneDependencies: !sorted.contains("node_modules")
            )
            for path in found {
                guard let pattern = ScanPlanning.classify(path, patterns: sorted) else { continue }
                grouped[ScanPlanning.patternKey(root: root, pattern: pattern), default: []].append(path)
            }
        }
        return grouped
    }

    private func expand(
        _ target: CleanupTarget, matches: [String: [String]], context: Context
    ) -> [ScanCandidate] {
        switch target.shape {
        case .directory(let path):
            guard isDirectory(path) else { return [] }
            return [ScanCandidate(path: path, target: target)]

        case .file(let path):
            guard fileManager.fileExists(atPath: path), !isDirectory(path) else { return [] }
            return [ScanCandidate(path: path, target: target)]

        case .children(let base):
            guard let names = try? fileManager.contentsOfDirectory(atPath: base) else { return [] }
            return names
                .filter { !target.excludedChildren.contains($0) && $0 != ".DS_Store" }
                .map { base + "/" + $0 }
                .filter { isDirectory($0) }
                .map { ScanCandidate(path: $0, target: target, title: (($0 as NSString).lastPathComponent)) }

        case .nested(let base, let depth, let leaf):
            return nestedPaths(base: base, depth: depth, leaf: leaf)
                .filter { !target.excludedChildren.contains(($0 as NSString).lastPathComponent) }
                .map { path in
                    ScanCandidate(path: path, target: target, title: nestedTitle(path, base: base, leaf: leaf))
                }

        case .namedChildren(let base, let suffix, let excluding):
            guard let names = try? fileManager.contentsOfDirectory(atPath: base) else { return [] }
            return names
                .filter { $0.hasSuffix(suffix) && !excluding.contains(where: $0.hasSuffix) }
                .map { base + "/" + $0 }
                .filter { isDirectory($0) }
                .map { ScanCandidate(path: $0, target: target, title: (($0 as NSString).lastPathComponent)) }

        case .olderVersions(let base):
            guard let names = try? fileManager.contentsOfDirectory(atPath: base) else { return [] }
            return CleanupTarget.olderVersionFolders(names.filter { isDirectory(base + "/" + $0) })
                .map { ScanCandidate(path: base + "/" + $0, target: target, title: $0) }

        case .search(let roots, let names, let maxDepth):
            return searchCandidates(target, roots: roots, names: names, maxDepth: maxDepth, matches: matches, context: context)

        case .inventory(let kind):
            switch kind {
            case .simulatorDevices: return simulatorDevices(target, context: context)
            case .simulatorRuntimes: return simulatorRuntimes(target)
            case .androidVirtualDevices: return virtualDevices(target, context: context)
            case .androidSystemImages: return systemImages(target)
            }
        }
    }

    private func searchCandidates(
        _ target: CleanupTarget, roots: [String], names: [String], maxDepth: Int,
        matches: [String: [String]], context: Context
    ) -> [ScanCandidate] {
        var found: [ScanCandidate] = []
        for root in roots {
            let rootDepth = root.split(separator: "/").count
            for name in names {
                for match in matches[ScanPlanning.patternKey(root: root, pattern: name)] ?? [] {
                    let relativeDepth = match.split(separator: "/").count - rootDepth
                    guard relativeDepth <= maxDepth else { continue }
                    let parent = (match as NSString).deletingLastPathComponent
                    if let sibling = target.requiredSibling,
                       !fileManager.fileExists(atPath: parent + "/" + sibling) { continue }

                    var candidate = ScanCandidate(path: match, target: target)
                    if target.guardAgainstLiveProjects {
                        candidate.projectRoot = context.activity.root(for: match)
                    }
                    if target.heldByOwningApp {
                        let relative = match.dropFirst(root.count + 1).split(separator: "/").map(String.init)
                        if let app = relative.first {
                            candidate.holdPatterns = RunningProcesses.appPatterns(forSupportFolder: app)
                            candidate.title = "\(app) · \(relative.dropFirst().joined(separator: "/"))"
                        }
                    }
                    found.append(candidate)
                }
            }
        }
        return found
    }

    private func nestedPaths(base: String, depth: Int, leaf: String?) -> [String] {
        var level = [base]
        for step in 1...max(depth, 1) {
            var next: [String] = []
            for folder in level {
                for name in (try? fileManager.contentsOfDirectory(atPath: folder)) ?? [] where !name.hasPrefix(".") {
                    let path = folder + "/" + name
                    guard isDirectory(path) else { continue }
                    if step == depth, let leaf, name != leaf { continue }
                    next.append(path)
                }
            }
            level = next
        }
        return level
    }

    nonisolated private func nestedTitle(_ path: String, base: String, leaf: String?) -> String {
        let parts = path.dropFirst(base.count + 1).split(separator: "/").map(String.init)
        let meaningful = leaf == nil ? parts : Array(parts.dropLast())
        return meaningful.suffix(2).joined(separator: " · ")
    }

    // MARK: Inventory

    private func simulatorDeviceList() -> [DeviceInventory.SimulatorDevice] {
        guard let output = Shell.run("/usr/bin/xcrun", ["simctl", "list", "devices", "-j"], timeout: 60)
        else { return [] }
        return DeviceInventory.parseDevices(Data(output.utf8))
    }

    private func simulatorDevices(_ target: CleanupTarget, context: Context) -> [ScanCandidate] {
        simulatorDeviceList().compactMap { device in
            guard device.folder.hasPrefix(home + "/"), isDirectory(device.folder) else { return nil }
            let runtime = DeviceInventory.runtimeName(device.runtime)
            var candidate = ScanCandidate(path: device.folder, target: target)
            candidate.title = device.name
            candidate.category = runtime
            candidate.action = .simulatorDevice(udid: device.udid)
            candidate.lastTouched = device.lastUsedAt
            candidate.knownSize = device.sizeBytes > 0 ? device.sizeBytes : nil
            candidate.heldBy = device.isBooted ? "Simulator" : nil
            if device.isAvailable {
                candidate.reason = "\(runtime) simulator with its installed apps and data. Xcode can make a fresh one any time."
            } else {
                candidate.risk = .safe
                candidate.reason = "Its runtime is gone, so it can't start anyway."
            }
            return candidate
        }
    }

    private func simulatorRuntimes(_ target: CleanupTarget) -> [ScanCandidate] {
        guard let output = Shell.run("/usr/bin/xcrun", ["simctl", "runtime", "list", "-j"], timeout: 60)
        else { return [] }
        let runtimes = DeviceInventory.parseRuntimes(Data(output.utf8))
        let users = DeviceInventory.runtimeUsers(runtimes, devices: simulatorDeviceList())
        let counts = Dictionary(grouping: runtimes, by: \.runtimeIdentifier).mapValues(\.count)

        return runtimes.compactMap { runtime in
            guard !runtime.path.isEmpty else { return nil }
            let name = DeviceInventory.runtimeName(runtime.runtimeIdentifier)
            var candidate = ScanCandidate(path: runtime.path, target: target)
            candidate.title = runtime.build.isEmpty ? name : "\(name) (\(runtime.build))"
            candidate.category = "Simulator runtime"
            candidate.action = .simulatorRuntime(identifier: runtime.identifier)
            candidate.lastTouched = runtime.lastUsedAt
            candidate.knownSize = runtime.sizeBytes
            candidate.dormantAfterDays = 14

            if !runtime.deletable {
                candidate.risk = .reportOnly
                candidate.reason = "macOS manages this runtime."
            } else if let names = users[runtime.identifier] {
                candidate.risk = .reportOnly
                candidate.reason = "Used by \(DeviceInventory.names(names)). Delete those simulators first if you want it gone."
            } else if (counts[runtime.runtimeIdentifier] ?? 0) > 1 {
                candidate.reason = "A second copy of \(name). Your simulators run on the other one."
            } else {
                candidate.reason = "No simulator uses it. Xcode can download it again under Settings, Components."
            }
            return candidate
        }
    }

    private func virtualDevices(_ target: CleanupTarget, context: Context) -> [ScanCandidate] {
        DeviceInventory.virtualDevices(home: home).map { device in
            var candidate = ScanCandidate(path: device.folder, target: target)
            candidate.title = device.name.replacingOccurrences(of: "_", with: " ")
            candidate.category = "Android emulator"
            candidate.action = .androidVirtualDevice(ini: device.ini)
            candidate.heldBy = context.running.isEmulatorRunning(device.name) ? "Emulator" : nil
            if let image = device.systemImage {
                candidate.reason = "Emulator with its installed apps and data. Runs \(DeviceInventory.imageTitle(image))."
            }
            return candidate
        }
    }

    private func systemImages(_ target: CleanupTarget) -> [ScanCandidate] {
        let sdk = CleanupTarget.androidSDK(home: home)
        let images = DeviceInventory.systemImages(sdk: sdk)
        let users = DeviceInventory.imageUsers(images, devices: DeviceInventory.virtualDevices(home: home))
        return images.map { image in
            var candidate = ScanCandidate(path: sdk + "/" + image, target: target)
            candidate.title = DeviceInventory.imageTitle(image)
            if let names = users[image] {
                candidate.risk = .reportOnly
                candidate.reason = "Used by \(DeviceInventory.names(names.map { $0.replacingOccurrences(of: "_", with: " ") }))."
            } else {
                candidate.dormantAfterDays = 0
                candidate.reason = "No emulator uses it. Android Studio can download it again."
            }
            return candidate
        }
    }

    // MARK: Search

    private func search(root: String, patterns: [String], maxDepth: Int, pruneDependencies: Bool) -> [String] {
        guard isDirectory(root) else { return [] }
        var skips: [[String]] = []
        if root == home {
            for folder in ["Library", ".Trash", "Applications", "Pictures", "Music", "Movies"] {
                skips.append(["-path", root + "/" + folder])
            }
        }
        for name in Self.alwaysSkipped { skips.append(["-name", name]) }
        if pruneDependencies { skips.append(["-name", "node_modules"]) }

        var args = [root, "-maxdepth", String(maxDepth), "("]
        for (index, skip) in skips.enumerated() {
            if index > 0 { args.append("-o") }
            args += skip
        }
        args += [")", "-prune", "-o", "-type", "d", "("]
        for (index, pattern) in patterns.enumerated() {
            if index > 0 { args.append("-o") }
            args += pattern.contains("/") ? ["-path", "*/" + pattern] : ["-name", pattern]
        }
        args += [")", "-print", "-prune"]

        guard let output = Shell.run("/usr/bin/find", args, timeout: 300) else { return [] }
        return output.split(separator: "\n").map(String.init).filter { !$0.isEmpty }
    }

    private func isDirectory(_ path: String) -> Bool {
        var isDir: ObjCBool = false
        return fileManager.fileExists(atPath: path, isDirectory: &isDir) && isDir.boolValue
    }

    // MARK: Measurement

    nonisolated private func measure(_ batch: [ScanCandidate], context: Context) -> [CleanupItem] {
        guard !batch.isEmpty else { return [] }
        var sizes: [String: UInt64] = [:]
        let unsized = batch.filter { $0.knownSize == nil }.map(\.path)
        if !unsized.isEmpty, let output = Shell.run("/usr/bin/du", ["-sk", "-x"] + unsized, timeout: 300) {
            for line in output.split(separator: "\n") {
                guard let tab = line.firstIndex(of: "\t") else { continue }
                guard let kb = UInt64(line[line.startIndex..<tab]) else { continue }
                sizes[String(line[line.index(after: tab)...])] = kb * 1024
            }
        }

        return batch.compactMap { candidate in
            guard let size = candidate.knownSize ?? sizes[candidate.path], size >= 1_048_576 else { return nil }
            let target = candidate.target
            let risk = candidate.effectiveRisk
            let reason = candidate.reason ?? target.reason
            let offer = candidate.isPathAction
                ? guardrail.offer(risk, reason: reason, for: candidate.path)
                : (risk: risk, reason: reason)

            let projectRoot = target.guardAgainstLiveProjects ? candidate.projectRoot : nil
            let patterns = candidate.holdPatterns.isEmpty ? target.heldWhileRunning : candidate.holdPatterns
            let heldBy = candidate.heldBy
                ?? projectRoot.flatMap { Probes.holder(of: $0, in: context.live) }
                ?? context.running.holder(matching: patterns)

            return CleanupItem(
                path: candidate.path,
                title: candidate.title ?? displayTitle(for: candidate),
                category: candidate.category ?? target.category,
                risk: offer.risk,
                reason: offer.reason,
                sizeBytes: size,
                heldBy: heldBy,
                lastTouched: candidate.lastTouched ?? lastTouched(candidate.path),
                projectRoot: projectRoot,
                group: target.group,
                action: candidate.action,
                note: candidate.note ?? note(for: candidate),
                projectActive: projectRoot.map { context.activity.isActive($0) },
                dormantAfterDays: candidate.dormantAfterDays ?? target.dormantAfterDays,
                holdPatterns: patterns
            )
        }
    }

    nonisolated private func note(for candidate: ScanCandidate) -> String? {
        if (candidate.path as NSString).lastPathComponent == "node_modules",
           FileManager.default.fileExists(atPath: candidate.path + "/.pnpm") {
            return "Mostly linked from the pnpm store, so the space you get back can be a lot smaller."
        }
        return nil
    }

    /// A folder's own date only moves when its direct entries change, so the
    /// newest of it and its children is a better read on when it was last used.
    nonisolated private func lastTouched(_ path: String) -> Date? {
        let manager = FileManager.default
        let modified = { (path: String) in
            (try? manager.attributesOfItem(atPath: path))?[.modificationDate] as? Date
        }
        var newest = modified(path)
        for name in (try? manager.contentsOfDirectory(atPath: path)) ?? [] {
            guard let date = modified(path + "/" + name) else { continue }
            if newest.map({ date > $0 }) ?? true { newest = date }
        }
        return newest
    }

    nonisolated private func displayTitle(for candidate: ScanCandidate) -> String {
        switch candidate.target.shape {
        case .directory, .file, .inventory:
            return candidate.target.title
        case .children, .nested, .namedChildren, .olderVersions:
            return (candidate.path as NSString).lastPathComponent
        case .search:
            let leaf = candidate.path
                .replacingOccurrences(of: (candidate.projectRoot ?? "") + "/", with: "")
            return "\(projectLabel(candidate.projectRoot)) · \(leaf)"
        }
    }

    /// Two projects can both end in `admin`, so a single folder name is not enough
    /// to tell their caches apart. Keep the parent when there is one.
    nonisolated private func projectLabel(_ projectRoot: String?) -> String {
        guard let projectRoot else { return "project" }
        let relative = projectRoot.hasPrefix(home + "/")
            ? String(projectRoot.dropFirst(home.count + 1)) : projectRoot
        let parts = relative.split(separator: "/").map(String.init)
        guard !parts.isEmpty else { return "project" }
        return parts.suffix(2).joined(separator: "/")
    }
}
