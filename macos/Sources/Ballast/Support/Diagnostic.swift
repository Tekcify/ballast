import AppKit
import Foundation
import SwiftUI

/// `BALLAST_DIAGNOSTIC=1 Ballast` prints one snapshot and exits, so the readings
/// can be checked against vm_stat, vmmap and Activity Monitor without the UI.
@MainActor
enum Diagnostic {
    static func runIfRequested() {
        let mode = ProcessInfo.processInfo.environment["BALLAST_DIAGNOSTIC"]
        if mode == "scan" { runScan() }
        if mode == "render" { RenderPreview.run() }
        if mode == "notify" { runNotify() }
        if mode == "layout" { runLayout() }
        if mode == "scroll" { runScroll() }
        if mode == "headsup" { runHeadsUp() }
        if mode == "readme" { ReadmeShots.run() }
        if mode == "login" {
            print("LOGIN \(LoginItem.status) bundle \(Bundle.main.bundleIdentifier ?? "none")")
            exit(0)
        }
        if mode == "login-roundtrip" { runLoginRoundTrip() }
        if mode == "update" { runUpdate() }
        guard mode == "1" else { return }

        guard let vm = Probes.vmSample() else {
            print("vm sample failed")
            exit(1)
        }
        let swap = Probes.swapSample()
        let disk = Probes.diskSample()

        print("TOTAL \(vm.totalBytes)")
        print("USED \(vm.usedBytes)")
        print("APP \(vm.appBytes)")
        print("WIRED \(vm.wiredBytes)")
        print("COMPRESSED \(vm.compressedBytes)")
        print("CACHED \(vm.cachedBytes)")
        print("FREE \(vm.freeBytes)")
        print("PAGESIZE \(vm.pageSize)")
        print("PRESSURE \(Probes.pressure().rawValue)")
        print("SWAPUSED \(swap?.used ?? 0)")
        print("DISKAVAIL \(disk?.available ?? 0)")

        let processes = Probes.processList()
        print("PROCS \(processes.count)")
        print("APPROX \(processes.filter(\.memoryIsApproximate).count)")

        var directories: [pid_t: String] = [:]
        for process in processes where process.memoryBytes > 50 * 1_048_576 {
            guard !(process.execPath ?? "").contains(".app/") else { continue }
            if let cwd = Probes.workingDirectory(process.pid) { directories[process.pid] = cwd }
        }

        var runningApps: [String: NSRunningApplication] = [:]
        for app in NSWorkspace.shared.runningApplications {
            guard let path = app.bundleURL?.resolvingSymlinksInPath().path else { continue }
            runningApps[path] = app
        }

        let groups = Grouping.build(
            from: processes,
            cpuPercents: [:],
            workingDirectories: directories,
            runningApps: runningApps,
            frontmostBundlePath: NSWorkspace.shared.frontmostApplication?.bundleURL?.path
        )

        for group in groups.prefix(14) {
            let flags = [
                Grouping.isEssential(group) ? "essential" : nil,
                group.isApproximate ? "approx" : nil,
                group.isRunningApp ? "app" : nil,
            ].compactMap { $0 }.joined(separator: ",")
            print("GROUP \(group.memoryBytes) \(group.processCount) \(group.pids.prefix(4).map(String.init).joined(separator: ",")) [\(flags)] \(group.name)")
        }

        let tools = ToolFinder.find(processes)
        for copy in tools.copies.prefix(20) {
            let flags = [copy.isOrphan ? "orphan" : nil, copy.host.map { "in \($0) \(copy.hostProcess ?? 0)" }].compactMap { $0 }
            print("TOOL \(copy.memoryBytes) \(copy.root.pid) \(copy.kind) [\(flags.joined(separator: ","))] \(copy.label) (\(copy.processes.count) processes)")
        }
        let windows = ToolWindows.build(
            tools,
            workingDirectories: Dictionary(uniqueKeysWithValues: tools.copies.compactMap { c in Probes.workingDirectory(c.root.pid).map { (c.root.pid, $0) } }),
            workspaces: EditorState.read()
        )
        let gaps = ToolWindows.languageGaps(windows) { ToolWindows.hasFiles($0, $1) }
        for window in windows {
            print("WINDOW \(ToolLines.title(window)) \(window.memoryBytes) roots=\(window.roots.joined(separator: ";"))")
            for line in ToolLines.lines(for: window, gaps: gaps, idleFor: { _ in nil }, idleAfter: 1_200) {
                print("  LINE \(line.isWarning ? "!" : " ") \(line.name) \(line.memoryBytes) :: \(line.detail)")
            }
        }
        for item in Checkup.gather(ramBytes: vm.totalBytes, cores: ProcessInfo.processInfo.activeProcessorCount) {
            print("CHECK \(item.passed.map { $0 ? "ok  " : "fix " } ?? "n/a ")\(item.title) :: \(item.detail)")
        }
        for set in tools.duplicates {
            print("DUPLICATE \(set.label) \(set.copies.count) copies, keep \(set.keep.root.pid), extra \(set.extraBytes)")
        }

        let advice = Advisor.advise(
            AdvisorInput(
                vm: vm, swap: swap, pressure: Probes.pressure(), disk: disk,
                groups: groups, growth: GrowthTracker(), lastActive: [:], reclaimableStorage: nil,
                tools: tools
            ),
            prefs: Preferences()
        )
        for item in advice {
            print("ADVICE [\(item.severity)] \(item.headline) :: \(item.detail)")
        }
        exit(0)
    }

    /// Dry run of the storage scan. Measures and prints every item and whether
    /// it would be selected, and deletes nothing.
    private static func runUpdate() {
        let updater = Updater(prefs: Preferences())
        updater.onToast = { message, _ in print("TOAST \(message)") }
        let task = Task {
            await updater.check(manual: true)
            print("CHECK \(updater.statusText)")
            guard updater.release != nil else { exit(updater.state == .upToDate ? 0 : 1) }
            await updater.install(relaunch: false)
            print("INSTALL \(updater.statusText)")
            exit(updater.state == .installing ? 0 : 1)
        }
        _ = task
        RunLoop.main.run()
    }

    private static func runScan() {
        let scanner = StorageScanner()
        let deep = ProcessInfo.processInfo.environment["BALLAST_DEEP"] == "1"
        let guardrail = DeletionGuard(
            home: NSHomeDirectory(),
            targets: CleanupTarget.all(home: NSHomeDirectory(), includeDependencies: true)
        )
        let collected = Collector()
        let started = Date()

        let task = Task {
            await scanner.scan(
                includeDependencies: deep,
                onProgress: { progress in
                    if progress.stage == "Done" { return }
                },
                onItems: { items in Task { await collected.add(items) } }
            )
            let items = await collected.items
            print("SCANNED \(items.count) items in \(Int(Date().timeIntervalSince(started)))s")

            var selectable: UInt64 = 0
            var autoSelected: UInt64 = 0
            for item in items.sorted(by: { $0.sizeBytes > $1.sizeBytes }) {
                let rejection = item.action == .removePath && item.risk.isSelectable
                    ? guardrail.rejection(for: item.path) : nil
                let auto = item.isDefaultPick(at: Date())
                let smart = item.isSmartPick(at: Date())
                if item.isSelectable { selectable += item.sizeBytes }
                if auto { autoSelected += item.sizeBytes }
                let flags = [
                    item.group.title,
                    item.risk.label,
                    item.projectActive.map { $0 ? "ACTIVE-PROJECT" : "quiet-project" },
                    auto ? "AUTO" : (smart ? "SMART" : "manual"),
                    item.idle(at: Date()).map { "idle \(Fmt.duration($0))" },
                    item.isProtected ? "PROTECTED(\(item.heldBy ?? "?"))" : nil,
                    rejection.map { "REFUSED: \($0)" },
                ].compactMap { $0 }.joined(separator: " ")
                print("ITEM \(Fmt.bytes(item.sizeBytes))\t[\(flags)]\t\(item.path)")
            }
            print("TOTAL selectable \(Fmt.bytes(selectable))")
            print("TOTAL auto-selected \(Fmt.bytes(autoSelected))")
            exit(0)
        }
        _ = task
        RunLoop.main.run()
    }

    /// Posts one real alert and reports which delivery path carried it.
    private static func runNotify() {
        _ = NSApplication.shared
        let alerter = Alerter()
        alerter.start { name, processes in print("quit action: \(name) \(processes.map(\.pid))") }

        // Launched through LaunchServices there is no stdout, so report to a file.
        let report = URL(fileURLWithPath: "/tmp/ballast-notify.txt")
        Task { @MainActor in
            try? await Task.sleep(for: .seconds(3))
            let before = alerter.describePath()
            alerter.post(
                title: "Ballast is watching memory",
                body: "This is a test alert. Memory and storage alerts will look like this.",
                subject: "diagnostic",
                cooldown: 0
            )
            try? await Task.sleep(for: .seconds(4))
            let text = "before: \(before)\nafter: \(alerter.describePath())\n"
            try? text.write(to: report, atomically: true, encoding: .utf8)
            print(text)
            exit(0)
        }
        RunLoop.main.run()
    }

    /// Shows the real heads-up card for ten seconds with pressure faked to
    /// warning, so it can be seen without starving the Mac of memory.
    private static func runHeadsUp() {
        _ = NSApplication.shared
        NSApp.setActivationPolicy(.accessory)
        Theme.registerBundledFont()
        let monitor = Monitor()
        Task { @MainActor in
            await monitor.refresh()
            monitor.pressure = .warning
            let controller = HeadsUpController(monitor: monitor)
            controller.present()
            try? await Task.sleep(for: .milliseconds(600))
            print("HEADSUP visible \(controller.isVisible) frame \(controller.frame.map { NSStringFromRect($0) } ?? "none")")
            try? await Task.sleep(for: .seconds(10))
            exit(controller.isVisible ? 0 : 1)
        }
        RunLoop.main.run()
    }

    /// `BALLAST_SELFTEST=headsup` checks the live app: monitoring runs without
    /// the panel ever opening, the menu bar item the card anchors to is found,
    /// the card shows and hides, and "Open Ballast" expands it to the panel.
    static func selfTestIfRequested(_ monitor: Monitor) {
        guard ProcessInfo.processInfo.environment["BALLAST_SELFTEST"] == "headsup" else { return }
        Task { @MainActor in
            try? await Task.sleep(for: .seconds(4))
            var failed = false
            let sampled = monitor.lastSampledAt != nil
            let button = StatusItemLocator.button() != nil
            print("SELFTEST sampled-without-panel \(sampled)")
            print("SELFTEST status-button \(button)")
            monitor.pressure = .warning
            monitor.headsUp?.present()
            try? await Task.sleep(for: .milliseconds(600))
            let visible = monitor.headsUp?.isVisible == true
            print("SELFTEST headsup-visible \(visible)")
            monitor.dismissHeadsUp()
            try? await Task.sleep(for: .seconds(6))
            let closed = monitor.headsUp?.isVisible == false
            print("SELFTEST headsup-closed \(closed)")
            monitor.headsUp?.present()
            try? await Task.sleep(for: .milliseconds(400))
            monitor.headsUp?.expand()
            try? await Task.sleep(for: .milliseconds(600))
            let island = monitor.headsUp as? IslandController
            let panelWidth = Theme.panelWidth + (island == nil ? 0 : 2 * IslandLayout.expandedShoulder)
            let width = monitor.headsUp?.frame?.width ?? 0
            let expanded = monitor.headsUp?.isExpanded == true && abs(width - panelWidth) < 2
            print("SELFTEST style \(monitor.prefs.headsUpStyle.rawValue)")
            print("SELFTEST expanded-to-panel \(expanded) width \(Int(width)) height \(Int(monitor.headsUp?.frame?.height ?? 0))")
            var placed = true
            if let island, let frame = island.frame {
                let screen = NSScreen.screens.first { $0.frame.contains(CGPoint(x: frame.midX, y: frame.midY)) }
                let flush = screen.map { abs(frame.maxY - $0.frame.maxY) < 1 && abs(frame.midX - $0.frame.midX) < 1 } ?? false
                placed = flush
                print("SELFTEST island-flush-with-notch-centre \(flush) on \(screen?.localizedName ?? "none") notch \(island.model.notch.map { "\(Int($0.width))x\(Int($0.height))" } ?? "none")")
                island.collapsePanel()
                try? await Task.sleep(for: .milliseconds(600))
                print("SELFTEST island-after-collapse \(island.frame.map { NSStringFromRect($0) } ?? "hidden") expanded \(island.model.expanded) hovering \(island.model.hovering) pointer \(NSStringFromPoint(NSEvent.mouseLocation))")
            }
            let cpu = monitor.cpuUsage
            print("SELFTEST cpu \(cpu.map(Fmt.percent) ?? "missing") live-readout \(monitor.prefs.islandAlwaysOn)")
            failed = !(sampled && button && visible && closed && expanded && placed && cpu != nil)
            exit(failed ? 1 : 0)
        }
    }

    /// Turns the login item on, reads it back, then puts it back how it was.
    private static func runLoginRoundTrip() {
        let before = LoginItem.status
        LoginItem.setEnabled(true)
        let on = LoginItem.status
        print("LOGIN before \(before) after-enable \(on) error \(LoginItem.lastError ?? "none")")
        if before == .off {
            LoginItem.setEnabled(false)
            print("LOGIN restored \(LoginItem.status) error \(LoginItem.lastError ?? "none")")
        }
        exit(on == .off ? 1 : 0)
    }

    private actor Collector {
        var items: [CleanupItem] = []
        func add(_ new: [CleanupItem]) { items.append(contentsOf: new) }
    }

    /// Hosts the real panel offscreen and prints its fitted size per pane, so a
    /// collapsed popover shows up as a height near the tab bar's.
    static func runLayout() {
        _ = NSApplication.shared
        Theme.registerBundledFont()
        let monitor = Monitor()
        Task { @MainActor in
            await monitor.refresh()
            var failed = false
            var ideals: [Pane: CGFloat] = [:]
            for pane in Pane.allCases {
                let controller = NSHostingController(rootView: PanelView(monitor: monitor, pane: pane))
                let window = NSWindow(contentViewController: controller)
                window.styleMask = [.borderless]
                for _ in 0..<5 {
                    controller.view.layoutSubtreeIfNeeded()
                    try? await Task.sleep(for: .milliseconds(50))
                }
                let ideal = controller.view.fittingSize
                let minimum = controller.sizeThatFits(in: CGSize(width: Theme.panelWidth, height: 0))
                ideals[pane] = ideal.height
                print("LAYOUT \(pane.rawValue) ideal \(Int(ideal.height)) minimum \(Int(minimum.height))")
                if minimum.height < 150 { failed = true }
            }

            // The pinned summary must keep its own height when offered far more:
            // a sideways scroll view inside it once grew to fill the island.
            let pinnedSize = NSHostingController(rootView: MemorySummary(monitor: monitor))
                .sizeThatFits(in: CGSize(width: Theme.panelWidth, height: 2000))
            print("LAYOUT memory summary \(Int(pinnedSize.width))x\(Int(pinnedSize.height)) offered \(Int(Theme.panelWidth))x2000")
            // Nor grow wider than the panel: the stat row is wider than the panel by design.
            if pinnedSize.height > 300 || pinnedSize.width > Theme.panelWidth + 0.5 { failed = true }

            // The popover's window never shrinks on its own. Start it too tall,
            // switch to a shorter pane, and expect it to fit with the top held.
            let host = NSHostingView(rootView: AnyView(PanelView(monitor: monitor, pane: .memory, fitsWindow: true)))
            host.sizingOptions = []
            let window = NSWindow(contentRect: .zero, styleMask: [.borderless], backing: .buffered, defer: false)
            window.contentView = host
            window.setFrame(NSRect(x: 200, y: 100, width: Theme.panelWidth, height: 760), display: true)
            let top = window.frame.maxY
            try? await Task.sleep(for: .milliseconds(400))
            let memoryHeight = window.frame.height
            host.rootView = AnyView(PanelView(monitor: monitor, pane: .settings, fitsWindow: true).id("settings"))
            try? await Task.sleep(for: .milliseconds(400))
            let settingsHeight = window.frame.height
            let fitted = abs(settingsHeight - (ideals[.settings] ?? 0)) < 2
            let held = abs(window.frame.maxY - top) < 1
            print("LAYOUT popover memory \(Int(memoryHeight)) then settings \(Int(settingsHeight)) fitted \(fitted) top-held \(held)")
            if !(fitted && held && settingsHeight < memoryHeight) { failed = true }
            exit(failed ? 1 : 0)
        }
        RunLoop.main.run()
    }

    /// Scrolls the Memory pane top to bottom in 8 pt steps offscreen and times each
    /// step's layout and drawing. Over 16 ms is a dropped frame, which is a bump.
    static func runScroll() {
        _ = NSApplication.shared
        Theme.registerBundledFont()
        let monitor = Monitor()
        Task { @MainActor in
            await monitor.refresh()
            let host = NSHostingView(rootView: PanelView(monitor: monitor, pane: .memory).environment(\.panelFill, AnyShapeStyle(Color.black)))
            let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: Theme.panelWidth, height: 760),
                                  styleMask: [.borderless], backing: .buffered, defer: false)
            window.contentView = host
            for _ in 0..<5 { host.layoutSubtreeIfNeeded(); try? await Task.sleep(for: .milliseconds(50)) }
            func scrollViews(_ view: NSView) -> [NSScrollView] {
                (view as? NSScrollView).map { [$0] } ?? view.subviews.flatMap(scrollViews)
            }
            guard let scroll = scrollViews(host).max(by: { ($0.documentView?.frame.height ?? 0) < ($1.documentView?.frame.height ?? 0) }),
                  let document = scroll.documentView else { print("SCROLL no scroll view"); exit(1) }
          let bottom = max(document.frame.height - scroll.contentView.bounds.height, 0)
          // Down, back up, down again, 8 pt at a time, as a finger on a trackpad would.
          for (pass, up) in [(1, false), (2, true), (3, false)] {
            var steps: [(y: CGFloat, ms: Double)] = []
            var y: CGFloat = up ? bottom : 0
            while y >= 0 && y <= bottom {
                let began = CFAbsoluteTimeGetCurrent()
                scroll.contentView.scroll(to: NSPoint(x: 0, y: y))
                scroll.reflectScrolledClipView(scroll.contentView)
                host.layoutSubtreeIfNeeded()
                window.displayIfNeeded()
                await Task.yield()
                steps.append((y, (CFAbsoluteTimeGetCurrent() - began) * 1000))
                y += up ? -8 : 8
            }
            if pass == 1, let at = ProcessInfo.processInfo.environment["BALLAST_SCROLL_SHOT"].flatMap(Double.init) {
                scroll.contentView.scroll(to: NSPoint(x: 0, y: at))
                scroll.reflectScrolledClipView(scroll.contentView)
                host.layoutSubtreeIfNeeded()
                try? await Task.sleep(for: .milliseconds(200))
                host.layoutSubtreeIfNeeded()
                if let rep = host.bitmapImageRepForCachingDisplay(in: host.bounds) {
                    host.cacheDisplay(in: host.bounds, to: rep)
                    try? rep.representation(using: .png, properties: [:])?.write(to: URL(fileURLWithPath: "/tmp/ballast-scrolled.png"))
                }
            }
            let slow = steps.filter { $0.ms > 16 }
            let total = steps.reduce(0) { $0 + $1.ms }
            print("SCROLL pass \(pass) \(up ? "up" : "down") steps \(steps.count), document \(Int(document.frame.height)) pt, mean \(String(format: "%.1f", total / Double(max(steps.count, 1)))) ms, over 16 ms: \(slow.count)")
            for step in steps.sorted(by: { $0.ms > $1.ms }).prefix(4) {
                print(String(format: "SCROLL  y %5.0f  %6.1f ms", step.y, step.ms))
            }
          }
            exit(0)
        }
        RunLoop.main.run()
    }
}
