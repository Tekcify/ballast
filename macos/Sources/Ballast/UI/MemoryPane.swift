import SwiftUI

struct MemoryPane: View {
    @Bindable var monitor: Monitor
    var openStorage: () -> Void
    @Binding var query: String
    var searchFocus: FocusState<Bool>.Binding

    @State private var confirmingRoom = false
    @State private var showAll = false
    @State private var showDay = false
    /// The coding-tool window showing its tools, one at a time.
    @State private var openToolWindow: AnyHashable?
    @State private var toolHover: Task<Void, Never>?
    /// Checkup lines the running heavy apps refer to, such as Docker's cap.
    @State private var checkupItems: [CheckItem] = []
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Environment(\.staticRender) private var staticRender

    private static let collapsedCount = 10

    /// The summary (number, meter, stat cards) is pinned above this by PanelView.
    /// Below it each section's header sticks while you scroll through that section.
    /// A plain stack, built once: a lazy one guessed the height of sections it
    /// hadn't built and rebuilt them on the way back, and both showed as bumps.
    var body: some View {
        VStack(alignment: .leading, spacing: 0) { sections }
    }

    @ViewBuilder private var sections: some View {
            if let vm = monitor.vm {
                history(vm)
                    .padding(.bottom, SectionGap.height)
            }
            if !monitor.advice.isEmpty {
                StickySection { adviceHeader } content: { adviceBody.sectionEnd() }
            }
            if let day = monitor.recentPressure {
                StickySection { dayHeader } content: { dayBody(day).sectionEnd() }
            }
            StickySection {
                SectionHeader(title: "Who's eating RAM") { FilterField(text: $query, focus: searchFocus) }
            } content: {
                appListBody.sectionEnd(last: heavyEntries.isEmpty)
            }
            if !heavyEntries.isEmpty {
                StickySection { SectionHeader("Heavy apps") } content: { heavyBody }
            }
    }

    // MARK: Coding tools

    /// Agents, MCP servers and language servers, by the editor window that runs them.
    /// A row in Heavy apps: a running app from the heavy-apps sheet, or an editor
    /// window with its coding tools.
    private enum HeavyEntry: Identifiable {
        case app(HeavyApps.Running)
        case window(ToolWindow, [ToolLine])

        var id: AnyHashable {
            switch self {
            case .app(let running): AnyHashable("app:" + running.app.id)
            case .window(let window, _): AnyHashable(window.id)
            }
        }

        var memoryBytes: UInt64 {
            switch self {
            case .app(let running): running.group.memoryBytes
            case .window(let window, _): window.memoryBytes
            }
        }
    }

    /// Heavy apps and editor windows together, biggest first; only those using at
    /// least a gigabyte, so the section holds what is actually heavy.
    private var heavyEntries: [HeavyEntry] {
        (monitor.heavyApps.map { HeavyEntry.app($0) } + monitor.toolWindowLines.map { HeavyEntry.window($0.window, $0.lines) })
            .filter { $0.memoryBytes >= HeavyApps.floorBytes }
            .sorted { $0.memoryBytes > $1.memoryBytes }
    }

    /// Quitting an app row quits that app. An editor window can't be closed on its
    /// own from outside, so its row quits the editor, and asks first when that
    /// would close other windows too.
    private func quitTarget(_ entry: HeavyEntry) -> HeavyQuitTarget? {
        switch entry {
        case .app(let running):
            guard !Grouping.isEssential(running.group) else { return nil }
            return .init(name: running.group.name, processes: running.group.processes, confirm: nil)
        case .window(let window, _):
            guard let pid = window.hostProcess,
                  let group = monitor.groups.first(where: { $0.pids.contains(pid) }),
                  !Grouping.isEssential(group) else { return nil }
            let windows = monitor.toolWindowLines.filter { $0.window.host == window.host }.count
            let app = WindowCloser.appProcess(in: group.pids)
            return .init(name: group.name, processes: group.processes,
                         confirm: windows > 1 ? "Quits \(group.name) and all \(windows) of its windows" : nil,
                         window: app.flatMap { pid in window.title.map { (pid, $0) } })
        }
    }

    /// One line per app or window: what it is, what helps, memory. Resting on a row
    /// slides its detail down; one row is open at a time, and it stays open while
    /// the pointer is in the section. A click opens or closes it too.
    private var heavyBody: some View {
        VStack(spacing: 0) {
            ForEach(Array(heavyEntries.enumerated()), id: \.element.id) { index, entry in
                if index > 0 { Hairline() }
                let key = entry.id
                let open = staticRender || openToolWindow == key
                let hover: (Bool) -> Void = { inside in if inside { settleTools(open: key) } }
                let toggle = {
                    toolHover?.cancel()
                    animateTools { openToolWindow = openToolWindow == key ? nil : key }
                }
                switch entry {
                case .window(let window, let lines):
                    UnfoldRow(title: ToolLines.title(window), memoryBytes: window.memoryBytes, icon: nil,
                              open: open, hover: hover, toggle: toggle, quit: quitTarget(entry), monitor: monitor) {
                        toolGlance(lines, open: open)
                    } detail: {
                        ToolLinesDetail(lines: lines)
                    }
                case .app(let running):
                    let storage = storageFor(running.app)
                    let checks = checkupItems.filter { running.app.checkup.contains($0.id) && $0.passed != nil }
                    UnfoldRow(title: running.app.name, memoryBytes: running.group.memoryBytes, icon: running.group.bundlePath,
                              open: open, hover: hover, toggle: toggle, quit: quitTarget(entry), monitor: monitor) {
                        heavyGlance(running.app, storage: storage, checks: checks, open: open)
                    } detail: {
                        HeavyAppDetail(monitor: monitor, running: running, storage: storage, checks: checks,
                                       scanned: !monitor.storageItems.isEmpty, openStorage: openStorage)
                    }
                }
            }
        }
        .card()
        .onHover { inside in if !inside { settleTools(open: nil) } }
        .task(id: monitor.heavyApps.flatMap(\.app.checkup)) { await loadCheckup() }
    }

    /// The app's one-click caches as the last storage scan found them.
    private func storageFor(_ app: HeavyApp) -> [(title: String, bytes: UInt64)] {
        app.macStorage.compactMap { title in
            let items = monitor.storageItems.filter { $0.title == title }
            guard !items.isEmpty else { return nil }
            return (title, items.reduce(0) { $0 + $1.sizeBytes })
        }
        .filter { $0.bytes > 0 }
    }

    /// Checkup lines are read only when a running heavy app refers to one.
    private func loadCheckup() async {
        let wanted = Set(monitor.heavyApps.flatMap(\.app.checkup))
        guard !wanted.isEmpty else { return }
        let ram = ProcessInfo.processInfo.physicalMemory
        let cores = ProcessInfo.processInfo.activeProcessorCount
        let found = await Task.detached(priority: .utility) { Checkup.gather(ramBytes: ram, cores: cores) }.value
        checkupItems = found.filter { wanted.contains($0.id) }
    }

    /// "Media cache files 12 GB · 2 tips", with a Checkup line to fix in amber.
    private func heavyGlance(_ app: HeavyApp, storage: [(title: String, bytes: UInt64)], checks: [CheckItem], open: Bool) -> some View {
        var parts: [String] = []
        if let biggest = storage.max(by: { $0.bytes < $1.bytes }) {
            parts.append("\(biggest.title) \(Fmt.bytes(biggest.bytes))")
        }
        let tips = app.macTips.count
        if tips > 0 { parts.append(tips == 1 ? "1 tip" : "\(tips) tips") }
        let failing = checks.filter { $0.passed == false }.count
        return HStack(spacing: 0) {
            Text(parts.isEmpty ? app.field.capitalized : parts.joined(separator: " · ")).foregroundStyle(.secondary)
            if failing > 0 && !open {
                Text(" · ").foregroundStyle(.secondary)
                StatusGlyph(tint: Theme.warningText, size: 8).padding(.trailing, 3)
                Text("\(failing) to fix").foregroundStyle(.primary)
            }
        }
        .font(Theme.caption)
        .lineLimit(1)
    }

    /// Opens the rested-on window after a moment, or closes the open one after the
    /// pointer has left the section, so sweeping across rows doesn't flicker.
    private func settleTools(open key: AnyHashable?) {
        toolHover?.cancel()
        toolHover = Task { @MainActor in
            try? await Task.sleep(for: .milliseconds(key == nil ? 400 : 350))
            guard !Task.isCancelled, openToolWindow != key else { return }
            animateTools { openToolWindow = key }
        }
    }

    /// Eases out of the open and in to the close; no overshoot.
    private static let unfoldCurve = Animation.timingCurve(0.3, 0, 0.1, 1, duration: 0.36)

    private func animateTools(_ change: () -> Void) {
        if reduceMotion { change() } else { withAnimation(Self.unfoldCurve, change) }
    }

    /// "Claude Code, Pylance and 2 more · 1 needs a look". The amber count is a
    /// closed row's pointer to its detail; once open, the detail says it, so it goes.
    private func toolGlance(_ lines: [ToolLine], open: Bool) -> some View {
        let names = lines.map(\.name)
        let shown = names.count <= 2 ? names.formatted(.list(type: .and))
            : "\(names.prefix(2).joined(separator: ", ")) and \(names.count - 2) more"
        let flagged = lines.filter(\.isWarning).count
        return HStack(spacing: 0) {
            Text(shown).foregroundStyle(.secondary)
            if flagged > 0 && !open {
                Text(" · ").foregroundStyle(.secondary)
                StatusGlyph(tint: Theme.warningText, size: 8).padding(.trailing, 3)
                Text("\(flagged) \(flagged == 1 ? "needs" : "need") a look").foregroundStyle(.primary)
            }
        }
        .font(Theme.caption)
        .lineLimit(1)
    }

    // MARK: History

    /// The chart and legend: part of the summary, but they scroll so the pinned part stays short.
    private func history(_ vm: Probes.VMSample) -> some View {
        VStack(alignment: .leading, spacing: 10) {
            if monitor.history.isChartable {
                VStack(alignment: .leading, spacing: 4) {
                    HistoryChart(points: monitor.history.points)
                    HStack {
                        Text("Last \(Fmt.duration(monitor.history.span))")
                        Spacer(minLength: 4)
                        if let peak = monitor.history.peak {
                            Text("Peak \(Fmt.percent(peak.usedFraction)) at \(Fmt.shortTime(peak.at))")
                        }
                    }
                    .font(Theme.font(9.5, 460, tabular: true))
                    .foregroundStyle(.tertiary)
                }
            }
            if !monitor.history.isChartable {
                // Keeps the chart's place while the first readings come in.
                Text("Collecting readings for the chart…")
                    .font(Theme.font(9.5, 460))
                    .foregroundStyle(.tertiary)
                    .frame(maxWidth: .infinity, minHeight: 40, alignment: .center)
                    .background(RoundedRectangle(cornerRadius: 6, style: .continuous).fill(Theme.fill))
            }
            Legend(items: [
                (Theme.appMemory, "Apps", Fmt.bytes(vm.appBytes)),
                (Theme.wired, "Wired", Fmt.bytes(vm.wiredBytes)),
                (Theme.compressed, "Compressed", Fmt.bytes(vm.compressedBytes)),
                (Theme.cached.opacity(0.45), "Cached", Fmt.bytes(vm.cachedBytes)),
            ])
        }
    }

    // MARK: Advice

    private var adviceHeader: some View {
        SectionHeader(title: "The move") {
            if monitor.roomTargets.count >= 2, !confirmingRoom {
                QuietButton(
                    title: monitor.isMakingRoom ? "Making room…" : "Make room · \(Fmt.bytes(monitor.roomBytes))",
                    tint: Theme.critical
                ) { confirmingRoom = true }
                .disabled(monitor.isMakingRoom)
                .help("Quit every app suggested below at once")
            }
        }
    }

    private var adviceBody: some View {
        VStack(alignment: .leading, spacing: 10) {
            if confirmingRoom { roomConfirmation }
            VStack(spacing: 0) {
                ForEach(Array(monitor.advice.enumerated()), id: \.element.id) { index, item in
                    if index > 0 { Hairline() }
                    AdviceRow(advice: item, monitor: monitor, openStorage: openStorage)
                        .padding(.horizontal, 10)
                        .padding(.vertical, 8)
                }
            }
            .card()
        }
    }

    private var roomConfirmation: some View {
        let names = monitor.roomTargets.compactMap(\.appTarget?.name)
        return VStack(alignment: .leading, spacing: 8) {
            Text("Quit \(names.formatted(.list(type: .and)))?")
                .font(Theme.font(11.5, 560))
                .fixedSize(horizontal: false, vertical: true)
            Text("Each one gets asked nicely first, so it can save. An app that stays open, such as one asking you to save, is left open.")
                .font(Theme.caption)
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
            HStack(spacing: 8) {
                Spacer(minLength: 0)
                QuietButton(title: "Nah") { confirmingRoom = false }
                PrimaryButton(title: "Quit \(names.count) · \(Fmt.bytes(monitor.roomBytes))", tint: Theme.critical) {
                    confirmingRoom = false
                    Task { await monitor.makeRoom() }
                }
            }
        }
        .padding(10)
        .background(RoundedRectangle(cornerRadius: 7, style: .continuous).fill(Theme.critical.opacity(0.08)))
    }

    private var dayHeader: some View {
        Button { withAnimation(.easeOut(duration: 0.18)) { showDay.toggle() } } label: {
            HStack(alignment: .firstTextBaseline, spacing: 8) {
                Text("LAST 24 HOURS")
                    .font(Theme.sectionTitle)
                    .tracking(0.6)
                    .foregroundStyle(.secondary)
                Spacer(minLength: 4)
                Image(systemName: showDay ? "chevron.up" : "chevron.down")
                    .font(.system(size: 8, weight: .semibold))
                    .foregroundStyle(.tertiary)
            }
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityLabel(showDay ? "Hide the last day of pressure history" : "Show the last day of pressure history")
    }

    private func dayBody(_ day: PressureJournal.Summary) -> some View {
        VStack(alignment: .leading, spacing: 8) {
            Text(dayLine(day))
                .font(Theme.body)
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)

            if monitor.spikeCount > 0 {
                Button("\(monitor.spikeCount) saved \(monitor.spikeCount == 1 ? "snapshot" : "snapshots") of what was running") {
                    try? FileManager.default.createDirectory(at: SpikeRecorder.folder, withIntermediateDirectories: true)
                    NSWorkspace.shared.open(SpikeRecorder.folder)
                }
                .buttonStyle(.link)
                .font(Theme.caption)
            }

            if showDay || staticRender {
                VStack(spacing: 2) {
                    ForEach(recentEpisodes.reversed().prefix(6)) { episode in
                        EpisodeRow(episode: episode)
                    }
                }
            }
        }
    }

    private var recentEpisodes: [PressureEpisode] {
        let start = Date().addingTimeInterval(-86_400)
        return monitor.journal.episodes.filter { ($0.end ?? Date()) >= start }
    }

    private func dayLine(_ day: PressureJournal.Summary) -> String {
        let times = day.count == 1 ? "once" : day.count == 2 ? "twice" : "\(day.count) times"
        var line = "Got cooked \(times), \(Fmt.duration(day.total)) in total."
        if day.critical > 0 { line += " \(day.critical) went all the way." }
        if let suspect = day.usualSuspect {
            line += day.count == 1
                ? " \(suspect) was the heaviest app."
                : " Usual suspect: \(suspect), top of the list \(day.suspectCount) times."
        }
        return line
    }

    // MARK: Apps

    private var filteredGroups: [AppGroup] {
        let trimmed = query.trimmingCharacters(in: .whitespaces)
        guard !trimmed.isEmpty else { return monitor.listedGroups }
        return monitor.groups.filter {
            $0.name.localizedCaseInsensitiveContains(trimmed)
                || ($0.projectPath?.localizedCaseInsensitiveContains(trimmed) ?? false)
        }
    }

    private var appListBody: some View {
        let all = filteredGroups
        let searching = !query.trimmingCharacters(in: .whitespaces).isEmpty
        let visible = showAll || searching ? Array(all.prefix(60)) : Array(all.prefix(Self.collapsedCount))
        let largest = all.first?.memoryBytes ?? 1

        return VStack(alignment: .leading, spacing: 8) {
            if all.isEmpty {
                Text(searching ? "Nothing matches \u{201C}\(query)\u{201D}." : "Nothing to see yet.")
                    .font(Theme.body)
                    .foregroundStyle(.secondary)
                    .padding(.vertical, 4)
            } else {
                VStack(spacing: 0) {
                    ForEach(Array(visible.enumerated()), id: \.element.id) { index, group in
                        if index > 0 { Hairline() }
                        GroupRow(group: group, monitor: monitor, share: Double(group.memoryBytes) / Double(max(largest, 1)))
                    }
                }
                .card()
                if !searching, all.count > Self.collapsedCount {
                    Button { withAnimation(.easeOut(duration: 0.18)) { showAll.toggle() } } label: {
                        Text(showAll ? "Show top \(Self.collapsedCount)" : "Show all \(all.count) over 50 MB")
                            .font(Theme.caption)
                            .foregroundStyle(Theme.appMemory)
                            .padding(.horizontal, 6)
                    }
                    .buttonStyle(.plain)
                }
            }
        }
    }
}

private struct FilterField: View {
    @Binding var text: String
    var focus: FocusState<Bool>.Binding

    var body: some View {
        HStack(spacing: 4) {
            Image(systemName: "magnifyingglass")
                .font(.system(size: 9, weight: .medium))
                .foregroundStyle(.tertiary)
            TextField("Filter", text: $text)
                .textFieldStyle(.plain)
                .font(Theme.caption)
                .focused(focus)
                .onExitCommand { text = ""; focus.wrappedValue = false }
            if !text.isEmpty {
                Button { text = "" } label: {
                    Image(systemName: "xmark.circle.fill")
                        .font(.system(size: 9))
                        .foregroundStyle(.tertiary)
                }
                .buttonStyle(.plain)
                .accessibilityLabel("Clear filter")
            }
        }
        .padding(.horizontal, 6)
        .padding(.vertical, 3)
        .frame(width: 118)
        .background(RoundedRectangle(cornerRadius: 5, style: .continuous).fill(Theme.fill))
        .help("Filter apps (⌘F)")
    }
}

private struct AdviceRow: View {
    var advice: Advice
    var monitor: Monitor
    var openStorage: () -> Void

    var body: some View {
        HStack(alignment: .firstTextBaseline, spacing: 9) {
            Circle()
                .fill(Theme.severityColor(advice.severity))
                .frame(width: 6, height: 6)
                .alignmentGuide(.firstTextBaseline) { $0[.bottom] - 1 }

            VStack(alignment: .leading, spacing: 2) {
                Text(advice.headline)
                    .font(Theme.rowTitle)
                    .fixedSize(horizontal: false, vertical: true)
                Text(advice.detail)
                    .font(Theme.body)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }

            Spacer(minLength: 6)

            action
        }
    }

    @ViewBuilder
    private var action: some View {
        let busy = advice.appTarget.map { monitor.busyApps.contains($0.name) } ?? false
        switch advice.action {
        case .quit(let name, let processes):
            QuietButton(title: busy ? "Quitting…" : "Quit", tint: Theme.critical) {
                Task { await monitor.quit(name: name, processes: processes) }
            }
            .disabled(busy)
        case .relaunch(let name, let processes, let bundlePath):
            QuietButton(title: busy ? "Restarting…" : "Restart", tint: Theme.warning) {
                Task { await monitor.relaunch(name: name, processes: processes, bundlePath: bundlePath) }
            }
            .disabled(busy)
            .help("Quit \(name) and open it again, which hands back the memory it leaked")
        case .openStorage:
            QuietButton(title: "Storage", tint: Theme.appMemory, action: openStorage)
        case .none:
            EmptyView()
        }
    }
}

private struct EpisodeRow: View {
    var episode: PressureEpisode

    var body: some View {
        HStack(spacing: 8) {
            Circle()
                .fill(episode.isCritical ? Theme.critical : Theme.warning)
                .frame(width: 6, height: 6)
            Text(Fmt.shortTime(episode.start))
                .font(Theme.font(11, 520, tabular: true))
                .frame(width: 58, alignment: .leading)
            Text(Fmt.duration(episode.duration(now: Date())))
                .font(Theme.caption)
                .foregroundStyle(.secondary)
                .frame(width: 34, alignment: .leading)
            HStack(spacing: -3) {
                ForEach(Array(episode.culprits.prefix(3).enumerated()), id: \.offset) { _, culprit in
                    AppIcon(bundlePath: culprit.bundlePath, size: 14)
                }
            }
            Text(episode.culprits.first.map { "\($0.name) at \(Fmt.bytes($0.bytes))" } ?? "")
                .font(Theme.caption)
                .foregroundStyle(.secondary)
                .lineLimit(1)
            Spacer(minLength: 0)
            if episode.end == nil {
                FlaggedText(text: "now", symbol: "circle.fill", wraps: false)
            }
        }
        .padding(.vertical, 3)
        .padding(.horizontal, 6)
        .accessibilityElement(children: .combine)
    }
}

private struct GroupRow: View {
    var group: AppGroup
    var monitor: Monitor
    var share: Double
    @State private var hovering = false

    private var essential: Bool { Grouping.isEssential(group) }
    private var ignored: Bool { monitor.prefs.isIgnored(group.name) }
    private var busy: Bool { monitor.busyApps.contains(group.name) }

    private var growth: Double? {
        guard let rate = monitor.growth.growthRate(group.id), rate * 60 >= 8 * 1_048_576 else { return nil }
        return rate
    }

    var body: some View {
        HStack(spacing: 9) {
            AppIcon(bundlePath: group.bundlePath)

            VStack(alignment: .leading, spacing: 1) {
                HStack(spacing: 5) {
                    Text(group.name)
                        .font(Theme.rowTitle)
                        .lineLimit(1)
                    if ignored {
                        Image(systemName: "bell.slash")
                            .font(.system(size: 8.5, weight: .medium))
                            .foregroundStyle(.tertiary)
                            .help("Ballast won't suggest quitting this")
                    }
                }
                if let subtitle {
                    if growth != nil {
                        FlaggedText(text: subtitle, symbol: "arrow.up.right", wraps: false)
                    } else {
                        Text(subtitle)
                            .font(Theme.caption)
                            .foregroundStyle(.secondary)
                            .lineLimit(1)
                    }
                }
            }

            Spacer(minLength: 6)

            if group.cpuPercent >= 90 {
                FlaggedText(text: String(format: "%.0f%% CPU", group.cpuPercent), wraps: false)
            } else if group.cpuPercent >= 15 {
                Text(String(format: "%.0f%% CPU", group.cpuPercent))
                    .font(Theme.caption)
                    .foregroundStyle(.secondary)
            }

            VStack(alignment: .trailing, spacing: 3) {
                Text(Fmt.bytes(group.memoryBytes))
                    .font(Theme.number)
                    .foregroundStyle(.primary)
                Capsule()
                    .fill(Theme.track)
                    .frame(width: 40, height: 2.5)
                    .overlay(alignment: .leading) {
                        Capsule()
                            .fill(essential ? Theme.wired : Theme.appMemory)
                            .frame(width: max(40 * share, 2.5), height: 2.5)
                    }
                    .accessibilityHidden(true)
            }

            trailing
                .frame(width: 48, alignment: .trailing)
        }
        .padding(.vertical, 7)
        .padding(.horizontal, 10)
        .background(hovering ? Theme.fill : .clear)
        .contentShape(Rectangle())
        .onHover { hovering = $0 }
        .contextMenu { menu }
        .accessibilityElement(children: .combine)
        .accessibilityAction(named: "Quit") { quit() }
    }

    @ViewBuilder
    private var trailing: some View {
        if busy {
            ProgressView().controlSize(.small).scaleEffect(0.6).frame(width: 14, height: 14)
        } else if hovering && !essential {
            QuietButton(title: "Quit", tint: Theme.critical) { quit() }
        } else if essential {
            Text("system").font(Theme.caption).foregroundStyle(.tertiary)
        }
    }

    @ViewBuilder
    private var menu: some View {
        if !essential {
            Button("Quit \(group.name)") { quit() }
            if group.isRunningApp, let bundle = group.bundlePath {
                Button("Restart \(group.name)") {
                    Task { await monitor.relaunch(name: group.name, processes: group.processes, bundlePath: bundle) }
                }
            }
            Divider()
            Button(ignored ? "Suggest quitting it again" : "Never suggest quitting it") {
                monitor.setIgnored(group.name, !ignored)
            }
            Divider()
        }
        if let bundle = group.bundlePath {
            Button("Show in Finder") { monitor.revealInFinder(bundle) }
        }
        if let project = group.projectPath {
            Button("Open project folder") { NSWorkspace.shared.open(URL(fileURLWithPath: project)) }
        }
        Button("Copy process IDs") {
            NSPasteboard.general.clearContents()
            NSPasteboard.general.setString(group.pids.map(String.init).joined(separator: " "), forType: .string)
        }
    }

    private func quit() {
        guard !essential else { return }
        Task { await monitor.quit(name: group.name, processes: group.processes) }
    }

    private var subtitle: String? {
        var parts: [String] = []
        if let growth { parts.append("growing \(Fmt.rate(growth))") }
        if group.processCount > 1 { parts.append("\(group.processCount) processes") }
        if let project = group.projectPath {
            parts.append((project as NSString).lastPathComponent)
        }
        if group.isApproximate { parts.append("resident size") }
        return parts.isEmpty ? nil : parts.joined(separator: " · ")
    }
}

/// The top of the Memory pane, pinned above the scrolling sections so the
/// number, the meter and the stat cards stay in view: header, used memory,
/// headroom, meter, CPU / Load / Swap / Disk.
struct MemorySummary: View {
    var monitor: Monitor
    /// The stat row has glided to its far end.
    @State private var vitalsAtEnd = false
    @State private var cardsWidth: CGFloat = 0
    @State private var rowWidth: CGFloat = 0
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            SectionHeader(title: "Memory") {
                HStack(spacing: 5) {
                    Circle()
                        .fill(statusColor)
                        .frame(width: 6, height: 6)
                    Text(monitor.pressure.label)
                        .font(Theme.caption)
                        .foregroundStyle(monitor.pressure == .normal ? .secondary : .primary)
                }
            }

            if let vm = monitor.vm {
                HStack(alignment: .lastTextBaseline, spacing: 7) {
                    Text(Fmt.bytes(vm.usedBytes))
                        .font(Theme.display)
                        .foregroundStyle(.primary)
                        .contentTransition(.numericText())
                    Text("of \(Fmt.bytes(vm.totalBytes)) in use")
                        .font(Theme.body)
                        .foregroundStyle(.secondary)
                    Spacer(minLength: 0)
                }
                Text(Headroom.line(vm))
                    .font(Theme.caption)
                    .foregroundStyle(.secondary)

                MeterBar(segments: [
                    .init(color: Theme.appMemory, fraction: fraction(vm.appBytes, vm)),
                    .init(color: Theme.wired, fraction: fraction(vm.wiredBytes, vm)),
                    .init(color: Theme.compressed, fraction: fraction(vm.compressedBytes, vm)),
                    .init(color: Theme.cached.opacity(0.45), fraction: fraction(vm.cachedBytes, vm)),
                ])

                vitals
            } else {
                Text("Checking the vibes…")
                    .font(Theme.body)
                    .foregroundStyle(.secondary)
            }
        }
    }

    /// Wide, short cards in a row wider than the panel. Resting the pointer near
    /// an edge eases the row that way; the fade sits on the side that has more.
    /// Moved by an offset rather than a scroll view, so the easing is ours.
    private var vitals: some View {
        // The row takes the panel's width and the cards' height; the cards ride in an
        // overlay, so their full width never widens the summary around them.
        // A hidden copy, squeezed to no width, gives the row the cards' height on the
        // very first layout instead of after a measurement comes back.
        vitalCards
            .fixedSize()
            .hidden()
            .frame(width: 0, alignment: .leading)
            .frame(maxWidth: .infinity, alignment: .leading)
            .accessibilityHidden(true)
            .onGeometryChange(for: CGFloat.self) { $0.size.width } action: { rowWidth = $0 }
            .overlay(alignment: .leading) {
                vitalCards
                    .fixedSize()
                    .onGeometryChange(for: CGFloat.self) { $0.size.width } action: { cardsWidth = $0 }
                    .offset(x: vitalsAtEnd ? -overflow : 0)
            }
            .clipped()
            .mask(
                HStack(spacing: 0) {
                    edgeFade(from: .leading, showing: overflow > 0 && vitalsAtEnd)
                    Color.black
                    edgeFade(from: .trailing, showing: overflow > 0 && !vitalsAtEnd)
                }
            )
            .overlay(alignment: .trailing) {
                if overflow > 0, !vitalsAtEnd { edgeZone { glide(toEnd: true) } }
            }
            .overlay(alignment: .leading) {
                if overflow > 0, vitalsAtEnd { edgeZone { glide(toEnd: false) } }
            }
    }

    private var overflow: CGFloat { max(cardsWidth - rowWidth, 0) }

    /// Starts gently and settles slowly, so the row eases rather than lurches.
    private static let glideCurve = Animation.timingCurve(0.45, 0, 0.15, 1, duration: 0.7)

    private func glide(toEnd: Bool) {
        if reduceMotion { vitalsAtEnd = toEnd } else { withAnimation(Self.glideCurve) { vitalsAtEnd = toEnd } }
    }

    /// An 18 pt strip of the mask: solid when hidden, a fade when that side has more.
    private func edgeFade(from edge: HorizontalEdge, showing: Bool) -> some View {
        ZStack {
            Color.black.opacity(showing ? 0 : 1)
            LinearGradient(colors: edge == .leading ? [.clear, .black] : [.black, .clear],
                           startPoint: .leading, endPoint: .trailing)
                .opacity(showing ? 1 : 0)
        }
        .frame(width: 18)
    }

    /// A strip at the row's edge that starts the glide when the pointer rests on it.
    private func edgeZone(_ action: @escaping () -> Void) -> some View {
        Color.clear
            .frame(width: 40)
            .contentShape(Rectangle())
            .onHover { if $0 { action() } }
            .accessibilityHidden(true)
    }

    private var vitalCards: some View {
        HStack(spacing: 8) {
            if let cpu = monitor.cpuUsage {
                StatCard(label: "CPU", value: Fmt.percent(cpu), note: cpu >= 0.85 ? "Running hot" : "processor",
                         tint: cpu >= 0.85 ? Theme.warningText : nil, wide: true)
            }
            if let load = monitor.load {
                let busy = load.isOverloaded || load.isHot
                StatCard(label: "Load", value: load.value, note: load.note, tint: busy ? Theme.warningText : nil, wide: true)
            }
            if let swap = monitor.swap {
                let high = swap.used >= monitor.prefs.swapThresholdBytes
                StatCard(label: "Swap", value: swap.used > 0 ? Fmt.bytes(swap.used) : "None",
                         note: high ? "Heavy swapping" : "spilled to disk", tint: high ? Theme.warningText : nil, wide: true)
            }
            if let disk = monitor.disk {
                let low = disk.available <= monitor.prefs.lowDiskBytes
                StatCard(label: "Disk", value: Fmt.bytes(disk.available), note: low ? "Running low" : "free",
                         tint: low ? Theme.warningText : nil, wide: true)
            }
        }
    }

    private func fraction(_ value: UInt64, _ vm: Probes.VMSample) -> Double {
        vm.totalBytes == 0 ? 0 : Double(value) / Double(vm.totalBytes)
    }

    private var statusColor: Color {
        switch monitor.pressure {
        case .normal: Theme.positive
        case .warning: Theme.warning
        case .critical: Theme.critical
        }
    }
}

/// A section whose header stays at the top of the panel's scroll view while the
/// section passes under it, then is pushed off by the section below. Done by
/// offsetting the header within its own section, so the stack stays a plain one.
private struct StickySection<Header: View, Content: View>: View {
    @ViewBuilder var header: Header
    @ViewBuilder var content: Content

    @Environment(\.panelFill) private var fill
    @State private var lift: CGFloat = 0
    @State private var headerHeight: CGFloat = 0

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            header
                .padding(.top, 4)
                .padding(.bottom, 12)
                .frame(maxWidth: .infinity, alignment: .leading)
                .background(fill)
                .onGeometryChange(for: CGFloat.self) { $0.size.height } action: { headerHeight = $0 }
                .offset(y: lift)
                .zIndex(1)
            content
        }
        .onGeometryChange(for: CGRect.self) { $0.frame(in: .named(PanelView.scrollSpace)) } action: { frame in
            // How far the section's top has gone above the visible top, kept within
            // the section so the header leaves with it.
            let next = min(max(-frame.minY, 0), max(frame.height - headerHeight, 0))
            if abs(next - lift) > 0.25 { lift = next }
        }
    }
}

private extension View {
    /// The gap before the next section's header.
    func sectionEnd(last: Bool = false) -> some View { padding(.bottom, last ? 0 : SectionGap.height) }
}

/// One line in Heavy apps, with its detail sliding down beneath it when open.
/// The app a Heavy apps row's Quit ends, and the question to ask first when
/// quitting it closes more than the row shows.
private struct HeavyQuitTarget {
    var name: String
    var processes: [ProcessRef]
    var confirm: String?
    /// For an editor window: the editor's main process and the project the window
    /// shows, so Close can close just that window.
    var window: (pid: pid_t, project: String)?
}

private struct UnfoldRow<Glance: View, Detail: View>: View {
    var title: String
    var memoryBytes: UInt64
    /// The app's bundle, for its icon; nil for an editor window.
    var icon: String?
    var open: Bool
    var hover: (Bool) -> Void
    var toggle: () -> Void
    var quit: HeavyQuitTarget?
    var monitor: Monitor
    @ViewBuilder var glance: Glance
    @ViewBuilder var detail: Detail

    @State private var hovering = false
    @State private var armed = false
    /// Why Close didn't close, with the fallback to quitting the editor.
    @State private var closeNote: String?

    private var busy: Bool { quit.map { monitor.busyApps.contains($0.name) } ?? false }
    private var showsQuit: Bool { quit != nil && (hovering || armed || busy) }
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 0) {
            Button(action: toggle) {
                HStack(alignment: .center, spacing: 8) {
                    Image(systemName: "chevron.right")
                        .font(.system(size: 8, weight: .semibold))
                        .foregroundStyle(.tertiary)
                        .rotationEffect(.degrees(open ? 90 : 0))
                    if let icon { AppIcon(bundlePath: icon) }
                    VStack(alignment: .leading, spacing: 1) {
                        Text(title)
                            .font(Theme.font(12.5, 600))
                            .lineLimit(1)
                            .truncationMode(.middle)
                        glance
                    }
                    Spacer(minLength: 8)
                    Text(Fmt.bytes(memoryBytes)).font(Theme.number)
                }
                .padding(.leading, 10)
                .padding(.vertical, 8)
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .accessibilityHint(open ? "Hides the detail" : "Shows what helps")
            // The slot opens only while the row's line is hovered, so at rest the
            // figure sits 10 pt from the edge, and it eases aside for Quit or Close.
            // The button stays in the slot and is clipped by it, so it slides in and
            // back out with the slot, as in the Chrome popup, rather than popping.
            ZStack(alignment: .trailing) {
                quitButton.fixedSize()
            }
            .frame(width: showsQuit ? 56 : 0, alignment: .trailing)
            .clipped()
            .allowsHitTesting(showsQuit)
            .accessibilityHidden(!showsQuit)
            .padding(.leading, showsQuit ? 6 : 0)
            .padding(.trailing, 10)
            .animation(reduceMotion ? nil : .timingCurve(0.3, 0, 0.1, 1, duration: 0.22), value: showsQuit)
            }
            .background(RoundedRectangle(cornerRadius: 6, style: .continuous).fill(hovering && !open ? Theme.fill : Color.clear))
            .onHover { inside in
                hovering = inside
                if !inside { armed = false }
                hover(inside)
            }
            if let closeNote, let quit { closeFallback(closeNote, quit: quit) }

            // Always laid out; the height opens from the top edge, so the detail is
            // revealed in place rather than flying in over the row above.
            detail
                .padding(.leading, 26)
                .padding(.trailing, 10)
                .padding(.bottom, 10)
                .frame(maxWidth: .infinity, alignment: .leading)
                .frame(height: open ? nil : 0, alignment: .top)
                .clipped()
                .opacity(open ? 1 : 0)
                .accessibilityHidden(!open)
        }
    }

    /// Shown while the pointer is on the row, as in the app list. When quitting
    /// would close more than this row, the first click asks and the second quits.
    @ViewBuilder private var quitButton: some View {
        if busy {
            ProgressView().controlSize(.small).scaleEffect(0.6).frame(width: 14, height: 14)
        } else if let quit, let window = quit.window {
            QuietButton(title: "Close", tint: Theme.critical) { close(window, quit: quit) }
                .help("Close the \(window.project) window")
                .accessibilityLabel("Close the \(window.project) window")
        } else if let quit {
            QuietButton(title: armed ? "Sure?" : "Quit", tint: Theme.critical) {
                if quit.confirm != nil, !armed {
                    armed = true
                    return
                }
                armed = false
                Task { await monitor.quit(name: quit.name, processes: quit.processes) }
            }
            .help(armed ? (quit.confirm ?? "") : quit.confirm ?? "Quit \(quit.name)")
            .accessibilityLabel(quit.confirm ?? "Quit \(quit.name)")
        }
    }

    private func close(_ window: (pid: pid_t, project: String), quit: HeavyQuitTarget) {
        switch WindowCloser.close(appPid: window.pid, project: window.project) {
        case .closed:
            closeNote = nil
        case .notTrusted:
            WindowCloser.requestTrust()
            closeNote = "To close one window, allow Ballast under System Settings › Privacy & Security › Accessibility, then click Close again."
        case .notFound, .ambiguous:
            closeNote = "Couldn't tell which \(quit.name) window is \(window.project), so nothing was closed."
        case .failed:
            closeNote = "\(quit.name) didn't let Ballast close that window."
        }
    }

    /// Under the row when Close couldn't close: why, and quitting the editor instead.
    private func closeFallback(_ note: String, quit: HeavyQuitTarget) -> some View {
        HStack(alignment: .firstTextBaseline, spacing: 8) {
            FlaggedText(text: note)
            Spacer(minLength: 6)
            QuietButton(title: armed ? "Sure?" : "Quit \(quit.name)", tint: Theme.critical) {
                if quit.confirm != nil, !armed {
                    armed = true
                    return
                }
                armed = false
                closeNote = nil
                Task { await monitor.quit(name: quit.name, processes: quit.processes) }
            }
            .help(quit.confirm ?? "Quit \(quit.name)")
            QuietButton(title: "Nah") { closeNote = nil; armed = false }
        }
        .padding(.horizontal, 10)
        .padding(.bottom, 8)
    }
}

/// An editor window's agents, MCP servers and language servers.
private struct ToolLinesDetail: View {
    var lines: [ToolLine]

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            ForEach(lines) { line in
                HStack(alignment: .firstTextBaseline, spacing: 8) {
                    VStack(alignment: .leading, spacing: 1) {
                        Text(line.name).font(Theme.font(12, 500))
                        if line.isWarning {
                            FlaggedText(text: line.detail)
                        } else {
                            Text(line.detail)
                                .font(Theme.caption)
                                .foregroundStyle(.secondary)
                                .fixedSize(horizontal: false, vertical: true)
                        }
                    }
                    Spacer(minLength: 8)
                    Text(Fmt.bytes(line.memoryBytes)).font(Theme.caption).foregroundStyle(.secondary)
                }
                .accessibilityElement(children: .combine)
                if let target = line.turnOff { PylanceOffControl(target: target) }
            }
        }
    }
}

/// One click, confirmed, to stop Pylance in a window with no Python in it: adds
/// one line to the window's settings, with Undo.
private struct PylanceOffControl: View {
    var target: PylanceSwitch
    @State private var confirming = false
    @State private var change: WorkspaceSettings.Change?
    @State private var note: String?

    private var project: String { target.name }
    /// The file the line goes in, as the confirmation names it.
    private var place: String {
        target.isWorkspaceFile
            ? "the settings in \((target.path as NSString).lastPathComponent)"
            : ".vscode/settings.json in \(project)"
    }
    private var isOff: Bool {
        target.isWorkspaceFile
            ? WorkspaceSettings.isOff(file: target.path)
            : WorkspaceSettings.isOff(projectRoot: target.path)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            if let change {
                HStack(alignment: .firstTextBaseline, spacing: 8) {
                    Text("Off for \(project). Reload the VS Code window to free its memory.")
                        .font(Theme.caption).foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                    Spacer(minLength: 6)
                    QuietButton(title: "Undo") {
                        do {
                            try WorkspaceSettings.undo(change)
                            self.change = nil
                            note = nil
                        } catch {
                            note = "Couldn't undo: \(error.localizedDescription)"
                        }
                    }
                }
            } else if confirming {
                VStack(alignment: .leading, spacing: 8) {
                    Text("Adds \"python.languageServer\": \"None\" to \(place). Nothing else in the file changes, and Undo takes it out.")
                        .font(Theme.caption).foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                    HStack(spacing: 8) {
                        Spacer(minLength: 0)
                        QuietButton(title: "Nah") { confirming = false }
                        PrimaryButton(title: "Turn it off") {
                            confirming = false
                            do {
                                change = target.isWorkspaceFile
                                    ? try WorkspaceSettings.turnPylanceOff(workspaceFile: target.path)
                                    : try WorkspaceSettings.turnPylanceOff(projectRoot: target.path)
                            } catch WorkspaceSettings.Failure.alreadySet {
                                note = "\(project) already picks a Python language server, so Ballast left its settings alone."
                            } catch {
                                note = "Couldn't change \(project)'s settings: \(error.localizedDescription)"
                            }
                        }
                    }
                }
                .padding(10)
                .background(RoundedRectangle(cornerRadius: 7, style: .continuous).fill(Theme.appMemory.opacity(0.08)))
            } else if !isOff {
                QuietButton(title: "Turn off for \(project)") { confirming = true }
            }
            if let note {
                FlaggedText(text: note)
            }
        }
    }
}

/// What helps a heavy app, in order: what Ballast can clear for you, its Checkup
/// lines, then settings to change and why it is heavy.
private struct HeavyAppDetail: View {
    var monitor: Monitor
    var running: HeavyApps.Running
    var storage: [(title: String, bytes: UInt64)]
    var checks: [CheckItem]
    var scanned: Bool
    var openStorage: () -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            if !running.app.macStorage.isEmpty { clearable }
            if running.app.id == "jupyter" { IdleKernelsLine() }
            ForEach(checks) { check in
                HStack(alignment: .firstTextBaseline, spacing: 6) {
                    Image(systemName: check.passed == true ? "checkmark.circle.fill" : "exclamationmark.circle.fill")
                        .font(.system(size: 10))
                        .foregroundStyle(check.passed == true ? Theme.positive : Theme.warning)
                    VStack(alignment: .leading, spacing: 2) {
                        Text(check.title).font(Theme.font(12, 500))
                        if check.passed == false {
                            Text(check.detail).font(Theme.caption).foregroundStyle(.secondary)
                                .fixedSize(horizontal: false, vertical: true)
                        }
                    }
                    Spacer(minLength: 6)
                    if check.passed == false {
                        Button("Fix in Checkup") {
                            SettingsWindowController.shared.show(monitor: monitor, section: .checkup)
                        }
                        .buttonStyle(.link)
                        .font(Theme.caption)
                    }
                }
            }
            ForEach(running.app.macTips) { tip in
                VStack(alignment: .leading, spacing: 2) {
                    if tip.kind == .show {
                        Text(tip.title ?? "").font(Theme.font(12, 500))
                        Text(tip.mac ?? "").font(Theme.caption).foregroundStyle(.secondary)
                            .fixedSize(horizontal: false, vertical: true)
                            .textSelection(.enabled)
                    } else {
                        Text(tip.text ?? "").font(Theme.caption).foregroundStyle(.secondary)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                    if let warning = tip.warning {
                        FlaggedText(text: warning)
                    }
                }
                .accessibilityElement(children: .combine)
            }
        }
    }

    /// Its caches Ballast clears in one click from Storage, once the app is quit.
    private var clearable: some View {
        VStack(alignment: .leading, spacing: 3) {
            ForEach(storage, id: \.title) { entry in
                HStack {
                    Text(entry.title).font(Theme.font(12, 500))
                    Spacer(minLength: 6)
                    Text(Fmt.bytes(entry.bytes)).font(Theme.caption).foregroundStyle(.secondary)
                }
            }
            HStack(spacing: 6) {
                Text(scanned
                     ? (storage.isEmpty ? "Its caches are empty right now." : "Quit \(running.app.name), then clear \(storage.count == 1 ? "it" : "them") in Storage.")
                     : "Scan Storage to see how big its caches are.")
                    .font(Theme.caption).foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
                Spacer(minLength: 6)
                if scanned ? !storage.isEmpty : true {
                    Button("Open Storage", action: openStorage).buttonStyle(.link).font(Theme.caption)
                }
            }
        }
    }
}

/// Jupyter's idle kernels, with a confirmed one-click shutdown through Jupyter's
/// own API. Read when the row opens; nothing runs while it's closed.
private struct IdleKernelsLine: View {
    @State private var idle: [JupyterKernels.Idle]?
    @State private var confirming = false
    @State private var busy = false
    @State private var result: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            if let idle {
                if idle.isEmpty {
                    Text(result ?? "No kernel has sat idle for over \(Int(JupyterKernels.idleAfter / 60)) minutes.")
                        .font(Theme.caption).foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                } else {
                    HStack(alignment: .firstTextBaseline) {
                        Text(summary(idle)).font(Theme.font(12, 500)).fixedSize(horizontal: false, vertical: true)
                        Spacer(minLength: 6)
                        if !confirming {
                            QuietButton(title: busy ? "Shutting down…" : "Shut down \(idle.count)") { confirming = true }
                                .disabled(busy)
                        }
                    }
                    if confirming { confirmation(idle) }
                }
            } else {
                Text("Looking for idle kernels…").font(Theme.caption).foregroundStyle(.tertiary)
            }
        }
        .task { idle = await JupyterKernels.findIdle(home: NSHomeDirectory()) }
    }

    private func summary(_ idle: [JupyterKernels.Idle]) -> String {
        let longest = idle.map(\.idleFor).max() ?? 0
        let kernels = idle.count == 1 ? "1 kernel" : "\(idle.count) kernels"
        return "\(kernels) idle with no notebook open, up to \(Fmt.duration(longest))"
    }

    private func confirmation(_ idle: [JupyterKernels.Idle]) -> some View {
        VStack(alignment: .leading, spacing: 8) {
            Text("Variables held in \(idle.count == 1 ? "that kernel" : "those kernels") are lost; the notebook files stay.")
                .font(Theme.caption).foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
            HStack(spacing: 8) {
                Spacer(minLength: 0)
                QuietButton(title: "Nah") { confirming = false }
                PrimaryButton(title: "Shut down \(idle.count)", tint: Theme.critical) {
                    confirming = false
                    Task { await shutDown(idle) }
                }
            }
        }
        .padding(10)
        .background(RoundedRectangle(cornerRadius: 7, style: .continuous).fill(Theme.critical.opacity(0.08)))
    }

    private func shutDown(_ targets: [JupyterKernels.Idle]) async {
        busy = true
        var done = 0
        for target in targets where await JupyterKernels.shutDown(target) { done += 1 }
        busy = false
        let left = await JupyterKernels.findIdle(home: NSHomeDirectory())
        result = done == 0 ? "Jupyter didn't shut any down." : "Shut down \(done == 1 ? "1 kernel" : "\(done) kernels")."
        idle = left
    }
}

