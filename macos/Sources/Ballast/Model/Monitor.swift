import AppKit
import Foundation
import Observation
import os

@MainActor
@Observable
final class Monitor {
    // MARK: Memory state
    var vm: Probes.VMSample?
    var swap: Probes.SwapSample?
    var pressure: Probes.Pressure = .normal
    var disk: Probes.DiskSample?
    var groups: [AppGroup] = []
    /// Named tools from the last sample: agents, MCP servers, language servers.
    var tools: ToolReport = .empty
    /// Each editor window or terminal with its agents and language servers, as shown.
    var toolWindowLines: [(window: ToolWindow, lines: [ToolLine])] = []
    /// Running apps from the heavy-apps sheet, biggest first.
    var heavyApps: [HeavyApps.Running] = []
    private var toolActivity = ToolActivity()
    var advice: [Advice] = []
    var lastSampledAt: Date?
    var approximateCount = 0
    var battery: BatteryReading?
    var batteryHistory = BatteryHistory()
    var lowPowerMode = ProcessInfo.processInfo.isLowPowerModeEnabled
    let appsModel = AppsModel()
    let analyzeModel = AnalyzeModel()

    // MARK: Storage state
    var storageItems: [CleanupItem] = []
    var selection: Set<String> = []
    var scanProgress: ScanProgress?
    var isScanning = false {
        didSet { if isScanning != oldValue { headsUp?.sync() } }
    }
    var isCleaning = false {
        didSet { if isCleaning != oldValue { headsUp?.sync() } }
    }
    var lastScanAt: Date? {
        didSet { UserDefaults.standard.set(lastScanAt, forKey: "lastScanAt") }
    }
    var lastReport: CleanReport?
    var statusLine: String?
    var lastQuitOutcome: String?
    /// Whole-machine CPU use between the last two samples, 0 to 1.
    var cpuUsage: Double?
    /// Load average and thermal state from the last sample.
    var load: LoadReading?
    /// Compressor and swap traffic over the last minute.
    var churn: ChurnRate?
    /// Snapshots saved when the Mac got into trouble.
    var spikeCount = SpikeRecorder.count()
    private var churnTracker = ChurnTracker()
    private var spikeRecorder = SpikeRecorder()
    private var previousTicks: Probes.CPUTicks?
    /// Held here rather than read from `SMAppService` in each view, because the
    /// service is not observable and a toggle bound to it never redraws.
    var loginStatus: LoginItem.Status = LoginItem.status

    // MARK: Over time
    var history = MemoryHistory()
    var journal: PressureJournal
    var diskHistory: DiskHistory
    var wins: Wins
    var toast: Toast?
    var isMakingRoom = false
    var busyApps: Set<String> = []
    private var journalSavedAt = Date.distantPast
    private var historySavedAt = Date.distantPast
    private var toastTask: Task<Void, Never>?

    struct Toast: Identifiable, Equatable {
        enum Tone { case good, bad, neutral }
        let id = UUID()
        var message: String
        var tone: Tone
    }

    let prefs: Preferences
    private let ledger: Ledger

    init(prefs: Preferences = Preferences()) {
        self.prefs = prefs
        updater = Updater(prefs: prefs)
        ledger = Ledger(defaults: prefs.defaults)
        var journal = ledger.journal()
        journal.closeDangling()
        self.journal = journal
        history = ledger.memoryHistory()
        diskHistory = ledger.diskHistory()
        wins = ledger.wins()
        lastScanAt = UserDefaults.standard.object(forKey: "lastScanAt") as? Date
        restoreLastScan()
    }

    let alerter = Alerter()
    let updater: Updater
    private let scanner = StorageScanner()
    private let cleaner = Cleaner()
    private(set) var growth = GrowthTracker()
    private var lastActive: [String: Date] = [:]
    private var previousCPU: [pid_t: (nanos: UInt64, at: Date)] = [:]
    private var loop: Task<Void, Never>?
    private let launchedAt = Date()
    private var scanTask: Task<Void, Never>?
    private(set) var headsUp: (any HeadsUpSurface)?
    private var headsUpStyle: Preferences.HeadsUpStyle?
    private var headsUpPolicy = HeadsUpPolicy()
    /// While set, pressure reads as warning so the heads-up can be previewed.
    private var previewUntil: Date?

    // MARK: Lifecycle

    /// Called at launch and again when the panel first appears, so it must only
    /// start the loop once.
    func start() {
        guard loop == nil else { return }
        applyLoginDefault()
        applyHeadsUpSettings()
        alerter.start { [weak self] name, processes in
            Task { @MainActor in await self?.quit(name: name, processes: processes) }
        }
        updater.onToast = { [weak self] message, isError in self?.show(message, tone: isError ? .bad : .good) }
        updater.onAnnounce = { [weak self] release in
            guard let self, self.prefs.notificationsEnabled else { return }
            self.alerter.post(
                title: "Ballast \(release.label) is ready",
                body: release.notes.isEmpty ? "Open Ballast to update." : "\(release.notes) Open Ballast to update.",
                subject: "update:\(release.label)",
                cooldown: .infinity
            )
        }
        updater.start()
        appsModel.onToast = { [weak self] message, tone in self?.show(message, tone: tone) }
        analyzeModel.onToast = { [weak self] message, tone in self?.show(message, tone: tone) }
        loop = Task { [weak self] in
            while !Task.isCancelled {
                await self?.refresh()
                let seconds = self?.prefs.refreshSeconds ?? 5
                try? await Task.sleep(for: .seconds(seconds))
            }
        }
    }

    func stop() {
        loop?.cancel()
        scanTask?.cancel()
    }

    // MARK: Sampling

    struct Sample: Sendable {
        var vm: Probes.VMSample
        var swap: Probes.SwapSample?
        var pressure: Probes.Pressure
        var disk: Probes.DiskSample?
        var cpu: Probes.CPUTicks?
        var processes: [Probes.RawProcess]
        var workingDirectories: [pid_t: String]
        var battery: BatteryReading?
        var load: (one: Double, five: Double, fifteen: Double)?
        var tools: ToolReport
        var toolWindows: [ToolWindow]
        var languageGaps: [LanguageGap]
        var at: Date
    }

    /// Project file checks and editor state change slowly, and reading them is
    /// not free, so they are kept between samples.
    private nonisolated static let toolCache = OSAllocatedUnfairLock(
        initialState: (fileChecks: [String: (at: Date, found: Bool?)](), editors: (at: Date.distantPast, workspaces: [OpenWorkspace]()))
    )

    nonisolated private static func toolWindows(_ tools: ToolReport, at now: Date) -> ([ToolWindow], [LanguageGap]) {
        guard !tools.copies.isEmpty else { return ([], []) }
        var folders: [pid_t: String] = [:]
        for copy in tools.copies {
            if let cwd = Probes.workingDirectory(copy.root.pid) { folders[copy.root.pid] = cwd }
        }
        var workspaces = toolCache.withLock { $0.editors.at.distance(to: now) < 30 ? $0.editors.workspaces : nil }
        if workspaces == nil {
            let fresh = EditorState.read()
            toolCache.withLock { $0.editors = (now, fresh) }
            workspaces = fresh
        }
        let windows = ToolWindows.build(tools, workingDirectories: folders, workspaces: workspaces ?? [])
        let gaps = ToolWindows.languageGaps(windows) { root, patterns in
            let key = root + "|" + patterns.joined(separator: ",")
            if let known = toolCache.withLock({ $0.fileChecks[key] }), known.at.distance(to: now) < 600 { return known.found }
            let found = ToolWindows.hasFiles(root, patterns)
            toolCache.withLock { $0.fileChecks[key] = (now, found) }
            return found
        }
        return (windows, gaps)
    }

    /// Reading 1,400 processes means as many `proc_pidpath` and `proc_pid_rusage`
    /// calls, so it runs off the main thread and hands back a plain value.
    @concurrent
    nonisolated private static func collect() async -> Sample? {
        guard let vm = Probes.vmSample() else { return nil }
        let processes = Probes.processList()

        // Only command line tools need their working directory, and only the
        // sizeable ones, which keeps this to a handful of extra calls.
        var directories: [pid_t: String] = [:]
        for process in processes where process.memoryBytes > 50 * 1_048_576 {
            let path = process.execPath ?? ""
            guard !path.contains(".app/") else { continue }
            if let cwd = Probes.workingDirectory(process.pid) { directories[process.pid] = cwd }
        }

        let now = Date()
        let tools = ToolFinder.find(processes)
        let (windows, gaps) = toolWindows(tools, at: now)

        return Sample(
            vm: vm,
            swap: Probes.swapSample(),
            pressure: Probes.pressure(),
            disk: Probes.diskSample(),
            cpu: Probes.cpuTicks(),
            processes: processes,
            workingDirectories: directories,
            battery: BatteryProbe.read(),
            load: Probes.loadAverage(),
            tools: tools,
            toolWindows: windows,
            languageGaps: gaps,
            at: now
        )
    }

    func refresh() async {
        guard let sample = await Self.collect() else { return }

        vm = sample.vm
        swap = sample.swap
        pressure = (previewUntil.map { sample.at < $0 } ?? false) ? .warning : sample.pressure
        disk = sample.disk
        lastSampledAt = sample.at
        battery = sample.battery
        lowPowerMode = ProcessInfo.processInfo.isLowPowerModeEnabled
        if let reading = sample.battery { batteryHistory.record(reading, at: sample.at) }
        if let ticks = sample.cpu {
            if let previous = previousTicks { cpuUsage = ticks.usage(since: previous) ?? cpuUsage }
            previousTicks = ticks
        }

        let cpu = cpuPercents(sample)
        let workspace = NSWorkspace.shared
        var runningApps: [String: NSRunningApplication] = [:]
        for app in workspace.runningApplications {
            guard let path = app.bundleURL?.resolvingSymlinksInPath().path else { continue }
            runningApps[path] = app
        }
        let frontmost = workspace.frontmostApplication?.bundleURL?.resolvingSymlinksInPath().path

        groups = Grouping.build(
            from: sample.processes,
            cpuPercents: cpu,
            workingDirectories: sample.workingDirectories,
            runningApps: runningApps,
            frontmostBundlePath: frontmost
        )
        approximateCount = groups.filter(\.isApproximate).count
        heavyApps = HeavyApps.running(in: groups)
        tools = sample.tools
        churnTracker.record(sample.vm, at: sample.at)
        churn = churnTracker.rate
        load = sample.load.map {
            LoadReading(one: $0.one, five: $0.five, cores: ProcessInfo.processInfo.activeProcessorCount,
                        thermal: ProcessInfo.processInfo.thermalState)
        }
        toolActivity.record(sample.tools.copies, at: sample.at)
        let idleAfter = prefs.idleMinutes * 60
        toolWindowLines = sample.toolWindows
            .filter { $0.tools.contains { [ToolKind.agent, ToolKind.languageServer, ToolKind.mcp].contains($0.kind) } }
            .map { window in
                (window, ToolLines.lines(
                    for: window, gaps: sample.languageGaps,
                    idleFor: { [toolActivity] in toolActivity.idleFor($0, at: sample.at) }, idleAfter: idleAfter
                ))
            }

        for group in groups where group.isFrontmost { lastActive[group.id] = sample.at }
        growth.record(groups, at: sample.at)
        recordTimeline(sample)

        advice = Advisor.advise(
            AdvisorInput(
                vm: sample.vm,
                swap: sample.swap,
                pressure: sample.pressure,
                disk: sample.disk,
                groups: groups,
                growth: growth,
                lastActive: lastActive,
                reclaimableStorage: reclaimableBytes > 0 ? reclaimableBytes : nil,
                diskForecast: diskForecast,
                tools: tools,
                churn: churn
            ),
            prefs: prefs,
            now: sample.at
        )
        recordSpike(sample)

        updateHeadsUp(at: sample.at)
        notify()
        await maybeAutoScan()
    }

    /// Saves a snapshot when pressure, load, heat or churn spike, at most every 15 minutes.
    private func recordSpike(_ sample: Sample) {
        let reasons = SpikeRecorder.reasons(pressure: sample.pressure, load: load, churn: churn)
        guard spikeRecorder.shouldSave(reasons: reasons, at: sample.at) else { return }
        let snapshot = SpikeSnapshot(
            at: sample.at,
            reasons: reasons,
            pressure: String(describing: sample.pressure),
            load1: load?.one,
            thermal: load?.thermalLabel,
            usedBytes: sample.vm.usedBytes,
            totalBytes: sample.vm.totalBytes,
            wiredBytes: sample.vm.wiredBytes,
            compressedBytes: sample.vm.compressedBytes,
            swapUsedBytes: sample.swap?.used,
            decompressBytesPerSecond: churn?.decompressBytesPerSecond,
            swapInBytesPerSecond: churn?.swapInBytesPerSecond,
            apps: groups.prefix(40).map { .init(name: $0.name, memoryBytes: $0.memoryBytes, cpuPercent: $0.cpuPercent, processes: $0.processCount) },
            tools: toolWindowLines.flatMap { entry in
                entry.lines.map { .init(window: ToolLines.title(entry.window), name: $0.name, detail: $0.detail, memoryBytes: $0.memoryBytes) }
            }
        )
        Task.detached(priority: .utility) {
            SpikeRecorder.save(snapshot)
            let count = SpikeRecorder.count()
            await MainActor.run { self.spikeCount = count }
        }
    }

    private func recordTimeline(_ sample: Sample) {
        let used = sample.vm.totalBytes == 0
            ? 0 : min(Double(sample.vm.usedBytes) / Double(sample.vm.totalBytes), 1)
        history.record(.init(
            at: sample.at, usedFraction: used, pressure: sample.pressure,
            swapBytes: sample.swap?.used ?? 0, cpu: cpuUsage
        ))
        // Saved once a minute, so a relaunch keeps the chart.
        if sample.at.timeIntervalSince(historySavedAt) > 60 {
            ledger.save(history)
            historySavedAt = sample.at
        }

        let culprits = groups
            .filter { !Grouping.isEssential($0) }
            .prefix(3)
            .map { PressureEpisode.Culprit(name: $0.name, bundlePath: $0.bundlePath, bytes: $0.memoryBytes) }
        let changed = journal.observe(sample.pressure, usedFraction: used, culprits: Array(culprits), at: sample.at)
        let stale = journal.open != nil && sample.at.timeIntervalSince(journalSavedAt) > 60
        if changed || stale {
            ledger.save(journal)
            journalSavedAt = sample.at
        }

        if let disk = sample.disk, diskHistory.record(available: disk.available, at: sample.at) {
            ledger.save(diskHistory)
        }
    }

    var diskForecast: DiskHistory.Forecast? {
        diskHistory.forecast(now: Date(), floor: 2 * 1_073_741_824)
    }

    var recentPressure: PressureJournal.Summary? {
        let now = Date()
        return journal.summary(since: now.addingTimeInterval(-86_400), now: now)
    }

    func show(_ message: String, tone: Toast.Tone = .neutral) {
        toast = Toast(message: message, tone: tone)
        toastTask?.cancel()
        toastTask = Task { [weak self] in
            try? await Task.sleep(for: .seconds(6))
            guard !Task.isCancelled else { return }
            self?.toast = nil
        }
    }

    func dismissToast() {
        toastTask?.cancel()
        toast = nil
    }

    private func cpuPercents(_ sample: Sample) -> [pid_t: Double] {
        var out: [pid_t: Double] = [:]
        var next: [pid_t: (nanos: UInt64, at: Date)] = [:]

        for process in sample.processes {
            guard let nanos = process.cpuNanos else { continue }
            next[process.pid] = (nanos, sample.at)
            guard let previous = previousCPU[process.pid] else { continue }
            let elapsed = sample.at.timeIntervalSince(previous.at)
            guard elapsed > 0.5, nanos >= previous.nanos else { continue }
            let used = Double(nanos - previous.nanos) / 1_000_000_000
            out[process.pid] = used / elapsed * 100
        }
        previousCPU = next
        return out
    }

    /// Only the single most useful alert goes out per refresh. Firing one per
    /// piece of advice would mean four banners the moment pressure rises.
    private func notify() {
        guard prefs.notificationsEnabled, headsUp?.isVisible != true else { return }

        // Under pressure the heads-up card carries the memory story, so banners
        // are left for disk space.
        let cardOwnsMemory = prefs.headsUpEnabled && pressure > .normal
        let urgent = advice.filter {
            $0.severity >= .warning && (!cardOwnsMemory || $0.action == .openStorage)
        }
        guard let top = urgent.first(where: { if case .quit = $0.action { true } else { false } })
            ?? urgent.first
        else { return }

        var quit: (name: String, processes: [ProcessRef])?
        if case .quit(let name, let processes) = top.action { quit = (name, processes) }

        alerter.post(
            title: top.headline,
            body: top.detail,
            subject: top.id,
            cooldown: prefs.cooldownMinutes * 60,
            quit: quit
        )
    }

    // MARK: Heads-up

    private func updateHeadsUp(at now: Date) {
        guard let headsUp else { return }
        headsUp.sync()
        guard prefs.headsUpEnabled else {
            if headsUp.isVisible { headsUp.close() }
            return
        }
        switch headsUpPolicy.observe(pressure, isVisible: headsUp.isVisible, now: now) {
        case .present: headsUp.present()
        case .recover: headsUp.closeSoon()
        case .none: if pressure > .normal { headsUp.cancelClose() }
        }
    }

    func dismissHeadsUp() {
        headsUpPolicy.dismissed(at: pressure, now: Date())
        headsUp?.close()
    }

    /// Builds the surface for the chosen look, swapping out the old one, and
    /// re-reads the island's options.
    func applyHeadsUpSettings() {
        if headsUpStyle != prefs.headsUpStyle {
            headsUp?.teardown()
            headsUpStyle = prefs.headsUpStyle
            headsUp = prefs.headsUpStyle == .island
                ? IslandController(monitor: self)
                : HeadsUpController(monitor: self)
        }
        (headsUp as? IslandController)?.position()
        headsUp?.sync()
    }

    /// Shows the heads-up as if memory were getting cooked, for eight seconds.
    func previewHeadsUp() {
        applyHeadsUpSettings()
        previewUntil = Date().addingTimeInterval(8)
        pressure = .warning
        headsUp?.present()
        Task { [weak self] in
            try? await Task.sleep(for: .seconds(8.5))
            guard let self, let until = self.previewUntil, Date() >= until else { return }
            self.previewUntil = nil
            await self.refresh()
        }
    }

    func snoozeHeadsUp() {
        headsUpPolicy.snooze(for: 3600, now: Date())
        headsUp?.close()
    }

    // MARK: Derived values

    var usedFraction: Double {
        guard let vm, vm.totalBytes > 0 else { return 0 }
        return min(Double(vm.usedBytes) / Double(vm.totalBytes), 1)
    }

    var menuBarLabel: String? {
        guard prefs.menuBarStyle == .percent, vm != nil else { return nil }
        return Fmt.percent(usedFraction)
    }

    var reclaimableBytes: UInt64 {
        storageItems.filter(\.isSelectable).reduce(0) { $0 + $1.sizeBytes }
    }

    var selectedBytes: UInt64 {
        storageItems.filter { selection.contains($0.id) }.reduce(0) { $0 + $1.sizeBytes }
    }

    var protectedItems: [CleanupItem] { storageItems.filter(\.isProtected) }

    /// Most of the 1,400 running processes are small system daemons. Listing every
    /// one turns the panel into noise, so only groups worth acting on are shown.
    var listedGroups: [AppGroup] {
        groups.filter { $0.memoryBytes >= 50 * 1_048_576 }
    }

    // MARK: Actions

    /// Memory held by the groups these exact processes belong to. Matching on
    /// the start time as well keeps a reused pid from counting another app.
    private func footprint(of processes: [ProcessRef]) -> UInt64 {
        let wanted = Set(processes)
        return groups.filter { !wanted.isDisjoint(with: $0.processes) }.reduce(0) { $0 + $1.memoryBytes }
    }

    func quit(name: String, processes: [ProcessRef]) async {
        guard !busyApps.contains(name) else { return }
        busyApps.insert(name)
        defer { busyApps.remove(name) }
        let holding = footprint(of: processes)
        show("Asking \(name) to dip…")
        let outcome = await Quitter.quit(name: name, processes: processes)
        lastQuitOutcome = outcome.summary
        alerter.resetCooldown(for: "quit:\(name)")
        if outcome.alreadyGone == outcome.requested {
            show(outcome.summary)
        } else if outcome.stillRunning == 0 {
            wins.addQuit(freed: holding, at: Date())
            ledger.save(wins)
            show(holding > 0 ? "\(outcome.summary) Got back \(Fmt.bytes(holding))." : outcome.summary, tone: .good)
        } else {
            show(outcome.summary, tone: .bad)
        }
        await refresh()
    }

    func relaunch(name: String, processes: [ProcessRef], bundlePath: String) async {
        guard !busyApps.contains(name) else { return }
        busyApps.insert(name)
        defer { busyApps.remove(name) }
        let holding = footprint(of: processes)
        show("Restarting \(name)…")
        let outcome = await Quitter.quit(name: name, processes: processes)
        guard outcome.stillRunning == 0 else {
            show(outcome.summary, tone: .bad)
            await refresh()
            return
        }
        let configuration = NSWorkspace.OpenConfiguration()
        configuration.activates = false
        _ = try? await NSWorkspace.shared.openApplication(
            at: URL(fileURLWithPath: bundlePath), configuration: configuration
        )
        alerter.resetCooldown(for: "quit:\(name)")
        show("\(name) restarted fresh. It was holding \(Fmt.bytes(holding)).", tone: .good)
        try? await Task.sleep(for: .seconds(8))
        await refresh()
        let now = groups.filter { $0.bundlePath == bundlePath }.reduce(0) { $0 + $1.memoryBytes }
        wins.addQuit(freed: holding > now ? holding - now : 0, at: Date())
        ledger.save(wins)
    }

    var roomTargets: [Advice] {
        advice.filter { $0.appTarget != nil && !$0.holdsLiveState }
    }

    var roomBytes: UInt64 { roomTargets.reduce(0) { $0 + $1.reclaimBytes } }

    func makeRoom() async {
        let targets = roomTargets.compactMap(\.appTarget)
        guard !isMakingRoom, !targets.isEmpty else { return }
        isMakingRoom = true
        defer { isMakingRoom = false }
        let usedBefore = vm?.usedBytes ?? 0
        let holding = targets.map { (name: $0.name, bytes: footprint(of: $0.processes)) }
        show("Clearing out \(targets.map(\.name).formatted(.list(type: .and)))…")
        busyApps.formUnion(targets.map(\.name))
        defer { busyApps.subtract(targets.map(\.name)) }

        let outcomes = await withTaskGroup(of: QuitOutcome.self) { group in
            for target in targets {
                group.addTask { await Quitter.quit(name: target.name, processes: target.processes) }
            }
            var all: [QuitOutcome] = []
            for await outcome in group { all.append(outcome) }
            return all
        }

        let gone = outcomes.filter { $0.stillRunning == 0 }.map(\.name)
        let freed = holding.filter { gone.contains($0.name) }.reduce(0) { $0 + $1.bytes }
        for name in gone { alerter.resetCooldown(for: "quit:\(name)") }
        if !gone.isEmpty {
            wins.addQuit(freed: freed, apps: gone.count, at: Date())
            ledger.save(wins)
        }
        await refresh()
        let usedAfter = vm?.usedBytes ?? usedBefore
        let measured = usedBefore > usedAfter ? usedBefore - usedAfter : 0
        let stubborn = outcomes.filter { $0.stillRunning > 0 }.map(\.name)
        var line = gone.isEmpty
            ? "Nobody left."
            : "Made room. Got back \(Fmt.bytes(max(freed, measured))) from \(gone.count) app\(gone.count == 1 ? "" : "s")."
        if !stubborn.isEmpty { line += " \(stubborn.formatted(.list(type: .and))) wouldn't leave." }
        show(line, tone: stubborn.isEmpty ? .good : .bad)
    }

    func setIgnored(_ name: String, _ ignored: Bool) {
        prefs.setIgnored(name, ignored)
        if ignored { show("Won't suggest quitting \(name) again. Undo in Settings, Alerts.") }
        Task { await refresh() }
    }

    func scan() {
        guard !isScanning, !isCleaning else { return }
        let startedAt = Date()
        isScanning = true
        storageItems = []
        selection = []
        lastReport = nil
        scanProgress = ScanProgress(stage: "Starting", completed: 0, total: 0)

        scanTask = Task { [weak self] in
            guard let self else { return }
            await scanner.scan(
                includeDependencies: prefs.includeDependencyFolders,
                activeProjectDays: prefs.activeProjectDays,
                onProgress: { progress in
                    Task { @MainActor [weak self] in self?.scanProgress = progress }
                },
                onItems: { items in
                    Task { @MainActor [weak self] in self?.absorb(items) }
                }
            )
            await MainActor.run {
                guard self.isScanning else { return }
                self.isScanning = false
                self.scanProgress = nil
                self.lastScanAt = Date()
                ScanCache.save(self.storageItems)
                let elapsed = Fmt.duration(Date().timeIntervalSince(startedAt))
                self.statusLine = self.storageItems.isEmpty
                    ? "Your disk is clean, honestly. Checked in \(elapsed)."
                    : "Found \(self.storageItems.count) spots in \(elapsed). Biggest ones up top."
            }
        }
    }

    func cancelScan() {
        scanTask?.cancel()
        isScanning = false
        scanProgress = nil
        statusLine = "Scan stopped. These are only the spots measured so far."
    }

    private func absorb(_ items: [CleanupItem]) {
        let known = Set(storageItems.map(\.path))
        storageItems.append(contentsOf: items.filter { !known.contains($0.path) })
        storageItems.sort { $0.sizeBytes > $1.sizeBytes }
        let now = Date()
        for item in items where item.isDefaultPick(at: now) {
            selection.insert(item.id)
        }
    }

    private func restoreLastScan() {
        storageItems = ScanCache.load().sorted { $0.sizeBytes > $1.sizeBytes }
        let now = Date()
        selection = Set(storageItems.filter { $0.isDefaultPick(at: now) }.map(\.id))
        if !storageItems.isEmpty, let lastScanAt {
            statusLine = "From your last scan \(Fmt.duration(now.timeIntervalSince(lastScanAt))) ago. Rescan for fresh numbers."
        }
    }

    func toggle(_ item: CleanupItem) {
        guard item.isSelectable else { return }
        if selection.contains(item.id) { selection.remove(item.id) } else { selection.insert(item.id) }
    }

    /// Safe caches plus rebuildable ones nobody has touched in a month, skipping
    /// anything an app wrote to in the last few minutes.
    func smartPick() {
        smartPick(in: storageItems)
    }

    func smartPick(in items: [CleanupItem]) {
        let now = Date()
        let picks = items.filter { $0.isSmartPick(at: now) }
        selection.subtract(items.map(\.id))
        selection.formUnion(picks.map(\.id))
        let dormant = picks.filter { $0.risk == .review }.count
        let skippedActive = items.filter { $0.isSelectable && $0.projectActive == true }.count
        var line = picks.isEmpty
            ? "Nothing's safe to auto pick rn. Tick what you want by hand."
            : dormant > 0
                ? "Picked the safe stuff plus \(dormant) rebuildable thing\(dormant == 1 ? "" : "s") nobody's touched in a while."
                : "Picked the safe stuff. Nothing else has been sitting long enough."
        if skippedActive > 0 {
            line += " Left \(skippedActive) alone in projects you worked on lately."
        }
        statusLine = line
    }

    func pickSafe(in items: [CleanupItem]) {
        let now = Date()
        selection.subtract(items.map(\.id))
        selection.formUnion(items.filter { $0.isDefaultPick(at: now) }.map(\.id))
    }

    func clearSelection() { selection = [] }

    func clearSelection(in items: [CleanupItem]) {
        selection.subtract(items.map(\.id))
    }

    func showStorageWindow() {
        StorageWindowController.shared.show(monitor: self)
    }

    func clean() async {
        guard !isCleaning else { return }
        let chosen = storageItems.filter { selection.contains($0.id) }
        guard !chosen.isEmpty else { return }

        isCleaning = true
        scanProgress = ScanProgress(stage: "Starting", completed: 0, total: chosen.count)

        let report = await cleaner.clean(chosen) { progress in
            Task { @MainActor [weak self] in self?.scanProgress = progress }
        }

        lastReport = report
        let deleted = report.freedBytes - min(report.trashedBytes, report.freedBytes)
        wins.addClean(freed: deleted, at: Date())
        ledger.save(wins)
        storageItems.removeAll { item in
            selection.contains(item.id) && !report.failures.contains { $0.path == item.path }
        }
        if report.trashedBytes > 0 { growTrash(by: report.trashedBytes) }
        selection = []
        isCleaning = false
        scanProgress = nil
        statusLine = report.trashedBytes > 0
            ? "\(Fmt.bytes(report.trashedBytes)) is chilling in the Trash and still takes space. Empty it when you're sure."
            : report.summary
        disk = Probes.diskSample()
        ScanCache.save(storageItems)
    }

    /// Rebuildable items go to the Trash, so the space only comes back once it
    /// is emptied. Keep the Trash row honest about that.
    private func growTrash(by bytes: UInt64) {
        let path = NSHomeDirectory() + "/.Trash"
        if let index = storageItems.firstIndex(where: { $0.path == path }) {
            storageItems[index].sizeBytes += bytes
            storageItems[index].lastTouched = Date()
        } else if let target = CleanupTarget.all(home: NSHomeDirectory()).first(where: {
            if case .directory(path) = $0.shape { true } else { false }
        }) {
            storageItems.append(CleanupItem(
                path: path, title: target.title, category: target.category, risk: target.risk,
                reason: target.reason, sizeBytes: bytes, lastTouched: Date(), group: target.group
            ))
        }
        storageItems.sort { $0.sizeBytes > $1.sizeBytes }
    }

    // MARK: Scheduled upkeep

    /// A scan reads a lot of disk, so it never runs in the first few minutes
    /// after launch and otherwise keeps to the chosen interval across restarts.
    private func maybeAutoScan() async {
        guard prefs.autoScanEnabled, !isScanning, !isCleaning else { return }
        guard Date().timeIntervalSince(launchedAt) > 300 else { return }
        if let last = lastScanAt, Date().timeIntervalSince(last) < prefs.autoScanHours * 3600 { return }
        scan()
    }

    func revealInFinder(_ path: String) {
        NSWorkspace.shared.selectFile(path, inFileViewerRootedAtPath: (path as NSString).deletingLastPathComponent)
    }

    /// Start at login is on by default. It is switched on once, the first time
    /// Ballast runs from an Applications folder, so turning it off later sticks
    /// and a build run from elsewhere never registers itself.
    private func applyLoginDefault() {
        let key = "startAtLoginDefaultApplied"
        let defaults = UserDefaults.standard
        guard !defaults.bool(forKey: key), LoginItem.isInstalledCopy else { return }
        defaults.set(true, forKey: key)
        if LoginItem.status == .off { setStartAtLogin(true) }
    }

    func setStartAtLogin(_ enabled: Bool) {
        LoginItem.setEnabled(enabled)
        refreshLoginStatus()
    }

    /// Re-reads the status, which can change in System Settings while Ballast runs.
    func refreshLoginStatus() {
        let status = LoginItem.status
        if loginStatus != status { loginStatus = status }
    }

    func openActivityMonitor() {
        let url = URL(fileURLWithPath: "/System/Applications/Utilities/Activity Monitor.app")
        NSWorkspace.shared.openApplication(at: url, configuration: NSWorkspace.OpenConfiguration())
    }
}
