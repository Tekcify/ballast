import Foundation
import Observation

@Observable
final class Preferences {
    let defaults: UserDefaults

    private func double(_ key: String, _ fallback: Double) -> Double {
        defaults.object(forKey: key) as? Double ?? fallback
    }
    private func bool(_ key: String, _ fallback: Bool) -> Bool {
        defaults.object(forKey: key) as? Bool ?? fallback
    }

    var refreshSeconds: Double {
        didSet { defaults.set(refreshSeconds, forKey: "refreshSeconds") }
    }
    var perAppThresholdGB: Double {
        didSet { defaults.set(perAppThresholdGB, forKey: "perAppThresholdGB") }
    }
    var swapThresholdGB: Double {
        didSet { defaults.set(swapThresholdGB, forKey: "swapThresholdGB") }
    }
    var growthMBPerMinute: Double {
        didSet { defaults.set(growthMBPerMinute, forKey: "growthMBPerMinute") }
    }
    var lowDiskGB: Double {
        didSet { defaults.set(lowDiskGB, forKey: "lowDiskGB") }
    }
    var idleMinutes: Double {
        didSet { defaults.set(idleMinutes, forKey: "idleMinutes") }
    }
    var notificationsEnabled: Bool {
        didSet { defaults.set(notificationsEnabled, forKey: "notificationsEnabled") }
    }
    var cooldownMinutes: Double {
        didSet { defaults.set(cooldownMinutes, forKey: "cooldownMinutes") }
    }
    enum MenuBarStyle: String, CaseIterable, Sendable {
        case percent, graph, icon
        var label: String {
            switch self {
            case .percent: "Percent"
            case .graph: "Live graph"
            case .icon: "Icon only"
            }
        }
    }

    var menuBarStyle: MenuBarStyle {
        didSet { defaults.set(menuBarStyle.rawValue, forKey: "menuBarStyle") }
    }
    var ignoredApps: [String] {
        didSet { defaults.set(ignoredApps, forKey: "ignoredApps") }
    }

    func isIgnored(_ name: String) -> Bool {
        ignoredApps.contains { $0.caseInsensitiveCompare(name) == .orderedSame }
    }

    func setIgnored(_ name: String, _ ignored: Bool) {
        ignoredApps.removeAll { $0.caseInsensitiveCompare(name) == .orderedSame }
        if ignored { ignoredApps.append(name) }
        ignoredApps.sort { $0.localizedCaseInsensitiveCompare($1) == .orderedAscending }
    }
    var includeDependencyFolders: Bool {
        didSet { defaults.set(includeDependencyFolders, forKey: "includeDependencyFolders") }
    }
    var autoScanEnabled: Bool {
        didSet { defaults.set(autoScanEnabled, forKey: "autoScanEnabled") }
    }
    var autoScanHours: Double {
        didSet { defaults.set(autoScanHours, forKey: "autoScanHours") }
    }
    var checkForUpdates: Bool {
        didSet { defaults.set(checkForUpdates, forKey: "checkForUpdates") }
    }
    var headsUpEnabled: Bool {
        didSet { defaults.set(headsUpEnabled, forKey: "headsUpEnabled") }
    }
    var rankStorageBySize: Bool {
        didSet { defaults.set(rankStorageBySize, forKey: "rankStorageBySize") }
    }
    /// The tuning mode the Advanced page previews. Nothing reads it to set a
    /// limit yet: the settings above stay in charge until tuning is switched on.
    var tuningMode: TuningMode {
        didSet { defaults.set(tuningMode.rawValue, forKey: "tuningMode") }
    }
    var activeProjectDays: Double {
        didSet { defaults.set(activeProjectDays, forKey: "activeProjectDays") }
    }

    // MARK: Heads-up look

    enum HeadsUpStyle: String, CaseIterable, Sendable {
        case island, card
        var label: String { self == .island ? "Island" : "Card" }
    }

    enum IslandScreen: String, CaseIterable, Sendable {
        case notch, menuBar, mouse
        var label: String {
            switch self {
            case .notch: "Notch display"
            case .menuBar: "Menu bar display"
            case .mouse: "Wherever my mouse is"
            }
        }
    }

    var headsUpStyle: HeadsUpStyle {
        didSet { defaults.set(headsUpStyle.rawValue, forKey: "headsUpStyle") }
    }
    var islandScreen: IslandScreen {
        didSet { defaults.set(islandScreen.rawValue, forKey: "islandScreen") }
    }
    /// Bottom corner radius of the resting pill. The expanded island adds to it.
    var islandCornerRadius: Double {
        didSet { defaults.set(islandCornerRadius, forKey: "islandCornerRadius") }
    }
    var islandMatchNotch: Bool {
        didSet { defaults.set(islandMatchNotch, forKey: "islandMatchNotch") }
    }
    var islandWidth: Double {
        didSet { defaults.set(islandWidth, forKey: "islandWidth") }
    }
    var islandHeight: Double {
        didSet { defaults.set(islandHeight, forKey: "islandHeight") }
    }
    /// Space around each readout beside the notch.
    var islandReadoutPadding: Double {
        didSet { defaults.set(islandReadoutPadding, forKey: "islandReadoutPadding") }
    }
    var islandExpandOnHover: Bool {
        didSet { defaults.set(islandExpandOnHover, forKey: "islandExpandOnHover") }
    }
    var islandAutoExpand: Bool {
        didSet { defaults.set(islandAutoExpand, forKey: "islandAutoExpand") }
    }
    var islandLiveActivities: Bool {
        didSet { defaults.set(islandLiveActivities, forKey: "islandLiveActivities") }
    }
    var islandAlwaysOn: Bool {
        didSet { defaults.set(islandAlwaysOn, forKey: "islandAlwaysOn") }
    }
    var islandHaptics: Bool {
        didSet { defaults.set(islandHaptics, forKey: "islandHaptics") }
    }

    static let islandDefaults = (radius: 12.0, width: 220.0, height: 34.0)

    func resetHeadsUpLook() {
        headsUpStyle = .island
        islandScreen = .notch
        islandCornerRadius = Self.islandDefaults.radius
        islandMatchNotch = true
        islandWidth = Self.islandDefaults.width
        islandHeight = Self.islandDefaults.height
        islandReadoutPadding = Double(IslandLayout.defaultReadoutPadding)
        islandExpandOnHover = true
        islandAutoExpand = true
        islandLiveActivities = true
        islandAlwaysOn = true
        islandHaptics = true
    }

    init(defaults: UserDefaults = .standard) {
        self.defaults = defaults
        refreshSeconds = defaults.object(forKey: "refreshSeconds") as? Double ?? 5
        perAppThresholdGB = defaults.object(forKey: "perAppThresholdGB") as? Double ?? 6
        swapThresholdGB = defaults.object(forKey: "swapThresholdGB") as? Double ?? 3
        growthMBPerMinute = defaults.object(forKey: "growthMBPerMinute") as? Double ?? 120
        lowDiskGB = defaults.object(forKey: "lowDiskGB") as? Double ?? 20
        idleMinutes = defaults.object(forKey: "idleMinutes") as? Double ?? 20
        notificationsEnabled = defaults.object(forKey: "notificationsEnabled") as? Bool ?? true
        cooldownMinutes = defaults.object(forKey: "cooldownMinutes") as? Double ?? 20
        let legacyPercent = defaults.object(forKey: "showPercentInMenuBar") as? Bool ?? true
        menuBarStyle = defaults.string(forKey: "menuBarStyle").flatMap(MenuBarStyle.init)
            ?? (legacyPercent ? .percent : .icon)
        ignoredApps = defaults.stringArray(forKey: "ignoredApps") ?? []
        includeDependencyFolders = defaults.object(forKey: "includeDependencyFolders") as? Bool ?? false
        autoScanEnabled = defaults.object(forKey: "autoScanEnabled") as? Bool ?? true
        autoScanHours = defaults.object(forKey: "autoScanHours") as? Double ?? 24
        headsUpEnabled = defaults.object(forKey: "headsUpEnabled") as? Bool ?? true
        checkForUpdates = defaults.object(forKey: "checkForUpdates") as? Bool ?? true
        rankStorageBySize = defaults.object(forKey: "rankStorageBySize") as? Bool ?? true
        activeProjectDays = defaults.object(forKey: "activeProjectDays") as? Double ?? 10
        tuningMode = defaults.string(forKey: "tuningMode").flatMap(TuningMode.init) ?? .balanced
        headsUpStyle = (defaults.string(forKey: "headsUpStyle")).flatMap(HeadsUpStyle.init) ?? .island
        islandScreen = (defaults.string(forKey: "islandScreen")).flatMap(IslandScreen.init) ?? .notch
        islandCornerRadius = defaults.object(forKey: "islandCornerRadius") as? Double ?? Self.islandDefaults.radius
        islandMatchNotch = defaults.object(forKey: "islandMatchNotch") as? Bool ?? true
        islandWidth = defaults.object(forKey: "islandWidth") as? Double ?? Self.islandDefaults.width
        islandHeight = defaults.object(forKey: "islandHeight") as? Double ?? Self.islandDefaults.height
        islandReadoutPadding = defaults.object(forKey: "islandReadoutPadding") as? Double
            ?? Double(IslandLayout.defaultReadoutPadding)
        islandExpandOnHover = defaults.object(forKey: "islandExpandOnHover") as? Bool ?? true
        islandAutoExpand = defaults.object(forKey: "islandAutoExpand") as? Bool ?? true
        islandLiveActivities = defaults.object(forKey: "islandLiveActivities") as? Bool ?? true
        islandAlwaysOn = defaults.object(forKey: "islandAlwaysOn") as? Bool ?? true
        islandHaptics = defaults.object(forKey: "islandHaptics") as? Bool ?? true
    }

    var perAppThresholdBytes: UInt64 { UInt64(perAppThresholdGB * 1_073_741_824) }
    var swapThresholdBytes: UInt64 { UInt64(swapThresholdGB * 1_073_741_824) }
    var lowDiskBytes: UInt64 { UInt64(lowDiskGB * 1_073_741_824) }
    var growthBytesPerSecond: Double { growthMBPerMinute * 1_048_576 / 60 }
}
