import SwiftUI

enum Pane: String, CaseIterable, Identifiable {
    case memory = "Memory"
    case storage = "Storage"
    case apps = "Apps"
    case analyze = "Analyze"
    case battery = "Battery"
    case settings = "Settings"

    var id: String { rawValue }
}

struct PanelView: View {
    @Bindable var monitor: Monitor
    @State private var pane: Pane
    @State private var query = ""
    @FocusState private var searchFocused: Bool
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    /// Set for the menu bar popover, whose window has to be resized by hand.
    var fitsWindow = false

    init(monitor: Monitor, pane: Pane = .memory, fitsWindow: Bool = false) {
        self.monitor = monitor
        self.fitsWindow = fitsWindow
        _pane = State(initialValue: pane)
    }

    var body: some View {
        VStack(spacing: 0) {
            if pane == .memory {
                MemorySummary(monitor: monitor)
                    .padding(.horizontal, Theme.gutter)
                    .padding(.top, 14)
                    .padding(.bottom, 12)
                    .onGeometryChange(for: CGFloat.self) { $0.size.height } action: { pinnedHeight = $0 }
                Hairline()
            }
            ScrollView {
                Group {
                    switch pane {
                    case .memory:
                        MemoryPane(
                            monitor: monitor,
                            openStorage: { pane = .storage },
                            query: $query,
                            searchFocus: $searchFocused
                        )
                    case .storage:
                        StoragePane(monitor: monitor)
                    case .apps:
                        AppsPane(model: monitor.appsModel)
                    case .analyze:
                        AnalyzePane(model: monitor.analyzeModel)
                    case .battery:
                        BatteryPane(monitor: monitor)
                    case .settings:
                        SettingsPane(monitor: monitor)
                    }
                }
                .padding(.horizontal, Theme.gutter)
                .padding(.top, pane == .memory ? 10 : 14)
                .padding(.bottom, 12)
                .onGeometryChange(for: CGFloat.self) { $0.size.height } action: { contentHeight = $0 }
            }
            .coordinateSpace(name: Self.scrollSpace)
            .scrollBounceBehavior(.basedOnSize)
            .frame(height: min(max(contentHeight, 1), Self.maxContentHeight - (pane == .memory ? pinnedHeight : 0)))

            if let toast = monitor.toast {
                ToastBar(toast: toast) { monitor.dismissToast() }
                    .padding(.horizontal, 10)
                    .padding(.bottom, 8)
                    .transition(reduceMotion ? .opacity : .move(edge: .bottom).combined(with: .opacity))
            }

            Hairline()
            tabs
        }
        .animation(reduceMotion ? nil : .easeOut(duration: 0.2), value: monitor.toast)
        .background { shortcuts }
        .frame(width: Theme.panelWidth)
        .onGeometryChange(for: CGFloat.self) { $0.size.height } action: { panelHeight = $0 }
        .background {
            if fitsWindow { WindowFitter(height: panelHeight) }
        }
    }

    @State private var panelHeight: CGFloat = 0

    static let maxContentHeight: CGFloat = 580
    /// The scroll view's visible area, which sticky section headers measure against.
    static let scrollSpace = "panelScroll"
    @State private var contentHeight: CGFloat = 0
    /// The Memory pane's pinned summary, which comes out of the scroll area's share.
    @State private var pinnedHeight: CGFloat = 0

    private var panes: [Pane] {
        Pane.allCases.filter { $0 != .battery || monitor.battery != nil }
    }

    private var shortcuts: some View {
        ZStack {
            ForEach(Array(panes.enumerated()), id: \.offset) { index, item in
                Button("") { pane = item }
                    .keyboardShortcut(KeyEquivalent(Character(String(index + 1))), modifiers: .command)
            }
            Button("") {
                pane = .memory
                searchFocused = true
            }
            .keyboardShortcut("f", modifiers: .command)
            Button("") {
                if pane == .storage {
                    monitor.scan()
                } else {
                    Task { await monitor.refresh() }
                }
            }
            .keyboardShortcut("r", modifiers: .command)
        }
        .opacity(0)
        .frame(width: 0, height: 0)
        .accessibilityHidden(true)
    }

    private var tabs: some View {
        HStack(spacing: 2) {
            ForEach(panes) { item in
                Tab(title: item.rawValue, selected: pane == item) { pane = item }
                    .help("\(item.rawValue) (⌘\((panes.firstIndex(of: item) ?? 0) + 1))")
            }
            Spacer(minLength: 4)
            if monitor.updater.release != nil {
                UpdatePill(updater: monitor.updater)
            }
            Button { NSApp.terminate(nil) } label: {
                Image(systemName: "power")
                    .font(.system(size: 10, weight: .medium))
                    .foregroundStyle(.secondary)
                    .frame(width: 20, height: 18)
            }
            .buttonStyle(.plain)
            .help("Quit Ballast")
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 7)
    }
}

/// MenuBarExtra sizes its window when it opens and never shrinks it again, so a
/// shorter pane left a see-through band above the content. This resizes the
/// window to fit whenever the content changes, keeping the top edge where it is.
private struct WindowFitter: NSViewRepresentable {
    /// The panel's own laid out height. The popover's hosting view reports no
    /// fitting size of its own, so it cannot be asked.
    var height: CGFloat

    func makeNSView(context: Context) -> NSView { NSView() }

    func updateNSView(_ view: NSView, context: Context) {
        let height = height
        DispatchQueue.main.async { [weak view] in
            guard height > 1, let window = view?.window else { return }
            let content = NSSize(width: window.contentLayoutRect.width, height: height)
            let target = window.frameRect(forContentRect: NSRect(origin: .zero, size: content))
            guard abs(window.frame.height - target.height) > 0.5 else { return }
            var frame = window.frame
            frame.origin.y = frame.maxY - target.height
            frame.size.height = target.height
            window.setFrame(frame, display: true)
        }
    }
}

struct UpdatePill: View {
    var updater: Updater
    @State private var hovering = false

    var body: some View {
        Button { Task { await updater.install() } } label: {
            // An icon, not words: six tabs and the power button fill the row,
            // so a text pill pushed every tab onto two lines. The words are in
            // the tooltip and in Settings' update row.
            Group {
                if case .downloading(let progress) = updater.state {
                    ProgressView(value: progress)
                        .progressViewStyle(.circular)
                        .controlSize(.mini)
                } else if updater.isWorking {
                    ProgressView().controlSize(.mini)
                } else {
                    Image(systemName: "arrow.down.circle.fill")
                        .font(.system(size: 13, weight: .medium))
                        .foregroundStyle(Theme.appMemory.opacity(hovering ? 1 : 0.88))
                }
            }
            .frame(width: 20, height: 18)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .disabled(updater.isWorking)
        .onHover { hovering = $0 }
        .help(updater.statusText)
        .accessibilityLabel(updater.buttonTitle)
    }
}

struct UpdateRow: View {
    var updater: Updater

    var body: some View {
        HStack(spacing: 10) {
            Text(updater.statusText)
                .font(Theme.font(12, 480))
                .foregroundStyle(.primary)
                .fixedSize(horizontal: false, vertical: true)
                .accessibilityAddTraits(.updatesFrequently)
            Spacer(minLength: 6)
            if updater.release != nil {
                PrimaryButton(title: updater.buttonTitle, enabled: !updater.isWorking) {
                    Task { await updater.install() }
                }
            } else {
                QuietButton(title: "Check now") { Task { await updater.check(manual: true) } }
                    .disabled(updater.isWorking)
            }
        }
    }
}

private struct Tab: View {
    var title: String
    var selected: Bool
    var action: () -> Void
    @State private var hovering = false

    var body: some View {
        Button(action: action) {
            Text(title)
                .font(Theme.font(11, selected ? 580 : 460))
                .lineLimit(1)
                .fixedSize()
                .foregroundStyle(selected ? .primary : .secondary)
                .padding(.horizontal, 7)
                .padding(.vertical, 4)
                .background(
                    RoundedRectangle(cornerRadius: 5, style: .continuous)
                        .fill(selected ? Theme.fill : (hovering ? Theme.fill.opacity(0.6) : .clear))
                )
        }
        .buttonStyle(.plain)
        .onHover { hovering = $0 }
    }
}
