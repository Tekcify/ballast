import Foundation

/// Last line of defence before anything is removed. Built from the same target
/// list the scanner uses, so a path that no target could have produced is refused
/// even if it reached the cleaner some other way.
nonisolated struct DeletionGuard: Sendable {
    private enum Kind: Sendable {
        case exact
        /// Any child of the base, except names the target leaves out.
        case children(excluding: Set<String>)
        case nested(depth: Int, leaf: String?, excluding: Set<String>)
        case suffix(String)
        /// Children whose name ends in `suffix` and in none of `excluding`.
        case namedChildren(suffix: String, excluding: [String])
        /// Children named like an IDE version folder, such as WebStorm2024.1.
        case versionChildren
    }

    private struct Rule: Sendable {
        var base: String
        var kind: Kind

        var isExplicit: Bool {
            if case .suffix = kind { return false }
            return true
        }

        func matches(_ path: String) -> Bool {
            switch kind {
            // A target naming one folder or file allows that path and nothing
            // inside or beside it. The Trash is emptied through its own path,
            // never child by child, so it needs nothing more.
            case .exact:
                return path == base
            case .children(let excluded):
                let name = (path as NSString).lastPathComponent
                return (path as NSString).deletingLastPathComponent == base && !excluded.contains(name)
            case .nested(let depth, let leaf, let excluded):
                guard path.hasPrefix(base + "/") else { return false }
                let parts = path.dropFirst(base.count + 1).split(separator: "/")
                guard parts.count == depth, let last = parts.last.map(String.init) else { return false }
                guard !excluded.contains(last) else { return false }
                return leaf.map { last == $0 } ?? true
            case .namedChildren(let suffix, let excluded):
                let name = (path as NSString).lastPathComponent
                return (path as NSString).deletingLastPathComponent == base
                    && name.hasSuffix(suffix) && !excluded.contains(where: name.hasSuffix)
            case .versionChildren:
                let name = (path as NSString).lastPathComponent
                return (path as NSString).deletingLastPathComponent == base && CleanupTarget.versionFolder(name) != nil
            case .suffix(let suffix):
                return path.hasPrefix(base + "/") && path.hasSuffix(suffix)
            }
        }
    }

    private let home: String
    private let rules: [Rule]

    /// Top level directories that hold real work and must never be a delete root.
    private static let protectedTop: Set<String> = [
        "Documents", "Desktop", "Pictures", "Movies", "Music", "Public", "Applications",
        "Library", "Sites", "Dropbox", "iCloud Drive (Archive)",
        ".ssh", ".gnupg", ".aws", ".config", ".kube", ".docker",
        ".codex", ".claude", ".cursor", ".agents", ".openai",
    ]

    /// Directory names that are off limits wherever they appear, not just at the
    /// top of the home folder. These hold local assistant instructions, memory
    /// and credentials, and nothing inside them is a cache worth reclaiming.
    private static let forbiddenComponents: Set<String> = [
        ".git", ".ssh", ".gnupg", ".aws", ".kube",
        ".codex", ".claude", ".cursor", ".agents", ".openai",
    ]

    init(home: String, targets: [CleanupTarget]) {
        self.home = home
        var rules: [Rule] = []

        for target in targets where target.risk.isSelectable {
            switch target.shape {
            case .directory(let path), .file(let path):
                rules.append(Rule(base: path, kind: .exact))
            case .children(let base):
                rules.append(Rule(base: base, kind: .children(excluding: target.excludedChildren)))
            case .nested(let base, let depth, let leaf):
                rules.append(Rule(base: base, kind: .nested(depth: depth, leaf: leaf, excluding: target.excludedChildren)))
            case .namedChildren(let base, let suffix, let excluding):
                rules.append(Rule(base: base, kind: .namedChildren(suffix: suffix, excluding: excluding)))
            case .olderVersions(let base):
                // Any version folder, never another name such as Toolbox; the
                // scanner offers only the older versions.
                rules.append(Rule(base: base, kind: .versionChildren))
            case .search(let roots, let names, _):
                for root in roots {
                    for name in names { rules.append(Rule(base: root, kind: .suffix("/" + name))) }
                }
            case .inventory(.androidVirtualDevices):
                rules.append(Rule(base: home + "/.android/avd", kind: .children(excluding: [])))
            case .inventory(.androidSystemImages):
                rules.append(Rule(
                    base: CleanupTarget.androidSDK(home: home) + "/system-images",
                    kind: .nested(depth: 3, leaf: nil, excluding: [])
                ))
            case .inventory(.simulatorDevices), .inventory(.simulatorRuntimes):
                break
            }
        }
        self.rules = rules
    }

    /// Returns nil when the path may be deleted, otherwise the reason it may not.
    func rejection(for rawPath: String) -> String? {
        guard rawPath.hasPrefix("/") else { return "not an absolute path" }
        guard !rawPath.contains("..") else { return "contains a parent reference" }

        let path = URL(fileURLWithPath: rawPath).standardizedFileURL.resolvingSymlinksInPath().path
        let root = URL(fileURLWithPath: home).resolvingSymlinksInPath().path

        guard path != root else { return "the home folder itself" }
        guard path.hasPrefix(root + "/") else { return "outside the home folder" }

        let relative = path.dropFirst(root.count + 1).split(separator: "/").map(String.init)
        // ~/.Trash is the one depth-one exception. The cleaner only ever empties
        // its contents, it never removes the folder itself.
        guard relative.count >= 2 || relative == [".Trash"] else {
            return "too close to the top of the home folder"
        }
        guard let first = relative.first else { return "unreadable path" }

        let matching = rules.filter { $0.matches(path) }
        let explicit = matching.first(where: \.isExplicit)

        if first != ".Trash", Self.protectedTop.contains(first) {
            let allowed = first == "Library" ? !matching.isEmpty : explicit != nil
            if !allowed { return "inside \(first), which Ballast never deletes from" }
        }

        let checked: [String]
        if let explicit, path.hasPrefix(explicit.base + "/") {
            checked = path.dropFirst(explicit.base.count + 1).split(separator: "/").map(String.init)
        } else {
            checked = relative
        }
        if let forbidden = checked.first(where: { Self.forbiddenComponents.contains($0) }) {
            return "inside \(forbidden), which Ballast never deletes from"
        }
        guard !matching.isEmpty else { return "not a path Ballast knows how to clean" }
        return nil
    }

    /// How a scanned item should be offered. Anything the guard would refuse at
    /// clean time, such as a project cache under ~/Desktop or ~/Documents, is
    /// still measured but kept, so it is never ticked and then refused.
    func offer(_ risk: Risk, reason: String, for path: String) -> (risk: Risk, reason: String) {
        guard risk.isSelectable, let refusal = rejection(for: path) else { return (risk, reason) }
        let brief = refusal.replacingOccurrences(of: ", which Ballast never deletes from", with: "")
        return (.reportOnly, brief.prefix(1).uppercased() + brief.dropFirst() + ".")
    }
}
