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

    /// That something was confirmed for a platform: the release it arrived in, and where it was confirmed.
    struct Proof: Decodable, Sendable, Equatable {
        var since: String
        var source: String
    }

    /// A Storage rule that clears this app's caches, by its title, confirmed per platform.
    struct StorageRule: Decodable, Sendable, Equatable {
        var title: String
        var checked: [String: Proof]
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
        /// Platforms the tip has been confirmed on. It shows only there.
        var checked: [String: Proof]?

        var id: String { (title ?? "") + (text ?? "") + (mac ?? "") }
    }

    var id: String
    var name: String
    var field: String
    /// The release the app first appeared in.
    var since: String
    var match: Match
    /// Platforms whose identifiers in `match` have been confirmed.
    var checked: [String: Proof]
    var storage: [StorageRule]
    var checkup: [String]
    var tips: [Tip]

    private enum CodingKeys: String, CodingKey { case id, name, field, since, match, checked, storage, checkup, tips }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        id = try c.decode(String.self, forKey: .id)
        name = try c.decode(String.self, forKey: .name)
        field = try c.decode(String.self, forKey: .field)
        since = try c.decode(String.self, forKey: .since)
        match = try c.decode(Match.self, forKey: .match)
        checked = try c.decodeIfPresent([String: Proof].self, forKey: .checked) ?? [:]
        storage = try c.decodeIfPresent([StorageRule].self, forKey: .storage) ?? []
        checkup = try c.decodeIfPresent([String].self, forKey: .checkup) ?? []
        tips = try c.decodeIfPresent([Tip].self, forKey: .tips) ?? []
    }

    /// Tips shown on a Mac: confirmed there, and either a note or a setting with a Mac menu path.
    /// Support grows by release: an unconfirmed tip stays hidden rather than risk being wrong.
    var macTips: [Tip] {
        tips.filter { $0.checked?["mac"] != nil && ($0.kind == .know || !($0.mac ?? "").isEmpty) }
    }

    /// Titles of the Storage rules confirmed on a Mac.
    var macStorage: [String] {
        storage.filter { $0.checked["mac"] != nil }.map(\.title)
    }

    /// Whether the app gets a row on a Mac: its identifiers are confirmed there, or
    /// one of its one-click fixes is. The rest wait, hidden, for a later release.
    var shownOnMac: Bool {
        checked["mac"] != nil || !macStorage.isEmpty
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

    /// The sheet's apps that are running and shown on a Mac, biggest first. A running
    /// app matches when its path or name contains one of the app's Mac patterns,
    /// ignoring case; each running app is claimed by the first sheet entry that
    /// matches it. An entry not shown yet still claims its app, so the app never
    /// turns up under a broader entry's name and tips.
    static func running(in groups: [AppGroup], sheet: Sheet? = sheet) -> [Running] {
        guard let sheet else { return [] }
        var found: [Running] = []
        var claimed = Set<String>()
        for group in groups.sorted(by: { $0.memoryBytes > $1.memoryBytes }) where !claimed.contains(group.id) {
            let haystack = ((group.bundlePath ?? "") + "\n" + group.name).lowercased()
            guard let app = sheet.apps.first(where: { app in
                app.match.mac.contains { !$0.isEmpty && haystack.contains($0.lowercased()) }
            }) else { continue }
            guard app.shownOnMac, !found.contains(where: { $0.app.id == app.id }) else { continue }
            claimed.insert(group.id)
            found.append(Running(app: app, group: group))
        }
        return found
    }
}
