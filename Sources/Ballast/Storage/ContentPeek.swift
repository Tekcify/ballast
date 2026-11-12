import Foundation

nonisolated struct ContentPeek: Sendable, Equatable {
    struct Entry: Identifiable, Sendable, Equatable {
        var id: String { path }
        var path: String
        var name: String
        var sizeBytes: UInt64
        var isDirectory: Bool
    }

    var entries: [Entry]
    var hiddenCount: Int
    var hiddenBytes: UInt64
    var images: [String]

    static let empty = ContentPeek(entries: [], hiddenCount: 0, hiddenBytes: 0, images: [])
    static let imageExtensions: Set<String> = ["png", "jpg", "jpeg", "webp", "gif", "heic", "tiff"]

    static func load(_ path: String, limit: Int = 8) -> ContentPeek {
        var isDirectory: ObjCBool = false
        guard FileManager.default.fileExists(atPath: path, isDirectory: &isDirectory), isDirectory.boolValue
        else { return .empty }

        let entries = children(of: path)
        let shown = Array(entries.prefix(limit))
        let rest = entries.dropFirst(limit)
        return ContentPeek(
            entries: shown,
            hiddenCount: rest.count,
            hiddenBytes: rest.reduce(0) { $0 + $1.sizeBytes },
            images: images(in: path)
        )
    }

    static func parse(du output: String, root: String) -> [Entry] {
        var out: [Entry] = []
        for line in output.split(separator: "\n") {
            guard let tab = line.firstIndex(of: "\t"), let kb = UInt64(line[line.startIndex..<tab]) else { continue }
            let path = String(line[line.index(after: tab)...])
            guard path != root, (path as NSString).deletingLastPathComponent == root else { continue }
            var isDirectory: ObjCBool = false
            FileManager.default.fileExists(atPath: path, isDirectory: &isDirectory)
            out.append(Entry(
                path: path, name: (path as NSString).lastPathComponent,
                sizeBytes: kb * 1024, isDirectory: isDirectory.boolValue
            ))
        }
        return out.sorted { $0.sizeBytes > $1.sizeBytes }
    }

    private static func children(of path: String) -> [Entry] {
        guard let names = try? FileManager.default.contentsOfDirectory(atPath: path), !names.isEmpty
        else { return [] }
        let paths = names.prefix(400).map { path + "/" + $0 }
        guard let output = Shell.run("/usr/bin/du", ["-sk", "-x"] + paths, timeout: 60) else { return [] }
        return parse(du: output, root: path)
    }

    private static func images(in path: String, limit: Int = 9) -> [String] {
        guard let enumerator = FileManager.default.enumerator(
            at: URL(fileURLWithPath: path),
            includingPropertiesForKeys: [.contentModificationDateKey, .isRegularFileKey],
            options: [.skipsHiddenFiles, .skipsPackageDescendants]
        ) else { return [] }

        var found: [(path: String, date: Date)] = []
        var visited = 0
        for case let url as URL in enumerator {
            visited += 1
            if visited > 3_000 || enumerator.level > 3 { enumerator.skipDescendants() }
            if visited > 3_000 { break }
            guard imageExtensions.contains(url.pathExtension.lowercased()) else { continue }
            let date = (try? url.resourceValues(forKeys: [.contentModificationDateKey]))?.contentModificationDate
            found.append((url.path, date ?? .distantPast))
        }
        return found.sorted { $0.date > $1.date }.prefix(limit).map(\.path)
    }
}
