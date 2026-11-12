import AppKit
import ImageIO
import SwiftUI

enum StorageSort: String, CaseIterable {
    case size = "Size"
    case name = "Name"
    case oldest = "Oldest"
}

@MainActor
final class StorageWindowController {
    static let shared = StorageWindowController()

    private var window: NSWindow?

    func show(monitor: Monitor) {
        let window = window ?? Self.makeWindow(rootView: StorageWindowView(monitor: monitor))
        self.window = window
        if !window.isVisible { window.center() }
        NSApp.activate()
        window.makeKeyAndOrderFront(nil)
    }

    static func makeWindow(rootView: some View, size: NSSize = NSSize(width: 1100, height: 700)) -> NSWindow {
        let window = NSWindow(
            contentRect: NSRect(origin: .zero, size: size),
            styleMask: [.titled, .closable, .miniaturizable, .resizable, .fullSizeContentView],
            backing: .buffered,
            defer: false
        )
        window.title = "Ballast Storage"
        window.titleVisibility = .hidden
        window.titlebarAppearsTransparent = true
        window.isReleasedWhenClosed = false
        window.minSize = NSSize(width: 940, height: 560)
        window.contentView = NSHostingView(rootView: rootView)
        return window
    }
}

struct StorageWindowView: View {
    var monitor: Monitor
    @State var group: StorageGroup?
    @State var focusedID: String?
    var previewPeek: ContentPeek?
    @State private var query = ""
    @State private var sort: StorageSort = .size
    @State private var confirming = false
    @FocusState private var listFocused: Bool
    @Environment(\.staticRender) private var staticRender

    var body: some View {
        HStack(spacing: 0) {
            StorageSidebar(monitor: monitor, group: $group)
                .frame(width: 224)
            VerticalHairline()
            VStack(spacing: 0) {
                header
                Hairline()
                listArea
                Hairline()
                footer
            }
            .frame(minWidth: 400, maxWidth: .infinity)
            VerticalHairline()
            StorageInspector(monitor: monitor, item: focusedItem, previewPeek: previewPeek)
                .frame(width: 316)
        }
        .frame(minWidth: 940, minHeight: 560)
        .background(Color(nsColor: .windowBackgroundColor))
        .onChange(of: group) { _, _ in
            confirming = false
            if let focusedID, !visibleItems.contains(where: { $0.id == focusedID }) {
                self.focusedID = visibleItems.first?.id
            }
        }
    }

    // MARK: Data

    private var focusedItem: CleanupItem? {
        guard let focusedID else { return nil }
        return monitor.storageItems.first { $0.id == focusedID }
    }

    private var scopedItems: [CleanupItem] {
        monitor.storageItems.filter { group == nil || $0.group == group }
    }

    private var visibleItems: [CleanupItem] {
        let needle = query.trimmingCharacters(in: .whitespaces).lowercased()
        let filtered = needle.isEmpty ? scopedItems : scopedItems.filter {
            $0.title.lowercased().contains(needle)
                || $0.category.lowercased().contains(needle)
                || $0.path.lowercased().contains(needle)
        }
        return Self.sorted(filtered, by: sort)
    }

    static func sorted(_ items: [CleanupItem], by sort: StorageSort) -> [CleanupItem] {
        switch sort {
        case .size:
            return items.sorted { $0.sizeBytes > $1.sizeBytes }
        case .name:
            return items.sorted { $0.title.localizedStandardCompare($1.title) == .orderedAscending }
        case .oldest:
            return items.sorted { ($0.lastTouched ?? .distantFuture) < ($1.lastTouched ?? .distantFuture) }
        }
    }

    private var sections: [(group: StorageGroup, items: [CleanupItem])] {
        let items = visibleItems
        return StorageGroup.allCases.compactMap { group in
            let members = items.filter { $0.group == group }
            return members.isEmpty ? nil : (group, members)
        }
        .sorted { $0.items.reduce(0) { $0 + $1.sizeBytes } > $1.items.reduce(0) { $0 + $1.sizeBytes } }
    }

    private var flatOrder: [CleanupItem] {
        group == nil ? sections.flatMap(\.items) : visibleItems
    }

    // MARK: Header

    private var header: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(alignment: .firstTextBaseline, spacing: 10) {
                Text(group?.title ?? "Everything")
                    .font(Theme.font(17, 620))
                Text(headerCaption)
                    .font(Theme.caption)
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
                Spacer(minLength: 8)
                SearchField(text: $query)
                    .frame(width: 190)
            }
            HStack(spacing: 6) {
                Segmented(
                    options: StorageSort.allCases.map { ($0, $0.rawValue) },
                    selection: $sort
                )
                Spacer(minLength: 8)
                QuietButton(title: "Smart pick", tint: Theme.positive) { monitor.smartPick(in: visibleItems) }
                    .help("Safe caches plus rebuildable things nobody touched in a while. Skips projects you worked on lately and anything in use.")
                QuietButton(title: "Safe only") { monitor.pickSafe(in: visibleItems) }
                QuietButton(title: "Unpick") { monitor.clearSelection(in: visibleItems) }
            }
            .disabled(monitor.storageItems.isEmpty || monitor.isCleaning)
        }
        .padding(.horizontal, 18)
        .padding(.top, 10)
        .padding(.bottom, 12)
    }

    private var headerCaption: String {
        let items = scopedItems
        guard !items.isEmpty else { return monitor.isScanning ? "Measuring…" : "Nothing here" }
        let found = items.filter(\.isSelectable).reduce(0) { $0 + $1.sizeBytes }
        return "\(items.count) spot\(items.count == 1 ? "" : "s") · \(Fmt.bytes(found)) you could clear"
    }

    // MARK: List

    @ViewBuilder
    private var listArea: some View {
        if monitor.storageItems.isEmpty {
            emptyState
        } else if visibleItems.isEmpty {
            centered(title: "No matches", detail: query.isEmpty ? "Nothing in this group yet." : "Try a different search.")
        } else if staticRender {
            VStack(alignment: .leading, spacing: 0) { listContent }
                .padding(.horizontal, 10)
                .padding(.vertical, 8)
                .frame(maxWidth: .infinity, minHeight: 0, maxHeight: .infinity, alignment: .top)
                .clipped()
        } else {
            ScrollViewReader { proxy in
                ScrollView {
                    LazyVStack(alignment: .leading, spacing: 0) { listContent }
                        .padding(.horizontal, 10)
                        .padding(.vertical, 8)
                }
                .focusable()
                .focused($listFocused)
                .focusEffectDisabled()
                .onKeyPress(.downArrow) { move(1, proxy: proxy) }
                .onKeyPress(.upArrow) { move(-1, proxy: proxy) }
                .onKeyPress(.space) {
                    guard let item = focusedItem else { return .ignored }
                    monitor.toggle(item)
                    return .handled
                }
            }
        }
    }

    @ViewBuilder
    private var listContent: some View {
        if group == nil {
            ForEach(sections, id: \.group) { section in
                SectionHeading(group: section.group, items: section.items, monitor: monitor)
                rows(section.items)
            }
        } else {
            rows(visibleItems)
        }
    }

    private func rows(_ items: [CleanupItem]) -> some View {
        let largest = max(items.map(\.sizeBytes).max() ?? 1, 1)
        return ForEach(items) { item in
            StorageListRow(
                item: item,
                picked: monitor.selection.contains(item.id),
                focused: focusedID == item.id,
                share: Double(item.sizeBytes) / Double(largest),
                onToggle: { monitor.toggle(item) },
                onFocus: {
                    focusedID = item.id
                    listFocused = true
                }
            )
            .id(item.id)
        }
    }

    private func move(_ step: Int, proxy: ScrollViewProxy) -> KeyPress.Result {
        let order = flatOrder
        guard !order.isEmpty else { return .ignored }
        let index = order.firstIndex { $0.id == focusedID }.map { $0 + step } ?? 0
        let next = order[min(max(index, 0), order.count - 1)]
        focusedID = next.id
        proxy.scrollTo(next.id)
        return .handled
    }

    @ViewBuilder
    private var emptyState: some View {
        if monitor.isScanning {
            centered(title: "Scanning", detail: "Results land here as they're measured, biggest first.")
        } else {
            VStack(spacing: 12) {
                VStack(spacing: 5) {
                    Text("Haven't scanned yet").font(Theme.font(14, 600))
                    Text("Ballast checks caches, build output, dependencies, simulators, AI tool files and the Trash, then sorts them into groups. Nothing gets deleted unless you pick it.")
                        .font(Theme.body)
                        .foregroundStyle(.secondary)
                        .multilineTextAlignment(.center)
                        .frame(maxWidth: 360)
                }
                PrimaryButton(title: "Scan now", enabled: !monitor.isCleaning) { monitor.scan() }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
        }
    }

    private func centered(title: String, detail: String) -> some View {
        VStack(spacing: 5) {
            Text(title).font(Theme.font(13, 600))
            Text(detail).font(Theme.body).foregroundStyle(.secondary)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    // MARK: Footer

    private var picked: [CleanupItem] {
        monitor.storageItems.filter { monitor.selection.contains($0.id) }
    }

    private var footer: some View {
        HStack(spacing: 12) {
            statusArea
            Spacer(minLength: 8)
            if confirming {
                confirmation
            } else {
                Text(pickedCaption)
                    .font(Theme.caption)
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
                PrimaryButton(
                    title: monitor.isCleaning ? "Clearing…" : picked.isEmpty ? "Clear" : "Clear \(Fmt.bytes(monitor.selectedBytes))",
                    enabled: !picked.isEmpty && !monitor.isCleaning && !monitor.isScanning
                ) { confirming = true }
            }
        }
        .padding(.horizontal, 18)
        .padding(.vertical, 11)
    }

    @ViewBuilder
    private var statusArea: some View {
        if let progress = monitor.scanProgress {
            HStack(spacing: 8) {
                ProgressView().controlSize(.small).scaleEffect(0.7).frame(width: 12, height: 12)
                VStack(alignment: .leading, spacing: 4) {
                    Text(progress.total > 1
                         ? "\(progress.stage) · \(progress.completed) of \(progress.total)"
                         : progress.stage)
                        .font(Theme.caption)
                        .foregroundStyle(.secondary)
                        .lineLimit(1)
                        .truncationMode(.middle)
                    if progress.total > 1 {
                        MeterBar(segments: [
                            .init(color: Theme.appMemory, fraction: Double(progress.completed) / Double(progress.total)),
                        ], height: 3)
                        .frame(width: 180)
                    }
                }
            }
        } else if let status = monitor.statusLine ?? monitor.lastReport?.summary {
            Text(status)
                .font(Theme.caption)
                .foregroundStyle(.secondary)
                .lineLimit(2)
                .fixedSize(horizontal: false, vertical: true)
        }
    }

    private var pickedCaption: String {
        guard !picked.isEmpty else { return "Nothing picked" }
        let groups = Set(picked.map(\.group)).count
        return "\(picked.count) picked across \(groups) group\(groups == 1 ? "" : "s")"
    }

    private var confirmation: some View {
        HStack(spacing: 10) {
            VStack(alignment: .trailing, spacing: 2) {
                Text("Clear \(Fmt.bytes(monitor.selectedBytes))?")
                    .font(Theme.font(12, 600))
                Text(StorageWindowView.breakdown(picked))
                    .font(Theme.caption)
                    .foregroundStyle(.secondary)
                    .multilineTextAlignment(.trailing)
                    .fixedSize(horizontal: false, vertical: true)
            }
            QuietButton(title: "Cancel") { confirming = false }
            PrimaryButton(title: "Yes, clear it", tint: Theme.critical) {
                confirming = false
                Task { await monitor.clean() }
            }
        }
    }

    nonisolated static func breakdown(_ items: [CleanupItem]) -> String {
        let trashed = items.filter(\.usesTrash).reduce(0) { $0 + $1.sizeBytes }
        let simctl = items.filter {
            switch $0.action {
            case .simulatorDevice, .simulatorRuntime: true
            default: false
            }
        }
        let gone = items.filter { !$0.usesTrash }.reduce(0) { $0 + $1.sizeBytes }
        var parts: [String] = []
        if gone > 0 { parts.append("\(Fmt.bytes(gone)) deleted for good") }
        if trashed > 0 { parts.append("\(Fmt.bytes(trashed)) to the Trash") }
        var line = parts.joined(separator: ", ")
        if !simctl.isEmpty {
            line += line.isEmpty ? "" : ". "
            line += "\(simctl.count) simulator item\(simctl.count == 1 ? "" : "s") removed with simctl"
        }
        return line
    }
}

// MARK: Sidebar

private struct StorageSidebar: View {
    var monitor: Monitor
    @Binding var group: StorageGroup?

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 8) {
                Image(systemName: "internaldrive")
                    .font(.system(size: 13, weight: .semibold))
                    .foregroundStyle(Theme.appMemory)
                Text("Storage").font(Theme.font(14, 620))
            }
            .padding(.horizontal, 10)
            .padding(.bottom, 12)

            if let disk = monitor.disk {
                DiskSummary(disk: disk, reclaimable: monitor.reclaimableBytes, forecast: monitor.diskForecast)
                    .padding(.horizontal, 10)
                    .padding(.bottom, 14)
            }

            VStack(spacing: 2) {
                GroupRow(
                    symbol: "square.grid.2x2", title: "Everything",
                    total: total(nil), picked: pickedBytes(nil), selected: group == nil
                ) { group = nil }
                ForEach(StorageGroup.allCases) { candidate in
                    GroupRow(
                        symbol: candidate.symbol, title: candidate.title,
                        total: total(candidate), picked: pickedBytes(candidate),
                        selected: group == candidate
                    ) { group = candidate }
                }
            }

            Spacer(minLength: 12)

            VStack(alignment: .leading, spacing: 10) {
                HStack(spacing: 7) {
                    Switch(
                        isOn: Binding(
                            get: { monitor.prefs.includeDependencyFolders },
                            set: { monitor.prefs.includeDependencyFolders = $0 }
                        ),
                        enabled: !monitor.isScanning && !monitor.isCleaning
                    )
                    Text("Include node_modules")
                        .font(Theme.caption)
                        .foregroundStyle(.secondary)
                    Spacer(minLength: 0)
                }
                HStack(spacing: 8) {
                    if monitor.isScanning {
                        QuietButton(title: "Stop scan") { monitor.cancelScan() }
                    } else {
                        PrimaryButton(
                            title: monitor.storageItems.isEmpty ? "Scan now" : "Rescan",
                            enabled: !monitor.isCleaning
                        ) { monitor.scan() }
                    }
                    Spacer(minLength: 0)
                }
                if let last = monitor.lastScanAt {
                    Text("Last scan \(Fmt.duration(Date().timeIntervalSince(last))) ago")
                        .font(Theme.font(10, 440))
                        .foregroundStyle(.tertiary)
                }
            }
            .padding(.horizontal, 10)
        }
        .padding(.horizontal, 8)
        .padding(.top, 8)
        .padding(.bottom, 14)
        .frame(maxHeight: .infinity, alignment: .top)
        .background(Theme.fill)
    }

    private func total(_ group: StorageGroup?) -> UInt64? {
        let items = monitor.storageItems.filter { group == nil || $0.group == group }
        guard !items.isEmpty else { return nil }
        return items.reduce(0) { $0 + $1.sizeBytes }
    }

    private func pickedBytes(_ group: StorageGroup?) -> UInt64 {
        monitor.storageItems
            .filter { (group == nil || $0.group == group) && monitor.selection.contains($0.id) }
            .reduce(0) { $0 + $1.sizeBytes }
    }
}

private struct DiskSummary: View {
    var disk: Probes.DiskSample
    var reclaimable: UInt64
    var forecast: DiskHistory.Forecast?

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack(alignment: .firstTextBaseline, spacing: 5) {
                Text(Fmt.bytes(disk.available)).font(Theme.font(18, 620, tabular: true))
                Text("free of \(Fmt.bytes(disk.total))")
                    .font(Theme.caption)
                    .foregroundStyle(.secondary)
            }
            MeterBar(segments: [
                .init(color: Theme.wired, fraction: max(used - share, 0)),
                .init(color: Theme.appMemory, fraction: share),
            ], height: 5)
            if reclaimable > 0 {
                Text("\(Fmt.bytes(reclaimable)) could be cleared")
                    .font(Theme.font(10, 460))
                    .foregroundStyle(.secondary)
            }
            if let forecast {
                Text(Forecasting.line(forecast))
                    .font(Theme.font(10, 460))
                    .foregroundStyle(Forecasting.tint(forecast))
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
    }

    private var used: Double {
        disk.total == 0 ? 0 : Double(disk.used) / Double(disk.total)
    }

    private var share: Double {
        disk.total == 0 ? 0 : min(Double(reclaimable) / Double(disk.total), used)
    }
}

private struct GroupRow: View {
    var symbol: String
    var title: String
    var total: UInt64?
    var picked: UInt64
    var selected: Bool
    var action: () -> Void
    @State private var hovering = false

    var body: some View {
        Button(action: action) {
            HStack(spacing: 9) {
                Image(systemName: symbol)
                    .font(.system(size: 12, weight: .medium))
                    .frame(width: 16)
                    .foregroundStyle(selected ? Theme.appMemory : .secondary)
                VStack(alignment: .leading, spacing: 1) {
                    Text(title)
                        .font(Theme.font(12.5, selected ? 580 : 480))
                        .foregroundStyle(selected ? .primary : .secondary)
                        .lineLimit(1)
                    if picked > 0 {
                        Text("\(Fmt.bytes(picked)) picked")
                            .font(Theme.font(10, 500, tabular: true))
                            .foregroundStyle(Theme.appMemory)
                    }
                }
                Spacer(minLength: 4)
                Text(total.map(Fmt.bytes) ?? "–")
                    .font(Theme.font(11, 480, tabular: true))
                    .foregroundStyle(total == nil ? .tertiary : .secondary)
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 6)
            .background(
                RoundedRectangle(cornerRadius: 6, style: .continuous)
                    .fill(selected ? Theme.appMemory.opacity(0.14) : (hovering ? Theme.fill : .clear))
            )
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .onHover { hovering = $0 }
        .accessibilityAddTraits(selected ? .isSelected : [])
    }
}

// MARK: List pieces

private struct SectionHeading: View {
    var group: StorageGroup
    var items: [CleanupItem]
    var monitor: Monitor

    var body: some View {
        HStack(spacing: 7) {
            Image(systemName: group.symbol)
                .font(.system(size: 10, weight: .semibold))
                .foregroundStyle(.tertiary)
                .frame(width: 14)
            Text(group.title)
                .font(Theme.font(11.5, 600))
                .foregroundStyle(.secondary)
            Spacer(minLength: 4)
            Text(Fmt.bytes(items.reduce(0) { $0 + $1.sizeBytes }))
                .font(Theme.caption)
                .foregroundStyle(.secondary)
        }
        .padding(.horizontal, 8)
        .padding(.top, 12)
        .padding(.bottom, 4)
    }
}

struct StorageListRow: View {
    var item: CleanupItem
    var picked: Bool
    var focused: Bool
    var share: Double
    var onToggle: () -> Void
    var onFocus: () -> Void
    @State private var hovering = false

    var body: some View {
        HStack(alignment: .center, spacing: 10) {
            PickBox(picked: picked, enabled: item.isSelectable, label: item.title, action: onToggle)

            VStack(alignment: .leading, spacing: 2) {
                HStack(spacing: 6) {
                    Text(item.title)
                        .font(Theme.rowTitle)
                        .lineLimit(1)
                        .truncationMode(.middle)
                    RiskTag(risk: item.risk)
                    if item.projectActive == true {
                        Tag(text: "Active project", color: Theme.appMemory)
                    }
                }
                Text(subtitle)
                    .font(Theme.font(10.5, 440))
                    .foregroundStyle(item.isProtected ? Theme.warning : .secondary)
                    .lineLimit(1)
                    .truncationMode(.middle)
            }

            Spacer(minLength: 8)

            VStack(alignment: .trailing, spacing: 4) {
                Text(Fmt.bytes(item.sizeBytes)).font(Theme.number)
                Capsule()
                    .fill(Theme.track)
                    .frame(width: 56, height: 3)
                    .overlay(alignment: .leading) {
                        Capsule()
                            .fill(Theme.riskColor(item.risk).opacity(item.isSelectable ? 0.8 : 0.35))
                            .frame(width: max(56 * share, 3), height: 3)
                    }
                    .accessibilityHidden(true)
            }
        }
        .padding(.vertical, 7)
        .padding(.horizontal, 8)
        .background(
            RoundedRectangle(cornerRadius: 6, style: .continuous)
                .fill(focused ? Theme.appMemory.opacity(0.12) : (hovering ? Theme.fill : .clear))
        )
        .contentShape(RoundedRectangle(cornerRadius: 6, style: .continuous))
        .onTapGesture(count: 2) { onToggle() }
        .onTapGesture { onFocus() }
        .onHover { hovering = $0 }
        .opacity(item.isSelectable || item.isProtected ? 1 : 0.72)
        .accessibilityElement(children: .combine)
        .accessibilityAddTraits(focused ? .isSelected : [])
    }

    private var subtitle: String {
        if let heldBy = item.heldBy { return "\(heldBy) is using this right now" }
        var parts: [String] = [item.category]
        let now = Date()
        if item.isBusy(at: now) {
            parts.append("written to a few minutes ago")
        } else if let idle = item.idle(at: now) {
            parts.append(idle < 86_400 ? "used today" : "last used \(Fmt.duration(idle)) ago")
        }
        return parts.joined(separator: " · ")
    }
}

struct PickBox: View {
    var picked: Bool
    var enabled: Bool
    var label: String
    var action: () -> Void

    var body: some View {
        Button(action: action) {
            RoundedRectangle(cornerRadius: 3.5, style: .continuous)
                .fill(picked ? Theme.appMemory : Theme.track)
                .frame(width: 15, height: 15)
                .overlay {
                    if picked {
                        Image(systemName: "checkmark")
                            .font(.system(size: 8.5, weight: .bold))
                            .foregroundStyle(.white)
                    } else if !enabled {
                        Image(systemName: "minus")
                            .font(.system(size: 8, weight: .bold))
                            .foregroundStyle(.tertiary)
                    }
                }
        }
        .buttonStyle(.plain)
        .disabled(!enabled)
        .accessibilityLabel(picked ? "Unpick \(label)" : "Pick \(label)")
    }
}

struct RiskTag: View {
    var risk: Risk

    var body: some View {
        Tag(text: risk.label, color: Theme.riskColor(risk))
    }
}

struct Tag: View {
    var text: String
    var color: Color

    var body: some View {
        Text(text)
            .font(Theme.font(9.5, 560))
            .foregroundStyle(color)
            .padding(.horizontal, 4.5)
            .padding(.vertical, 1)
            .background(
                RoundedRectangle(cornerRadius: 3, style: .continuous)
                    .fill(color.opacity(0.12))
            )
            .fixedSize()
    }
}

private struct SearchField: View {
    @Binding var text: String

    var body: some View {
        HStack(spacing: 6) {
            Image(systemName: "magnifyingglass")
                .font(.system(size: 10.5, weight: .medium))
                .foregroundStyle(.tertiary)
            TextField("Search", text: $text)
                .textFieldStyle(.plain)
                .font(Theme.body)
            if !text.isEmpty {
                Button { text = "" } label: {
                    Image(systemName: "xmark.circle.fill")
                        .font(.system(size: 10.5))
                        .foregroundStyle(.tertiary)
                }
                .buttonStyle(.plain)
                .accessibilityLabel("Clear search")
            }
        }
        .padding(.horizontal, 8)
        .padding(.vertical, 5)
        .background(RoundedRectangle(cornerRadius: 6, style: .continuous).fill(Theme.fill))
    }
}

struct VerticalHairline: View {
    var body: some View {
        Rectangle().fill(Theme.hairline).frame(width: 1).ignoresSafeArea()
    }
}

// MARK: Inspector

struct StorageInspector: View {
    var monitor: Monitor
    var item: CleanupItem?
    var previewPeek: ContentPeek?
    @State private var peek: ContentPeek?
    @State private var peekPath: String?
    @Environment(\.staticRender) private var staticRender

    var body: some View {
        Group {
            if let item, staticRender {
                content(item)
                    .padding(.horizontal, 18)
                    .padding(.top, 10)
                    .frame(minHeight: 0, maxHeight: .infinity, alignment: .top)
                    .clipped()
                    .onAppear {
                        peekPath = item.path
                        peek = previewPeek
                    }
            } else if let item {
                ScrollView {
                    content(item)
                        .padding(.horizontal, 18)
                        .padding(.top, 10)
                        .padding(.bottom, 18)
                }
                .scrollBounceBehavior(.basedOnSize)
                .task(id: item.path) { await load(item.path) }
            } else {
                VStack(spacing: 5) {
                    Image(systemName: "sidebar.right")
                        .font(.system(size: 18, weight: .regular))
                        .foregroundStyle(.tertiary)
                    Text("Select a row to preview it")
                        .font(Theme.font(12.5, 560))
                    Text("You'll see what's inside and what clearing it does.")
                        .font(Theme.caption)
                        .foregroundStyle(.secondary)
                        .multilineTextAlignment(.center)
                }
                .padding(.horizontal, 24)
                .frame(maxWidth: .infinity, maxHeight: .infinity)
            }
        }
    }

    private func load(_ path: String) async {
        peek = nil
        peekPath = path
        let result = await Task.detached(priority: .userInitiated) { ContentPeek.load(path) }.value
        guard peekPath == path else { return }
        peek = result
    }

    @ViewBuilder
    private func content(_ item: CleanupItem) -> some View {
        VStack(alignment: .leading, spacing: 16) {
            VStack(alignment: .leading, spacing: 6) {
                HStack(spacing: 6) {
                    Image(systemName: item.group.symbol)
                        .font(.system(size: 10.5, weight: .medium))
                        .foregroundStyle(.secondary)
                    Text("\(item.group.title) · \(item.category)")
                        .font(Theme.caption)
                        .foregroundStyle(.secondary)
                        .lineLimit(1)
                }
                Text(item.title)
                    .font(Theme.font(15, 620))
                    .fixedSize(horizontal: false, vertical: true)
                HStack(alignment: .firstTextBaseline, spacing: 8) {
                    Text(Fmt.bytes(item.sizeBytes)).font(Theme.font(24, 620, tabular: true))
                    RiskTag(risk: item.risk)
                }
            }

            if let heldBy = item.heldBy {
                Callout(
                    symbol: "lock",
                    text: "\(heldBy) is using this right now, so Ballast leaves it alone.",
                    color: Theme.warning
                )
            }

            VStack(alignment: .leading, spacing: 8) {
                Fact(label: "Clearing it", value: item.risk.isSelectable ? item.outcome : "Not offered", emphasis: outcomeColor(item))
                Text(item.reason)
                    .font(Theme.body)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
                if let note = item.note {
                    Callout(symbol: "info.circle", text: note, color: Theme.appMemory)
                }
            }

            VStack(alignment: .leading, spacing: 7) {
                Fact(label: "Last used", value: lastUsed(item))
                if let root = item.projectRoot {
                    Fact(label: "Project", value: projectLine(item, root: root))
                }
                VStack(alignment: .leading, spacing: 3) {
                    Text("Location").font(Theme.caption).foregroundStyle(.secondary)
                    Text(item.path.replacingOccurrences(of: NSHomeDirectory(), with: "~"))
                        .font(Theme.font(10.5, 440))
                        .textSelection(.enabled)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }

            inside(item)

            HStack(spacing: 8) {
                if item.isSelectable {
                    PrimaryButton(title: monitor.selection.contains(item.id) ? "Unpick" : "Pick") {
                        monitor.toggle(item)
                    }
                }
                if item.action == .removePath || isAndroid(item) {
                    QuietButton(title: "Show in Finder") { monitor.revealInFinder(item.path) }
                }
                Spacer(minLength: 0)
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
    }

    @ViewBuilder
    private func inside(_ item: CleanupItem) -> some View {
        if peekPath == item.path, let peek {
            if !peek.images.isEmpty {
                VStack(alignment: .leading, spacing: 7) {
                    Text("Latest images").font(Theme.font(11.5, 580)).foregroundStyle(.secondary)
                    LazyVGrid(columns: Array(repeating: GridItem(.flexible(), spacing: 6), count: 3), spacing: 6) {
                        ForEach(peek.images, id: \.self) { path in
                            Thumbnail(path: path)
                        }
                    }
                }
            }
            if !peek.entries.isEmpty {
                VStack(alignment: .leading, spacing: 6) {
                    Text("Biggest inside").font(Theme.font(11.5, 580)).foregroundStyle(.secondary)
                    let largest = max(peek.entries.first?.sizeBytes ?? 1, 1)
                    ForEach(peek.entries) { entry in
                        HStack(spacing: 7) {
                            Image(systemName: entry.isDirectory ? "folder" : "doc")
                                .font(.system(size: 10))
                                .foregroundStyle(.tertiary)
                                .frame(width: 12)
                            Text(entry.name)
                                .font(Theme.font(11, 460))
                                .lineLimit(1)
                                .truncationMode(.middle)
                            Spacer(minLength: 6)
                            Capsule()
                                .fill(Theme.track)
                                .frame(width: 36, height: 3)
                                .overlay(alignment: .leading) {
                                    Capsule().fill(Theme.appMemory.opacity(0.6))
                                        .frame(width: max(36 * Double(entry.sizeBytes) / Double(largest), 2), height: 3)
                                }
                            Text(Fmt.bytes(entry.sizeBytes))
                                .font(Theme.font(10.5, 480, tabular: true))
                                .foregroundStyle(.secondary)
                                .frame(width: 58, alignment: .trailing)
                        }
                    }
                    if peek.hiddenCount > 0 {
                        Text("and \(peek.hiddenCount) more · \(Fmt.bytes(peek.hiddenBytes))")
                            .font(Theme.font(10, 440))
                            .foregroundStyle(.tertiary)
                    }
                }
            }
        } else if peekPath == item.path {
            HStack(spacing: 6) {
                ProgressView().controlSize(.small).scaleEffect(0.7).frame(width: 12, height: 12)
                Text("Looking inside…").font(Theme.caption).foregroundStyle(.secondary)
            }
        }
    }

    private func isAndroid(_ item: CleanupItem) -> Bool {
        if case .androidVirtualDevice = item.action { return true }
        return false
    }

    private func outcomeColor(_ item: CleanupItem) -> Color {
        guard item.risk.isSelectable else { return .secondary }
        return item.usesTrash ? Theme.appMemory : Theme.critical
    }

    private func lastUsed(_ item: CleanupItem) -> String {
        guard let idle = item.idle(at: Date()) else { return "Unknown" }
        if idle < 86_400 { return "Today" }
        return "\(Fmt.duration(idle)) ago"
    }

    private func projectLine(_ item: CleanupItem, root: String) -> String {
        let name = root.replacingOccurrences(of: NSHomeDirectory() + "/", with: "")
        switch item.projectActive {
        case true?: return "\(name), worked on in the last \(Int(monitor.prefs.activeProjectDays)) days"
        case false?: return "\(name), quiet for \(Int(monitor.prefs.activeProjectDays))+ days"
        case nil: return name
        }
    }
}

private struct Fact: View {
    var label: String
    var value: String
    var emphasis: Color?

    var body: some View {
        HStack(alignment: .firstTextBaseline, spacing: 8) {
            Text(label)
                .font(Theme.caption)
                .foregroundStyle(.secondary)
                .frame(width: 74, alignment: .leading)
            Text(value)
                .font(Theme.font(11.5, emphasis == nil ? 460 : 560))
                .foregroundStyle(emphasis ?? .primary)
                .fixedSize(horizontal: false, vertical: true)
            Spacer(minLength: 0)
        }
    }
}

private struct Callout: View {
    var symbol: String
    var text: String
    var color: Color

    var body: some View {
        HStack(alignment: .firstTextBaseline, spacing: 7) {
            Image(systemName: symbol)
                .font(.system(size: 10.5, weight: .medium))
                .foregroundStyle(color)
            Text(text)
                .font(Theme.caption)
                .foregroundStyle(.primary.opacity(0.8))
                .fixedSize(horizontal: false, vertical: true)
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 8)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(RoundedRectangle(cornerRadius: 7, style: .continuous).fill(color.opacity(0.09)))
    }
}

private struct Thumbnail: View {
    var path: String
    @State private var image: NSImage?
    @State private var hovering = false

    var body: some View {
        Button {
            NSWorkspace.shared.open(URL(fileURLWithPath: path))
        } label: {
            RoundedRectangle(cornerRadius: 6, style: .continuous)
                .fill(Theme.fill)
                .aspectRatio(1, contentMode: .fit)
                .overlay {
                    if let image {
                        Image(nsImage: image)
                            .resizable()
                            .scaledToFill()
                    }
                }
                .clipShape(RoundedRectangle(cornerRadius: 6, style: .continuous))
                .opacity(hovering ? 0.85 : 1)
        }
        .buttonStyle(.plain)
        .onHover { hovering = $0 }
        .help((path as NSString).lastPathComponent)
        .accessibilityLabel("Open \((path as NSString).lastPathComponent)")
        .task(id: path) {
            let cgImage = await Task.detached(priority: .utility) { Self.thumbnail(path) }.value
            image = cgImage.map { NSImage(cgImage: $0, size: NSSize(width: $0.width, height: $0.height)) }
        }
    }

    nonisolated static func thumbnail(_ path: String) -> CGImage? {
        guard let source = CGImageSourceCreateWithURL(URL(fileURLWithPath: path) as CFURL, nil) else { return nil }
        let options: [CFString: Any] = [
            kCGImageSourceCreateThumbnailFromImageAlways: true,
            kCGImageSourceThumbnailMaxPixelSize: 240,
            kCGImageSourceCreateThumbnailWithTransform: true,
        ]
        return CGImageSourceCreateThumbnailAtIndex(source, 0, options as CFDictionary)
    }
}
