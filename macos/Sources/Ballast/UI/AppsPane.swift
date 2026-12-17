import SwiftUI

struct AppsPane: View {
    @Bindable var model: AppsModel

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            header
            SectionGap()
            content
        }
        .onAppear { model.scanIfNeeded() }
    }

    private var header: some View {
        VStack(alignment: .leading, spacing: 10) {
            SectionHeader(title: "Apps") {
                if model.isScanning {
                    QuietButton(title: "Stop", tint: .secondary) { model.cancelScan() }
                } else if !model.apps.isEmpty {
                    QuietButton(title: "Rescan", tint: Theme.appMemory) { model.scan() }
                }
            }

            if model.apps.isEmpty {
                if let progress = model.progress {
                    ScanLine(text: "Reading \(progress.current) · \(progress.done) of \(progress.total)",
                             fraction: Double(progress.done) / Double(max(progress.total, 1)))
                } else if model.isScanning {
                    ScanLine(text: "Finding your apps", fraction: nil)
                } else {
                    Text("No apps found in Applications.")
                        .font(Theme.body).foregroundStyle(.secondary)
                }
            } else {
                HStack(alignment: .lastTextBaseline, spacing: 7) {
                    Text(Fmt.bytes(model.totalBytes)).font(Theme.display)
                    Text("across \(model.apps.count) apps and their data")
                        .font(Theme.body).foregroundStyle(.secondary)
                }
                if !model.unusedApps.isEmpty {
                    Button { model.filter = .unused } label: {
                        FlaggedText(text: "\(model.unusedApps.count) not opened in \(AppsModel.unusedDays / 30) months · \(Fmt.bytes(model.unusedBytes)). Show them",
                                    symbol: "clock.fill")
                    }
                    .buttonStyle(.plain)
                }
                if let progress = model.progress {
                    ScanLine(text: "Refreshing · \(progress.done) of \(progress.total)",
                             fraction: Double(progress.done) / Double(max(progress.total, 1)))
                }
            }
        }
    }

    @ViewBuilder
    private var content: some View {
        if !model.apps.isEmpty {
            VStack(alignment: .leading, spacing: 9) {
                HStack(spacing: 8) {
                    Segmented(
                        options: [(AppsModel.Filter.all, "All"), (.unused, "Unused")],
                        selection: $model.filter
                    )
                    Segmented(
                        options: [(AppsModel.Sort.size, "Size"), (.recent, "Recent"), (.name, "A–Z")],
                        selection: $model.sort
                    )
                    Spacer(minLength: 0)
                }
                SearchBox(text: $model.query, prompt: "Find an app")

                let rows = model.visible
                if rows.isEmpty {
                    Text(model.filter == .unused ? "Everything has been opened lately." : "Nothing matches.")
                        .font(Theme.body).foregroundStyle(.secondary).padding(.vertical, 8)
                } else {
                    ListContainer(maxHeight: 330) {
                        ForEach(Array(rows.enumerated()), id: \.element.id) { index, app in
                            if index > 0 { Hairline() }
                            AppRow(app: app, model: model)
                        }
                    }
                    .card()
                }
            }
        }
    }
}

struct ScanLine: View {
    var text: String
    var fraction: Double?

    var body: some View {
        VStack(alignment: .leading, spacing: 5) {
            HStack(spacing: 6) {
                ProgressView().controlSize(.small).scaleEffect(0.7).frame(width: 12, height: 12)
                Text(text).font(Theme.caption).foregroundStyle(.secondary).lineLimit(1).truncationMode(.middle)
            }
            if let fraction {
                MeterBar(segments: [.init(color: Theme.appMemory, fraction: fraction)], height: 3)
            }
        }
    }
}

struct SearchBox: View {
    @Binding var text: String
    var prompt: String

    var body: some View {
        HStack(spacing: 5) {
            Image(systemName: "magnifyingglass")
                .font(.system(size: 9, weight: .medium)).foregroundStyle(.tertiary)
            TextField(prompt, text: $text)
                .textFieldStyle(.plain).font(Theme.caption)
            if !text.isEmpty {
                Button { text = "" } label: {
                    Image(systemName: "xmark.circle.fill").font(.system(size: 9)).foregroundStyle(.tertiary)
                }
                .buttonStyle(.plain)
                .accessibilityLabel("Clear")
            }
        }
        .padding(.horizontal, 7)
        .padding(.vertical, 5)
        .background(RoundedRectangle(cornerRadius: 6, style: .continuous).fill(Theme.fill))
    }
}

private struct AppRow: View {
    var app: InstalledApp
    @Bindable var model: AppsModel
    @State private var hovering = false

    private var isOpen: Bool { model.expanded == app.id }

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            Button {
                model.confirming = nil
                model.expanded = isOpen ? nil : app.id
            } label: {
                HStack(spacing: 9) {
                    AppIcon(bundlePath: app.path, size: 26)
                    VStack(alignment: .leading, spacing: 1.5) {
                        Text(app.name).font(Theme.rowTitle).lineLimit(1)
                        if isUnused {
                            FlaggedText(text: subtitle, symbol: "clock.fill", wraps: false)
                        } else {
                            Text(subtitle).font(Theme.caption).foregroundStyle(.secondary).lineLimit(1)
                        }
                    }
                    Spacer(minLength: 6)
                    Text(Fmt.bytes(app.totalBytes)).font(Theme.number)
                    Image(systemName: "chevron.right")
                        .font(.system(size: 8, weight: .semibold))
                        .foregroundStyle(.tertiary)
                        .rotationEffect(.degrees(isOpen ? 90 : 0))
                }
                .padding(.horizontal, 10)
                .padding(.vertical, 7)
                .contentShape(Rectangle())
                .background(hovering ? Theme.fill : .clear)
            }
            .buttonStyle(.plain)
            .onHover { hovering = $0 }
            .accessibilityLabel("\(app.name), \(Fmt.bytes(app.totalBytes))")
            .accessibilityHint(isOpen ? "Collapse details" : "Show details")

            if isOpen { details }
        }
    }

    private var subtitle: String {
        var parts: [String] = []
        if let locked = app.lockedReason { parts.append(locked) }
        else if let last = app.lastUsed { parts.append("Opened " + Self.relative.localizedString(for: last, relativeTo: Date())) }
        else { parts.append("Never opened") }
        if app.isMenuBarApp { parts.append("menu bar") }
        return parts.joined(separator: " · ")
    }

    private var isUnused: Bool {
        app.lockedReason == nil && app.isUnused(since: AppsModel.unusedDays)
    }

    private static let relative: RelativeDateTimeFormatter = {
        let formatter = RelativeDateTimeFormatter()
        formatter.unitsStyle = .full
        return formatter
    }()

    private var details: some View {
        VStack(alignment: .leading, spacing: 8) {
            Legend(items: [
                (Theme.appMemory, "App", Fmt.bytes(app.bytes)),
                (Theme.compressed, "Its data", Fmt.bytes(app.dataBytes)),
            ])
            if !app.version.isEmpty {
                Text("Version \(app.version) · \(app.bundleID)")
                    .font(Theme.caption).foregroundStyle(.tertiary).lineLimit(1).truncationMode(.middle)
            }
            if !app.leftovers.isEmpty {
                VStack(alignment: .leading, spacing: 3) {
                    ForEach(app.leftovers, id: \.path) { item in
                        HStack(spacing: 6) {
                            Text(Self.tilde(item.path))
                                .font(Theme.caption).foregroundStyle(.secondary)
                                .lineLimit(1).truncationMode(.middle)
                            Spacer(minLength: 4)
                            Text(Fmt.bytes(item.bytes)).font(Theme.caption).foregroundStyle(.secondary)
                        }
                    }
                }
            }
            actions
        }
        .padding(.horizontal, 10)
        .padding(.bottom, 10)
        .padding(.leading, 35)
    }

    @ViewBuilder
    private var actions: some View {
        if model.removing == app.id {
            ScanLine(text: "Moving to the Trash", fraction: nil)
        } else if model.confirming == app.id {
            VStack(alignment: .leading, spacing: 7) {
                Text("Move \(app.name) and \(app.leftovers.count) data \(app.leftovers.count == 1 ? "item" : "items") to the Trash? You can put them back from there.")
                    .font(Theme.body).foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
                HStack(spacing: 8) {
                    PrimaryButton(title: "Move to Trash", tint: Theme.critical) { model.uninstall(app) }
                    QuietButton(title: "Cancel") { model.confirming = nil }
                }
            }
        } else {
            HStack(spacing: 8) {
                QuietButton(title: "Show in Finder", tint: Theme.appMemory) { model.reveal(app.path) }
                if app.lockedReason == nil {
                    QuietButton(title: "Uninstall", tint: Theme.critical) { model.confirming = app.id }
                }
            }
        }
    }

    private static func tilde(_ path: String) -> String {
        let home = NSHomeDirectory()
        return path.hasPrefix(home) ? "~" + path.dropFirst(home.count) : path
    }
}
