import SwiftUI

struct AnalyzePane: View {
    @Bindable var model: AnalyzeModel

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
            SectionHeader(title: "Analyze") {
                if model.isScanning {
                    QuietButton(title: "Stop", tint: .secondary) { model.cancel() }
                } else if model.root != nil {
                    QuietButton(title: "Rescan", tint: Theme.appMemory) { model.scan() }
                }
            }
            if let root = model.root {
                HStack(alignment: .lastTextBaseline, spacing: 7) {
                    Text(Fmt.bytes(root.size)).font(Theme.display)
                    Text("in your home folder").font(Theme.body).foregroundStyle(.secondary)
                }
            }
            if model.isScanning, let progress = model.progress {
                ScanLine(
                    text: progress.current.isEmpty
                        ? "Measuring your home folder"
                        : "\(model.tilde(progress.current)) · \(progress.files.formatted()) files · \(Fmt.bytes(progress.bytes))",
                    fraction: nil
                )
            } else if model.root == nil {
                Text("Maps the biggest folders and files in your home folder so you can see where the space went. Nothing is changed.")
                    .font(Theme.body).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                PrimaryButton(title: "Scan home folder") { model.scan() }
            }
        }
    }

    @ViewBuilder
    private var content: some View {
        if model.root != nil {
            VStack(alignment: .leading, spacing: 9) {
                Segmented(
                    options: [(AnalyzeModel.Mode.folders, "Folders"), (.large, "Large files")],
                    selection: $model.mode
                )
                if model.mode == .folders { folders } else { largeFiles }
            }
        }
    }

    private var crumbs: some View {
        HStack(spacing: 3) {
            Button { model.jump(to: 0) } label: { crumb("Home", current: model.trail.isEmpty) }
                .buttonStyle(.plain)
            ForEach(Array(model.trail.enumerated()), id: \.offset) { index, name in
                Image(systemName: "chevron.right").font(.system(size: 7, weight: .semibold)).foregroundStyle(.tertiary)
                Button { model.jump(to: index + 1) } label: { crumb(name, current: index == model.trail.count - 1) }
                    .buttonStyle(.plain)
            }
            Spacer(minLength: 0)
        }
    }

    private func crumb(_ title: String, current: Bool) -> some View {
        Text(title)
            .font(Theme.font(11, current ? 580 : 460))
            .foregroundStyle(current ? .primary : .secondary)
            .lineLimit(1)
    }

    @ViewBuilder
    private var folders: some View {
        crumbs
        if let node = model.current {
            if node.children.isEmpty {
                Text("Nothing big in here.").font(Theme.body).foregroundStyle(.secondary).padding(.vertical, 6)
            } else {
                ListContainer(maxHeight: 340) {
                    ForEach(Array(node.children.enumerated()), id: \.offset) { index, child in
                        if index > 0 { Hairline() }
                        NodeRow(child: child, parent: node, model: model)
                    }
                }
                .card()
            }
        }
    }

    @ViewBuilder
    private var largeFiles: some View {
        if model.large.isEmpty {
            Text("No single file over 200 MB.").font(Theme.body).foregroundStyle(.secondary).padding(.vertical, 6)
        } else {
            ListContainer(maxHeight: 340) {
                ForEach(Array(model.large.enumerated()), id: \.element.path) { index, file in
                    if index > 0 { Hairline() }
                    LargeFileRow(file: file, model: model)
                }
            }
            .card()
        }
    }
}

private struct NodeRow: View {
    var child: DiskNode
    var parent: DiskNode
    @Bindable var model: AnalyzeModel
    @State private var hovering = false

    private var path: String { model.path(of: child) }
    private var canOpen: Bool { child.isDir && !child.isOther && !child.children.isEmpty }
    private var share: Double { Double(child.size) / Double(max(parent.size, 1)) }

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 9) {
                IconSquare(
                    symbol: child.isOther ? "ellipsis" : child.isDir ? "folder.fill" : "doc.fill",
                    color: child.isOther ? Theme.wired : child.isDir ? Theme.appMemory : Theme.cached,
                    size: 22
                )
                VStack(alignment: .leading, spacing: 3) {
                    Text(child.isOther ? "\(child.other) smaller items" : child.name)
                        .font(Theme.rowTitle).lineLimit(1).truncationMode(.middle)
                    Capsule().fill(Theme.track).frame(height: 3)
                        .overlay(alignment: .leading) {
                            GeometryReader { proxy in
                                Capsule().fill(Theme.appMemory.opacity(0.75))
                                    .frame(width: max(proxy.size.width * share, 3))
                            }
                        }
                }
                Spacer(minLength: 6)
                if hovering, !child.isOther {
                    QuietButton(title: "Show") { model.reveal(path) }
                    if model.refusal(for: path) == nil {
                        QuietButton(title: "Trash", tint: Theme.critical) { model.confirming = path }
                    }
                }
                Text(Fmt.bytes(child.size)).font(Theme.number)
                Image(systemName: "chevron.right")
                    .font(.system(size: 8, weight: .semibold)).foregroundStyle(.tertiary)
                    .opacity(canOpen ? 1 : 0)
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 7)
            .background(hovering ? Theme.fill : .clear)
            .contentShape(Rectangle())
            .onTapGesture { model.open(child) }
            .onHover { hovering = $0 }

            if model.confirming == path {
                ConfirmTrash(name: child.name, size: child.size, isFolder: child.isDir,
                             confirm: { model.trash(path) }, cancel: { model.confirming = nil })
            }
        }
    }
}

private struct LargeFileRow: View {
    var file: LargeFile
    @Bindable var model: AnalyzeModel
    @State private var hovering = false

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 9) {
                IconSquare(symbol: "doc.fill", color: Theme.cached, size: 22)
                VStack(alignment: .leading, spacing: 1.5) {
                    Text((file.path as NSString).lastPathComponent).font(Theme.rowTitle).lineLimit(1).truncationMode(.middle)
                    Text(model.tilde((file.path as NSString).deletingLastPathComponent))
                        .font(Theme.caption).foregroundStyle(.secondary).lineLimit(1).truncationMode(.head)
                }
                Spacer(minLength: 6)
                if hovering {
                    QuietButton(title: "Show") { model.reveal(file.path) }
                    if model.refusal(for: file.path) == nil {
                        QuietButton(title: "Trash", tint: Theme.critical) { model.confirming = file.path }
                    }
                }
                Text(Fmt.bytes(file.bytes)).font(Theme.number)
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 7)
            .background(hovering ? Theme.fill : .clear)
            .onHover { hovering = $0 }

            if model.confirming == file.path {
                ConfirmTrash(name: (file.path as NSString).lastPathComponent, size: file.bytes, isFolder: false,
                             confirm: { model.trash(file.path) }, cancel: { model.confirming = nil })
            }
        }
    }
}

private struct ConfirmTrash: View {
    var name: String
    var size: UInt64
    var isFolder: Bool
    var confirm: () -> Void
    var cancel: () -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 7) {
            Text("Move \(name)\(isFolder ? " and everything in it" : "") (\(Fmt.bytes(size))) to the Trash? You can put it back from there.")
                .font(Theme.body).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            HStack(spacing: 8) {
                PrimaryButton(title: "Move to Trash", tint: Theme.critical, action: confirm)
                QuietButton(title: "Cancel", action: cancel)
            }
        }
        .padding(.horizontal, 10)
        .padding(.bottom, 10)
        .padding(.leading, 31)
    }
}
