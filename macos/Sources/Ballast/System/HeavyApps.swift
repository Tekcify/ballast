import Foundation

/// Heavy apps people in any field live in, and what helps each one, from the
/// shared sheet (shared/heavy-apps/heavy-apps.json). Mirrors `HeavyApps` in the
/// Windows core.
nonisolated struct HeavyApp: Decodable, Sendable, Identifiable, Equatable {
    struct Match: Decodable, Sendable, Equatable {
        var mac: [String]
        var windows: [String]
        /// Tab hosts and paths, for the Chrome extension; some apps only run there.
        var web: [String]?
    }

    struct Tip: Decodable, Sendable, Equatable, Identifiable {
        enum Kind: String, Decodable, Sendable { case show, know }
        var kind: Kind
        var title: String?
        var text: String?
        var mac: String?
        var windows: String?
        var warning: String?
        /// How the tip reads in a browser; the Chrome extension shows only tips that have one.
        var web: String?

        var id: String { (title ?? "") + (text ?? "") + (mac ?? "") }
    }

    var id: String
    var name: String
    var field: String
    var match: Match
    var storage: [String]
    var checkup: [String]
    var tips: [Tip]

    private enum CodingKeys: String, CodingKey { case id, name, field, match, storage, checkup, tips }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        id = try c.decode(String.self, forKey: .id)
        name = try c.decode(String.self, forKey: .name)
        field = try c.decode(String.self, forKey: .field)
        match = try c.decode(Match.self, forKey: .match)
        storage = try c.decodeIfPresent([String].self, forKey: .storage) ?? []
        checkup = try c.decodeIfPresent([String].self, forKey: .checkup) ?? []
        tips = try c.decodeIfPresent([Tip].self, forKey: .tips) ?? []
    }

    /// Tips that apply on a Mac: every note, and settings with a Mac menu path.
    var macTips: [Tip] {
        tips.filter { $0.kind == .know || !($0.mac ?? "").isEmpty }
    }
}

nonisolated enum HeavyApps {
    struct Sheet: Decodable, Sendable {
        var version: Int
        var apps: [HeavyApp]
    }

    /// A heavy app from the sheet, and the running app it matched.
    struct Running: Sendable, Identifiable {
        var app: HeavyApp
        var group: AppGroup
        var id: String { app.id }
    }

    static let sheet: Sheet? = try? parse(Data(HeavyAppsSheet.json.utf8))

    /// What "heavy" means in the section: an app or editor window listed there is
    /// using at least this much. Lower than the per-app quit threshold, which is
    /// about when to suggest quitting, not when an app is worth a look.
    static let floorBytes: UInt64 = 1_073_741_824

    static func parse(_ data: Data) throws -> Sheet {
        try JSONDecoder().decode(Sheet.self, from: data)
    }

    /// The sheet's apps that are running, biggest first. A running app matches when
    /// its path or name contains one of the app's Mac patterns, ignoring case; each
    /// running app is claimed by the first sheet entry that matches it.
    static func running(in groups: [AppGroup], sheet: Sheet? = sheet) -> [Running] {
        guard let sheet else { return [] }
        var found: [Running] = []
        var claimed = Set<String>()
        for group in groups.sorted(by: { $0.memoryBytes > $1.memoryBytes }) where !claimed.contains(group.id) {
            let haystack = ((group.bundlePath ?? "") + "\n" + group.name).lowercased()
            guard let app = sheet.apps.first(where: { app in
                app.match.mac.contains { !$0.isEmpty && haystack.contains($0.lowercased()) }
            }) else { continue }
            guard !found.contains(where: { $0.app.id == app.id }) else { continue }
            claimed.insert(group.id)
            found.append(Running(app: app, group: group))
        }
        return found
    }
}
