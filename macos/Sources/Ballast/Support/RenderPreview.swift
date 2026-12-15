import AppKit
import SwiftUI

/// `BALLAST_DIAGNOSTIC=render` rasterises each pane to a PNG so the layout can be
/// checked without opening the menu bar popover. Memory uses live readings;
/// storage uses representative rows so the list and risk tags can be seen.
@MainActor
enum RenderPreview {
    static func run() {
        _ = NSApplication.shared
        Theme.registerBundledFont()
        let suite = "com.tekcify.ballast.render"
        UserDefaults().removePersistentDomain(forName: suite)
        let monitor = Monitor(prefs: Preferences(defaults: UserDefaults(suiteName: suite) ?? .standard))

        Task { @MainActor in
            await monitor.refresh()
            seedStorage(monitor)
            seedTimeline(monitor)

            render(PanelHost(monitor: monitor, pane: .memory), to: "/tmp/ballast-memory.png")
            render(PanelHost(monitor: monitor, pane: .storage), to: "/tmp/ballast-storage.png")
            let realDiskHistory = monitor.diskHistory
            seedDiskHistory(monitor, gbPerDay: 6.1, daysLeft: 1)
            render(PanelHost(monitor: monitor, pane: .storage), to: "/tmp/ballast-storage-forecast.png", appearance: .aqua)
            render(PanelHost(monitor: monitor, pane: .storage), to: "/tmp/ballast-storage-forecast-dark.png", appearance: .darkAqua)
            seedDiskHistory(monitor, gbPerDay: 1.5, daysLeft: 12)
            render(PanelHost(monitor: monitor, pane: .storage), to: "/tmp/ballast-storage-forecast-warning-dark.png", appearance: .darkAqua)
            monitor.diskHistory = realDiskHistory
            render(PanelHost(monitor: monitor, pane: .settings), to: "/tmp/ballast-settings.png")
            monitor.appsModel.apps = AppCatalog.scan(progress: { _, _, _ in })
            monitor.appsModel.expanded = monitor.appsModel.visible.first?.id
            render(PanelHost(monitor: monitor, pane: .apps), to: "/tmp/ballast-apps.png")
            render(PanelHost(monitor: monitor, pane: .apps), to: "/tmp/ballast-apps-dark.png", appearance: .darkAqua)
            let counters = ScanCounters()
            if let analysis = DiskAnalyzer.scan(counters: counters) {
                monitor.analyzeModel.root = analysis.root
                monitor.analyzeModel.large = analysis.large
                render(PanelHost(monitor: monitor, pane: .analyze), to: "/tmp/ballast-analyze.png")
                monitor.analyzeModel.mode = .large
                render(PanelHost(monitor: monitor, pane: .analyze), to: "/tmp/ballast-analyze-large.png")
            }
            render(PanelHost(monitor: monitor, pane: .battery), to: "/tmp/ballast-battery.png")
            render(PanelHost(monitor: monitor, pane: .battery), to: "/tmp/ballast-battery-dark.png", appearance: .darkAqua)
            monitor.show("Cursor has left the chat. Got back 6.9 GB.", tone: .good)
            render(PanelHost(monitor: monitor, pane: .memory), to: "/tmp/ballast-memory-toast.png", appearance: .darkAqua)
            monitor.dismissToast()

            if let url = URL(string: "https://cdn.tekcify.com/ballast/1.1/Ballast-1.1-mac.dmg") {
                monitor.updater.preview(UpdateRelease(
                    version: [1, 1, 0, 0], label: "1.1", notes: "Tray fixes and update checks.",
                    url: url, sha256: String(repeating: "0", count: 64)
                ))
                render(PanelHost(monitor: monitor, pane: .settings), to: "/tmp/ballast-settings-update.png")
                render(PanelHost(monitor: monitor, pane: .memory), to: "/tmp/ballast-memory-update.png", appearance: .darkAqua)
            }

            monitor.prefs.rankStorageBySize.toggle()
            render(PanelHost(monitor: monitor, pane: .storage), to: "/tmp/ballast-storage-bytype.png")
            monitor.prefs.rankStorageBySize.toggle()

            let actual = monitor.pressure
            monitor.pressure = .warning
            render(card(monitor), to: "/tmp/ballast-headsup.png")
            monitor.pressure = .normal
            render(card(monitor), to: "/tmp/ballast-headsup-recovered.png")
            for (name, setup) in islandStates(monitor) {
                setup()
                render(islandFrame(monitor), to: "/tmp/ballast-island-\(name).png")
            }
            monitor.isScanning = false
            monitor.scanProgress = nil
            monitor.pressure = actual

            let selection = SettingsSelection()
            for section in [SettingsSection.headsUp, .general, .alerts, .checkup, .advanced, .about] {
                selection.section = section
                // Checkup reads other apps' settings in the background; wait for them.
                await renderInSettingsWindow(SettingsWindowView(monitor: monitor, selection: selection),
                                             to: "/tmp/ballast-settings-\(section.rawValue.lowercased()).png",
                                             settle: section == .checkup ? .seconds(10) : .zero)
            }
            let focus = monitor.storageItems.first { $0.title == "Weather-gvqxrrryxhac" }?.id
            renderInStorageWindow(
                StorageWindowView(monitor: monitor, group: nil, focusedID: focus, previewPeek: samplePeek),
                to: "/tmp/ballast-storage-window.png", appearance: .aqua
            )
            renderInStorageWindow(
                StorageWindowView(monitor: monitor, group: nil, focusedID: focus, previewPeek: samplePeek),
                to: "/tmp/ballast-storage-window-dark.png", appearance: .darkAqua
            )
            let device = monitor.storageItems.first { $0.title == "iOS 27.2 (24B91016s)" }?.id
            renderInStorageWindow(
                StorageWindowView(monitor: monitor, group: .devices, focusedID: device, previewPeek: .empty),
                to: "/tmp/ballast-storage-window-devices.png"
            )
            for (name, level) in [("normal", Probes.Pressure.normal), ("warning", .warning)] {
                let graph = MenuBarGraph.image(Array(monitor.history.points.dropLast(30)), pressure: level)
                render(
                    Image(nsImage: graph).resizable().frame(width: graph.size.width * 4, height: graph.size.height * 4)
                        .padding(8).background(Color(white: 0.85)),
                    to: "/tmp/ballast-menubar-\(name).png"
                )
            }
            // Every pane and settings section in both themes, for contrast checks.
            for (theme, appearance) in [("light", NSAppearance.Name.aqua), ("dark", .darkAqua)] {
                for pane in Pane.allCases {
                    render(PanelHost(monitor: monitor, pane: pane), to: "/tmp/ballast-sweep-\(pane.rawValue.lowercased())-\(theme).png",
                           appearance: appearance)
                }
                for section in [SettingsSection.headsUp, .general, .alerts, .checkup, .advanced, .about] {
                    selection.section = section
                    await renderInSettingsWindow(SettingsWindowView(monitor: monitor, selection: selection),
                                                 to: "/tmp/ballast-sweep-settings-\(section.rawValue.lowercased())-\(theme).png",
                                                 appearance: appearance)
                }
                renderInStorageWindow(
                    StorageWindowView(monitor: monitor, group: nil, focusedID: focus, previewPeek: samplePeek),
                    to: "/tmp/ballast-sweep-storage-window-\(theme).png", appearance: appearance
                )
            }
            print("rendered")
            exit(0)
        }
        RunLoop.main.run()
    }

    private static let island = IslandModel()

    private static func islandStates(_ monitor: Monitor) -> [(String, () -> Void)] {
        let notch = CGSize(width: 220, height: 38)
        func set(alert: Bool, expanded: Bool, pressure: Probes.Pressure, scanning: Bool = false) {
            island.notch = notch
            island.presented = true
            island.alert = alert
            island.expanded = expanded
            monitor.pressure = pressure
            monitor.isScanning = scanning
            monitor.scanProgress = scanning ? ScanProgress(stage: "Sizing things up", completed: 61, total: 170) : nil
        }
        return [
            ("compact", { set(alert: true, expanded: false, pressure: .warning) }),
            ("expanded", { set(alert: true, expanded: true, pressure: .warning) }),
            ("scan", { set(alert: false, expanded: false, pressure: .normal, scanning: true) }),
            ("scan-expanded", { set(alert: false, expanded: true, pressure: .normal, scanning: true) }),
            ("glance-expanded", { set(alert: false, expanded: true, pressure: .normal) }),
        ]
    }

    private static func islandFrame(_ monitor: Monitor) -> some View {
        IslandView(monitor: monitor, model: island, onToggle: {}, onDismiss: {}, onSnooze: {}, onOpen: {}, onStorage: {})
            .frame(width: 480, height: island.expanded ? 420 : 70)
            .background(Color(white: 0.82))
            .transaction { $0.animation = nil }
    }

    private static func card(_ monitor: Monitor) -> some View {
        HeadsUpView(monitor: monitor, onDismiss: {}, onSnooze: {}, onOpen: {}, onStorage: {})
            .padding(10)
            .background(Color(white: 0.82))
    }

    /// Draws the view the way a window does, through AppKit. ImageRenderer dims
    /// any picture that contains an app icon and cannot draw native controls.
    static func bitmap(_ view: some View, appearance: NSAppearance.Name? = nil) -> NSBitmapImageRep? {
        let host = NSHostingView(rootView: view.environment(\.staticRender, true))
        host.frame = NSRect(origin: .zero, size: host.fittingSize)
        let window = NSWindow(contentRect: host.frame, styleMask: [.borderless], backing: .buffered, defer: false)
        if let appearance { window.appearance = NSAppearance(named: appearance) }
        window.contentView = host
        host.layoutSubtreeIfNeeded()
        host.displayIfNeeded()
        guard let rep = host.bitmapImageRepForCachingDisplay(in: host.bounds) else { return nil }
        host.cacheDisplay(in: host.bounds, to: rep)
        return rep
    }

    /// Renders inside the settings window's own chrome, title bar safe area
    /// included, which a borderless host would leave out.
    /// `settle` keeps the window alive that long first, so work the view starts
    /// when it appears can land.
    static func renderInSettingsWindow(
        _ view: some View, to path: String, appearance: NSAppearance.Name? = nil, settle: Duration = .zero
    ) async {
        let window = SettingsWindowController.makeWindow(rootView: view)
        if let appearance { window.appearance = NSAppearance(named: appearance) }
        guard let host = window.contentView else { return }
        if settle > .zero {
            host.layoutSubtreeIfNeeded()
            host.displayIfNeeded()
            try? await Task.sleep(for: settle)
        }
        host.layoutSubtreeIfNeeded()
        host.displayIfNeeded()
        guard let rep = host.bitmapImageRepForCachingDisplay(in: host.bounds) else { return }
        host.cacheDisplay(in: host.bounds, to: rep)
        try? rep.representation(using: .png, properties: [:])?.write(to: URL(fileURLWithPath: path))
    }

    static func render(_ view: some View, to path: String, appearance: NSAppearance.Name? = nil) {
        guard let png = bitmap(view, appearance: appearance)?.representation(using: .png, properties: [:]) else {
            print("render failed for \(path)")
            return
        }
        try? png.write(to: URL(fileURLWithPath: path))
    }

    /// A week of free space falling steadily, so the storage pane shows its forecast line.
    static func seedDiskHistory(_ monitor: Monitor, gbPerDay: Double, daysLeft: Double) {
        let gb = 1_073_741_824.0
        let now = Date()
        let samples = (0...6).map { day in
            DiskHistory.Sample(
                at: now.addingTimeInterval(-Double(6 - day) * 86_400),
                available: UInt64((2 + (daysLeft + Double(6 - day)) * gbPerDay) * gb)
            )
        }
        monitor.diskHistory = DiskHistory(samples: samples)
    }

    static func seedTimeline(
        _ monitor: Monitor,
        suspects: [String] = ["Cursor", "Chrome", "Figma"],
        ignore: String? = "Docker"
    ) {
        let now = Date()
        var history = MemoryHistory()
        for step in 0..<160 {
            let t = Double(step)
            let wave = 0.72 + 0.05 * sin(t / 9) + (step > 95 && step < 130 ? 0.16 : 0)
            let pressure: Probes.Pressure = wave > 0.9 ? (wave > 0.93 ? .critical : .warning) : .normal
            history.record(.init(
                at: now.addingTimeInterval(-Double(160 - step) * 5), usedFraction: min(wave, 0.97),
                pressure: pressure, swapBytes: 0, cpu: nil
            ))
        }
        monitor.history = history

        let base = now.addingTimeInterval(-5 * 3600)
        func culprit(_ name: String, _ gb: Double) -> PressureEpisode.Culprit {
            let bundle = ["/Applications/Cursor.app", "/Applications/Google Chrome.app", "/Applications/Figma.app",
                          "/Applications/Xcode.app", "/Applications/Docker.app"]
                .first { $0.contains(name) }
            return .init(name: name, bundlePath: bundle, bytes: UInt64(gb * 1_073_741_824))
        }
        var journal = PressureJournal(mergeGap: 0)
        for (offset, minutes, level, names) in [
            (0.0, 14.0, Probes.Pressure.warning, [culprit(suspects[0], 6.9), culprit(suspects[1], 5.2)]),
            (5400, 31, .critical, [culprit(suspects[1], 7.4), culprit(suspects[0], 6.1), culprit(suspects[2], 2.0)]),
            (13_000, 9, .warning, [culprit(suspects[0], 7.1), culprit(suspects[1], 4.8)]),
        ] {
            let start = base.addingTimeInterval(offset)
            journal.observe(level, usedFraction: 0.94, culprits: names, at: start)
            journal.observe(.normal, usedFraction: 0.7, culprits: [], at: start.addingTimeInterval(minutes * 60))
        }
        monitor.journal = journal

        var disk = DiskHistory()
        let free = Double(monitor.disk?.available ?? 103 << 30)
        for day in stride(from: 6.0, through: 0, by: -0.5) {
            disk.record(
                available: UInt64(free + day * 2.3 * 1_073_741_824),
                at: now.addingTimeInterval(-day * 86_400 - 60)
            )
        }
        monitor.diskHistory = disk

        var wins = Wins()
        wins.addQuit(freed: 41 << 30, apps: 17, at: now.addingTimeInterval(-9 * 86_400))
        wins.addClean(freed: 63 << 30, at: now)
        wins.cleans = 4
        monitor.wins = wins
        if let ignore { monitor.prefs.setIgnored(ignore, true) }
    }

    static func seedStorage(_ monitor: Monitor) {
        let home = NSHomeDirectory()
        let day: TimeInterval = 86_400
        func item(
            _ path: String, _ title: String, _ category: String, _ group: StorageGroup, _ risk: Risk,
            _ reason: String, _ size: UInt64, idle: TimeInterval, heldBy: String? = nil,
            projectRoot: String? = nil, projectActive: Bool? = nil, action: CleanupAction = .removePath,
            note: String? = nil
        ) -> CleanupItem {
            CleanupItem(
                path: path, title: title, category: category, risk: risk, reason: reason, sizeBytes: size,
                heldBy: heldBy, lastTouched: Date().addingTimeInterval(-idle), projectRoot: projectRoot,
                group: group, action: action, note: note, projectActive: projectActive
            )
        }

        monitor.storageItems = [
            item("\(home)/Library/Developer/Xcode/DerivedData/Weather-gvqxrrryxhac", "Weather-gvqxrrryxhac", "Xcode", .builds, .safe,
                 "Build intermediates. Xcode regenerates them on the next build.", 18_253_611_008, idle: 3 * day),
            item("\(home)/code/shop/mobile/ios/build", "shop/mobile · ios/build", "iOS", .builds, .safe,
                 "Local Xcode build products. The next build makes them again.", 10_737_418_240, idle: 2 * day,
                 projectRoot: "\(home)/code/shop", projectActive: true),
            item("\(home)/code/blog/web/.next", "code/blog · web/.next", "Next.js", .builds, .safe,
                 "Build output and cache. Next.js recreates it on the next dev or build.", 2_684_354_560, idle: 40 * day,
                 projectRoot: "\(home)/code/blog", projectActive: false),
            item("\(home)/.gradle/caches", "Gradle caches", "Package managers", .caches, .review,
                 "Re-downloaded and rebuilt on the next Gradle run.", 21_474_836_480, idle: 64 * day),
            item("\(home)/Library/Caches/Google", "Google", "App caches", .caches, .safe,
                 "Per-app scratch data. Apps rebuild what they need.", 3_758_096_384, idle: 1 * day),
            item("\(home)/code/blog/web/node_modules", "code/blog · web/node_modules", "node_modules", .dependencies, .review,
                 "Installed packages. Run your package manager's install before that project runs again.", 2_362_232_012, idle: 45 * day,
                 projectRoot: "\(home)/code/blog", projectActive: false,
                 note: "Mostly linked from the pnpm store, so the space you get back can be a lot smaller."),
            item("\(home)/code/shop/mobile/node_modules", "shop/mobile · node_modules", "node_modules", .dependencies, .review,
                 "Installed packages. Run your package manager's install before that project runs again.", 4_831_838_208, idle: 1 * day,
                 projectRoot: "\(home)/code/shop", projectActive: true),
            item("\(home)/Library/Developer/CoreSimulator/Devices/42E94736", "iPhone 17 Pro", "iOS 26.5", .devices, .caution,
                 "iOS 26.5 simulator with its installed apps and data. Xcode can make a fresh one any time.", 19_327_352_832, idle: 0.5 * day,
                 action: .simulatorDevice(udid: "42E94736-D06D-4374-93BF-955BF6134875")),
            item("/System/Library/AssetsV2/runtime-27-2-beta.dmg", "iOS 27.2 (24B91016s)", "Simulator runtime", .devices, .review,
                 "A second copy of iOS 27.2. Your simulators run on the other one.", 8_160_437_862, idle: 36 * day,
                 action: .simulatorRuntime(identifier: "DC28CDFA-9861-4D01-B29A-06E012BEC9BB")),
            item("\(home)/.android/avd/Pixel_Tablet.avd", "Pixel Tablet", "Android emulator", .devices, .caution,
                 "Emulator with its installed apps and data. Runs Android 35 · google apis playstore tablet · arm64-v8a.", 10_737_418_240, idle: 24 * day,
                 action: .androidVirtualDevice(ini: "\(home)/.android/avd/Pixel_Tablet.ini")),
            item("\(home)/.codex/generated_images/thread-a", "thread-a", "Codex", .ai, .review,
                 "Images Codex made in a past thread.", 412_316_860, idle: 12 * day),
            item("\(home)/Library/Application Support/Claude/vm_bundles", "Claude VM bundles", "Claude", .ai, .reportOnly,
                 "Claude's sandbox images. Claude manages these itself.", 12_884_901_888, idle: 2 * day),
            item("\(home)/Library/Application Support/Cursor/User/globalStorage", "Cursor state", "Cursor", .apps, .reportOnly,
                 "Cursor's chat and agent history. Deleting it wipes that history.", 15_032_385_536, idle: 0.2 * day),
            item("\(home)/.Trash", "Trash", "Trash", .files, .caution,
                 "Emptying this is final. Check it first.", 4_294_967_296, idle: 20 * day),
        ]
        .sorted { $0.sizeBytes > $1.sizeBytes }
        monitor.selection = Set(monitor.storageItems.filter { $0.isSmartPick(at: Date()) }.map(\.id))
        monitor.statusLine = "Found \(monitor.storageItems.count) spots in 5m. Biggest ones up top."
    }

    static let samplePeek = ContentPeek(
        entries: [
            .init(path: "/s/Build", name: "Build", sizeBytes: 9_126_805_504, isDirectory: true),
            .init(path: "/s/Index.noindex", name: "Index.noindex", sizeBytes: 1_288_490_188, isDirectory: true),
            .init(path: "/s/info.plist", name: "info.plist", sizeBytes: 4_096, isDirectory: false),
        ],
        hiddenCount: 2, hiddenBytes: 322_122_547, images: []
    )

    static func renderInStorageWindow(_ view: some View, to path: String, appearance: NSAppearance.Name? = nil) {
        let window = StorageWindowController.makeWindow(rootView: view.environment(\.staticRender, true))
        if let appearance { window.appearance = NSAppearance(named: appearance) }
        guard let host = window.contentView else { return }
        host.layoutSubtreeIfNeeded()
        host.displayIfNeeded()
        guard let rep = host.bitmapImageRepForCachingDisplay(in: host.bounds) else { return }
        host.cacheDisplay(in: host.bounds, to: rep)
        try? rep.representation(using: .png, properties: [:])?.write(to: URL(fileURLWithPath: path))
    }
}

/// Mirrors PanelView but with the pane fixed, since its selection is local state.
struct PanelHost: View {
    var monitor: Monitor
    var pane: Pane
    @FocusState private var searchFocused: Bool

    var body: some View {
        VStack(spacing: 0) {
            if pane == .memory {
                MemorySummary(monitor: monitor)
                    .padding(.horizontal, Theme.gutter)
                    .padding(.top, 14)
                    .padding(.bottom, 12)
                Hairline()
            }
            Group {
                switch pane {
                case .memory:
                    MemoryPane(monitor: monitor, openStorage: {}, query: .constant(""), searchFocus: $searchFocused)
                case .storage: StoragePane(monitor: monitor)
                case .apps: AppsPane(model: monitor.appsModel)
                case .analyze: AnalyzePane(model: monitor.analyzeModel)
                case .battery: BatteryPane(monitor: monitor)
                case .settings: SettingsPane(monitor: monitor)
                }
            }
            .padding(.horizontal, Theme.gutter)
            .padding(.top, 14)
            .padding(.bottom, 12)

            if let toast = monitor.toast {
                ToastBar(toast: toast) {}
                    .padding(.horizontal, 10)
                    .padding(.bottom, 8)
            }

            Hairline()
            HStack(spacing: 2) {
                ForEach(Pane.allCases.filter { $0 != .battery || monitor.battery != nil }) { item in
                    Text(item.rawValue)
                        .font(Theme.font(11, pane == item ? 580 : 460))
                        .lineLimit(1)
                        .fixedSize()
                        .foregroundStyle(pane == item ? .primary : .secondary)
                        .padding(.horizontal, 7)
                        .padding(.vertical, 4)
                        .background(
                            RoundedRectangle(cornerRadius: 5, style: .continuous)
                                .fill(pane == item ? Theme.fill : .clear)
                        )
                }
                Spacer(minLength: 4)
                if monitor.updater.release != nil {
                    UpdatePill(updater: monitor.updater)
                }
                Image(systemName: "power")
                    .font(.system(size: 10, weight: .medium))
                    .foregroundStyle(.secondary)
                    .frame(width: 20, height: 18)
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 7)
        }
        .frame(width: Theme.panelWidth)
        .background(Color(nsColor: .windowBackgroundColor))
    }
}
