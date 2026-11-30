import Foundation
import Darwin

nonisolated struct DiskNode: Sendable, Hashable {
    var name: String
    var size: UInt64
    var isDir: Bool
    var other: Int = 0
    var children: [DiskNode] = []

    var isOther: Bool { other > 0 }
}

nonisolated struct LargeFile: Sendable, Hashable {
    var path: String
    var bytes: UInt64
}

nonisolated final class ScanCounters: @unchecked Sendable {
    private let lock = NSLock()
    private var files = 0
    private var bytes: UInt64 = 0
    private var current = ""
    private var stopped = false

    func add(files: Int, bytes: UInt64) {
        lock.lock(); self.files += files; self.bytes += bytes; lock.unlock()
    }
    func setCurrent(_ path: String) { lock.lock(); current = path; lock.unlock() }
    func cancel() { lock.lock(); stopped = true; lock.unlock() }
    var isCancelled: Bool { lock.lock(); defer { lock.unlock() }; return stopped }
    func snapshot() -> (files: Int, bytes: UInt64, current: String) {
        lock.lock(); defer { lock.unlock() }
        return (files, bytes, current)
    }
}

/// A size tree of the home folder, pruned to what matters, plus its largest files.
nonisolated enum DiskAnalyzer {
    static let minNode: UInt64 = 50_000_000
    static let maxDepth = 6
    static let maxChildren = 20
    static let largeFile: UInt64 = 200_000_000
    static let maxLarge = 40
    static let skipped: Set<String> = ["Library/CloudStorage"]

    private final class LargeBox: @unchecked Sendable {
        private let lock = NSLock()
        private(set) var files: [LargeFile] = []
        func add(_ file: LargeFile) { lock.lock(); files.append(file); lock.unlock() }
    }

    struct Result: Sendable {
        var root: DiskNode
        var large: [LargeFile]
    }

    static func scan(home: String = NSHomeDirectory(), counters: ScanCounters) -> Result? {
        var rootStat = stat()
        guard lstat(home, &rootStat) == 0 else { return nil }
        let device = rootStat.st_dev
        let large = LargeBox()
        let entries = (try? FileManager.default.contentsOfDirectory(atPath: home)) ?? []

        let lock = NSLock()
        var top: [DiskNode] = []
        DispatchQueue.concurrentPerform(iterations: entries.count) { index in
            guard !counters.isCancelled else { return }
            let name = entries[index]
            if let node = visit(path: home + "/" + name, name: name, relative: name, depth: 1,
                                device: device, large: large, counters: counters) {
                lock.lock(); top.append(node); lock.unlock()
            }
        }
        guard !counters.isCancelled else { return nil }

        top.sort { $0.size > $1.size }
        prune(&top, depth: 0)
        let size = top.reduce(0) { $0 + $1.size } + UInt64(rootStat.st_blocks) * 512
        let biggest = large.files.sorted { $0.bytes > $1.bytes }.prefix(maxLarge)
        return Result(root: DiskNode(name: "Home", size: size, isDir: true, children: top), large: Array(biggest))
    }

    private static func visit(
        path: String, name: String, relative: String, depth: Int, device: dev_t,
        large: LargeBox, counters: ScanCounters
    ) -> DiskNode? {
        var info = stat()
        guard lstat(path, &info) == 0 else { return nil }
        let own = UInt64(info.st_blocks) * 512
        let kind = info.st_mode & S_IFMT
        if kind == S_IFDIR {
            guard info.st_dev == device else { return nil }
            if skipped.contains(relative) {
                return DiskNode(name: name + " (cloud, not scanned)", size: 0, isDir: true)
            }
            counters.add(files: 0, bytes: own)
            if depth <= 3 { counters.setCurrent(path) }
            var node = walk(path: path, name: name, relative: relative, depth: depth, device: device, large: large, counters: counters)
            node.size += own
            return node
        }
        counters.add(files: 1, bytes: own)
        if own >= largeFile, kind == S_IFREG { large.add(LargeFile(path: path, bytes: own)) }
        return DiskNode(name: name, size: own, isDir: false)
    }

    private static func walk(
        path: String, name: String, relative: String, depth: Int, device: dev_t,
        large: LargeBox, counters: ScanCounters
    ) -> DiskNode {
        let entries = (try? FileManager.default.contentsOfDirectory(atPath: path)) ?? []
        var children: [DiskNode] = []
        for entry in entries {
            if counters.isCancelled { break }
            if let child = visit(path: path + "/" + entry, name: entry, relative: relative + "/" + entry,
                                 depth: depth + 1, device: device, large: large, counters: counters) {
                children.append(child)
            }
        }
        let size = children.reduce(0) { $0 + $1.size }
        children.sort { $0.size > $1.size }
        prune(&children, depth: depth)
        return DiskNode(name: name, size: size, isDir: true, children: children)
    }

    /// Keep the biggest children and fold the rest into one "smaller items" node.
    static func prune(_ children: inout [DiskNode], depth: Int) {
        if depth >= maxDepth {
            let count = children.count
            let size = children.reduce(0) { $0 + $1.size }
            children = count > 0 ? [DiskNode(name: "", size: size, isDir: false, other: count)] : []
            return
        }
        var keep = 0
        for child in children.prefix(maxChildren) {
            guard child.size >= minNode else { break }
            keep += 1
        }
        let rest = children[keep...]
        children = Array(children[..<keep])
        if !rest.isEmpty {
            children.append(DiskNode(name: "", size: rest.reduce(0) { $0 + $1.size }, isDir: false, other: rest.count))
        }
    }

    /// Removes the item at `components` (relative to home) and fixes ancestor sizes.
    @discardableResult
    static func remove(_ components: [String], from node: inout DiskNode) -> UInt64 {
        guard let first = components.first,
              let index = node.children.firstIndex(where: { !$0.isOther && $0.name == first })
        else { return 0 }
        let removed: UInt64
        if components.count == 1 {
            removed = node.children.remove(at: index).size
        } else {
            removed = remove(Array(components.dropFirst()), from: &node.children[index])
        }
        node.size = node.size > removed ? node.size - removed : 0
        return removed
    }
}

nonisolated enum TrashGuard {
    static let homeEssentials: Set<String> = [
        "applications", "desktop", "documents", "downloads", "library", "movies", "music", "pictures", "public",
        ".trash", ".ssh", ".gnupg", ".config", ".local", ".zshrc", ".bashrc", ".zprofile", ".bash_profile",
        ".profile", ".gitconfig", ".cargo", ".rustup", ".claude", ".codex", ".orbstack", ".docker", ".kube",
        ".aws", ".zsh_history", ".bash_history", ".netrc", ".npmrc", ".gemini", ".cursor", ".agents", ".openai",
    ]
    static let packageExtensions: Set<String> = [
        "photoslibrary", "musiclibrary", "fcpbundle", "logicx", "imovielibrary", "pvm", "utm", "vmwarevm",
        "sparsebundle", "app", "tvlibrary", "aplibrary", "migratedphotolibrary",
    ]
    static let appSupportEssentials: Set<String> = [
        "addressbook", "callhistorydb", "callhistorytransactions", "knowledge", "fileprovider", "clouddocs",
        "icloud", "mobilesync", "dock", "com.apple.tcc", "com.apple.sharedfilelist", "steam", "epic",
    ]
    static let libraryEssentials: Set<String> = [
        "keychains", "preferences", "containers", "group containers", "mobile documents", "cloudstorage", "mail",
        "messages", "accounts", "calendars", "photos", "safari", "cookies", "launchagents", "application scripts",
        "daemon containers", "biome", "identityservices", "sharing", "shortcuts", "passes", "frameworks",
        "fonts", "keyboard layouts", "input methods", "autosave information", "metadata", "trial",
    ]

    /// Why this path may not be moved to the Trash, or nil when it may.
    static func refusal(for path: String, home: String = NSHomeDirectory()) -> String? {
        guard path.hasPrefix("/"), !path.contains(".."), !path.contains("//"),
              !path.unicodeScalars.contains(where: { CharacterSet.controlCharacters.contains($0) })
        else { return "Unsafe path" }
        guard path.hasPrefix(home + "/") else { return "Outside your home folder" }
        let parts = path.dropFirst(home.count + 1).split(separator: "/").map(String.init)
        guard let first = parts.first else { return "Too close to the home folder" }

        if parts.count == 1, homeEssentials.contains(first.lowercased()) { return "~/\(first) is an essential folder" }
        if let package = parts.first(where: { packageExtensions.contains(($0 as NSString).pathExtension.lowercased()) }),
           parts.last != package {
            return "Inside \(package). Remove the whole library instead."
        }
        if first == "Library" {
            if parts.count == 2 { return "Top-level Library folders are managed by macOS" }
            if parts.count >= 3, parts[1] == "Application Support", appSupportEssentials.contains(parts[2].lowercased()) {
                return "~/Library/Application Support/\(parts[2]) holds system data"
            }
            if libraryEssentials.contains(parts[1].lowercased()) { return "~/Library/\(parts[1]) holds system or account data" }
            if parts.count == 3, parts[1] == "Application Support", parts[2].hasPrefix("com.apple.") { return "Apple system data" }
        }
        var info = stat()
        guard lstat(path, &info) == 0 else { return "It is already gone" }
        if info.st_mode & S_IFMT == S_IFLNK { return "It is a symlink" }
        if URL(fileURLWithPath: path).resolvingSymlinksInPath().path != path { return "A parent folder is a symlink" }
        return nil
    }
}
