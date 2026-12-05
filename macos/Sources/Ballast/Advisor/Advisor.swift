import Foundation

struct AdvisorInput {
    var vm: Probes.VMSample
    var swap: Probes.SwapSample?
    var pressure: Probes.Pressure
    var disk: Probes.DiskSample?
    var groups: [AppGroup]
    var growth: GrowthTracker
    /// Group id to the last time that app was frontmost in this session.
    var lastActive: [String: Date]
    var reclaimableStorage: UInt64?
    var diskForecast: DiskHistory.Forecast?
    /// Named tools found in the same process list as `groups`.
    var tools: ToolReport = .empty
    /// How fast memory is being unpacked and read back from swap.
    var churn: ChurnRate? = nil
}

enum Advisor {
    static func advise(_ input: AdvisorInput, prefs: Preferences, now: Date = Date()) -> [Advice] {
        var advice: [Advice] = []

        advice.append(contentsOf: systemAdvice(input, prefs: prefs))
        advice.append(contentsOf: processAdvice(input, prefs: prefs, now: now))
        advice.append(contentsOf: toolAdvice(input, prefs: prefs))
        if let churn = churnAdvice(input) { advice.append(churn) }

        return advice.sorted {
            if $0.severity != $1.severity { return $0.severity > $1.severity }
            if $0.isSystemWide != $1.isSystemWide { return $0.isSystemWide }
            return $0.reclaimBytes > $1.reclaimBytes
        }
    }

    // MARK: System level

    private static func systemAdvice(_ input: AdvisorInput, prefs: Preferences) -> [Advice] {
        var out: [Advice] = []

        if input.pressure > .normal {
            let compressed = Fmt.bytes(input.vm.compressedBytes)
            let swapped = input.swap.map { Fmt.bytes($0.used) } ?? "none"
            out.append(Advice(
                id: "pressure",
                headline: input.pressure == .critical
                    ? "Memory is fully cooked"
                    : "Memory is getting cooked",
                detail: "\(compressed) squeezed, \(swapped) on swap. macOS is sweating to keep up.",
                severity: input.pressure == .critical ? .critical : .warning,
                action: .none,
                reclaimBytes: 0,
                isSystemWide: true
            ))
        }

        if let swap = input.swap, swap.used >= prefs.swapThresholdBytes, input.pressure == .normal {
            out.append(Advice(
                id: "swap",
                headline: "\(Fmt.bytes(swap.used)) got shoved into swap",
                detail: "Pressure calmed down, but swap stays chunky until whatever caused it restarts.",
                severity: .info,
                action: .none,
                reclaimBytes: 0,
                isSystemWide: true
            ))
        }

        if let disk = input.disk, disk.available <= prefs.lowDiskBytes {
            let reclaim = input.reclaimableStorage
            out.append(Advice(
                id: "disk",
                headline: "Only \(Fmt.bytes(disk.available)) free. Disk is down bad",
                detail: reclaim.map { "A scan found \(Fmt.bytes($0)) of caches you can clear." }
                    ?? "Run a storage scan to see what can go.",
                severity: disk.available <= prefs.lowDiskBytes / 2 ? .critical : .warning,
                action: .openStorage,
                reclaimBytes: reclaim ?? 0,
                isSystemWide: true
            ))
        }

        if let forecast = input.diskForecast, let days = forecast.daysUntilFull, days < 14,
           !out.contains(where: { $0.id == "disk" }) {
            let when = days < 1.5 ? "about a day" : "about \(Int(days.rounded())) days"
            out.append(Advice(
                id: "disk-forecast",
                headline: "Disk fills up in \(when) at this rate",
                detail: "You're losing \(Fmt.bytes(forecast.bytesPerDay)) a day. "
                    + (input.reclaimableStorage.map { "A scan found \(Fmt.bytes($0)) you can clear." }
                        ?? "A storage scan shows what can go."),
                severity: days < 3 ? .warning : .info,
                action: .openStorage,
                reclaimBytes: input.reclaimableStorage ?? 0,
                isSystemWide: true
            ))
        }

        return out
    }

    // MARK: Per application

    private static func processAdvice(_ input: AdvisorInput, prefs: Preferences, now: Date) -> [Advice] {
        struct Candidate {
            var group: AppGroup
            var score: Double
            var clauses: [String]
            var isLeak: Bool
            var livesInside: Bool
        }

        var candidates: [Candidate] = []

        for group in input.groups {
            guard !Grouping.isEssential(group) else { continue }
            guard !prefs.isIgnored(group.name) else { continue }
            guard group.memoryBytes > 512 * 1_048_576 else { continue }
            // The duplicates card already covers it, and quits only the extra copies.
            guard !input.tools.duplicates.contains(where: { $0.label == group.name && $0.extraBytes >= duplicateFloor }) else {
                continue
            }

            let growth = input.growth.growthRate(group.id)
            let isLeak = (growth ?? 0) >= prefs.growthBytesPerSecond
            let meetsThreshold = group.memoryBytes >= prefs.perAppThresholdBytes
            let pressureRelevant = input.pressure > .normal && group.memoryBytes >= 1_073_741_824

            guard meetsThreshold || pressureRelevant || isLeak else { continue }

            var score = Double(group.memoryBytes) / 1_073_741_824
            var clauses: [String] = ["\(Fmt.bytes(group.memoryBytes)) across \(group.processCount) process\(group.processCount == 1 ? "" : "es")"]

            // Telling someone to quit the window they are looking at is not advice.
            if group.isFrontmost, input.pressure != .critical { continue }

            if group.isFrontmost {
                score *= 0.5
                clauses.append("you're on it rn, so save your work first")
            } else if let last = input.lastActive[group.id] {
                let idle = now.timeIntervalSince(last)
                if idle >= prefs.idleMinutes * 60 {
                    score *= 1.6
                    clauses.append("you haven't touched it in \(Fmt.duration(idle))")
                }
            } else if group.isRunningApp {
                score *= 1.4
                clauses.append("you haven't opened it since Ballast started")
            }

            if group.isHidden {
                score *= 1.2
                clauses.append("it's hiding in the background")
            }

            if Grouping.transient.contains(group.name) {
                score *= 0.3
                clauses.append("it usually wraps up on its own")
            }

            if let growth, isLeak {
                score *= 1.5
                clauses.append("it grew \(Fmt.rate(growth)) for the last \(Fmt.duration(input.growth.observedSpan(group.id)))")
            }

            if group.isSystemOwned && !group.isRunningApp {
                score *= 0.4
            }

            let livesInside = Grouping.holdsLiveState.contains(group.name)
            if livesInside {
                score *= 0.5
                clauses.append("it holds live state, so shut it down from inside instead of force quitting")
            }

            candidates.append(Candidate(
                group: group, score: score, clauses: clauses, isLeak: isLeak, livesInside: livesInside
            ))
        }

        return candidates
            .sorted { $0.score > $1.score }
            .prefix(3)
            .map { candidate in
                let group = candidate.group
                let canRelaunch = candidate.isLeak && group.isRunningApp && !candidate.livesInside
                let action: Advice.Action = if canRelaunch, let bundle = group.bundlePath {
                    .relaunch(name: group.name, processes: group.processes, bundlePath: bundle)
                } else {
                    .quit(name: group.name, processes: group.processes)
                }
                return Advice(
                    id: "quit:\(group.id)",
                    headline: candidate.isLeak
                        ? "\(group.name) keeps growing, kinda sus"
                        : "\(group.name) is hogging RAM",
                    detail: sentence(candidate.clauses)
                        + (candidate.isLeak ? ". Restart it and you get that memory back." : ".")
                        + (candidate.isLeak ? ToolKind.rule(for: group.name)?.tip.map { " " + $0 } ?? "" : ""),
                    severity: candidate.isLeak
                        ? .warning
                        : (input.pressure > .normal ? .warning : .info),
                    action: action,
                    reclaimBytes: group.memoryBytes,
                    holdsLiveState: candidate.livesInside
                )
            }
    }

    // MARK: Compression churn

    /// The pressure level can read normal while the Mac spends its time unpacking
    /// compressed memory and reading swap. Only said when the pressure card is not.
    static func churnAdvice(_ input: AdvisorInput) -> Advice? {
        guard input.pressure == .normal, let churn = input.churn, churn.isThrashing else { return nil }
        var parts: [String] = []
        if churn.decompressBytesPerSecond >= ChurnRate.decompressLimit {
            parts.append("unpacking \(Fmt.rate(churn.decompressBytesPerSecond)) of squeezed memory")
        }
        if churn.swapInBytesPerSecond >= ChurnRate.swapInLimit {
            parts.append("reading \(Fmt.rate(churn.swapInBytesPerSecond)) back from swap")
        }
        return Advice(
            id: "churn",
            headline: "Your Mac is slow from compression, even though pressure looks fine",
            detail: "macOS is \(parts.joined(separator: " and ")). Apps wait while it does. Quitting the biggest app gives it room.",
            severity: .warning,
            action: .none,
            reclaimBytes: 0,
            isSystemWide: true
        )
    }

    // MARK: Named tools

    /// Below these a duplicate or orphan is not worth a card.
    static let duplicateFloor: UInt64 = 100 * 1_048_576
    static let orphanFloor: UInt64 = 50 * 1_048_576

    private static func toolAdvice(_ input: AdvisorInput, prefs: Preferences) -> [Advice] {
        let severity: Advice.Severity = input.pressure > .normal ? .warning : .info
        var advice: [Advice] = []

        for set in input.tools.duplicates where set.extraBytes >= duplicateFloor && !prefs.isIgnored(set.label) {
            let extra = set.extra
            let total = set.copies.reduce(0) { $0 + $1.memoryBytes }
            advice.append(Advice(
                id: "duplicates:\(set.label)",
                headline: "\(set.copies.count) copies of \(set.label) are running",
                detail: "\(Fmt.bytes(total)) across \(set.copies.count) copies, because each session started its own. "
                    + "Keep the newest and quit the rest to get \(Fmt.bytes(set.extraBytes)) back. "
                    + "A session that used one of them starts it again when it needs it.",
                severity: severity,
                action: .quit(
                    name: "\(extra.count) extra \(set.label) \(extra.count == 1 ? "copy" : "copies")",
                    processes: extra.flatMap(\.processes)
                ),
                reclaimBytes: set.extraBytes
            ))
        }

        for orphan in input.tools.orphans where orphan.memoryBytes >= orphanFloor && !prefs.isIgnored(orphan.label) {
            let purpose = orphan.kind == ToolKind.agent
                ? "Nothing can type to it any more. Quit it unless you left it working on purpose."
                : "Nothing is left to use it, so quitting it loses nothing."
            advice.append(Advice(
                id: "orphan:\(orphan.label):\(orphan.root.pid)",
                headline: "\(orphan.label) kept running after its app closed",
                detail: "It holds \(Fmt.bytes(orphan.memoryBytes)). \(purpose)",
                severity: severity,
                action: .quit(name: orphan.label, processes: orphan.processes),
                reclaimBytes: orphan.memoryBytes
            ))
        }
        return advice
    }

    private static func sentence(_ clauses: [String]) -> String {
        guard clauses.count > 1 else { return clauses.first ?? "" }
        return clauses.dropLast().joined(separator: ", ") + " and " + clauses[clauses.count - 1]
    }
}
