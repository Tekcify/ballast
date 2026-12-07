import Foundation

nonisolated struct MemoryHistory: Sendable {
    struct Point: Sendable, Equatable, Codable {
        var at: Date
        var usedFraction: Double
        var pressure: Probes.Pressure
        var swapBytes: UInt64
        var cpu: Double?
    }

    let capacity: Int
    private(set) var points: [Point] = []

    init(capacity: Int = 240) {
        self.capacity = max(capacity, 2)
    }

    /// Saved points beyond this age are dropped on launch: a long gap would stretch
    /// the chart into one flat line.
    static let keepAcrossLaunch: TimeInterval = 30 * 60

    /// Restores saved points so the chart is there straight after a relaunch.
    init(restoring saved: [Point], now: Date, capacity: Int = 240) {
        self.init(capacity: capacity)
        for point in saved.sorted(by: { $0.at < $1.at }) where now.timeIntervalSince(point.at) <= Self.keepAcrossLaunch {
            record(point)
        }
    }

    mutating func record(_ point: Point) {
        if let last = points.last, point.at <= last.at { return }
        points.append(point)
        if points.count > capacity { points.removeFirst(points.count - capacity) }
    }

    var span: TimeInterval {
        guard let first = points.first, let last = points.last else { return 0 }
        return last.at.timeIntervalSince(first.at)
    }

    var peak: Point? { points.max { $0.usedFraction < $1.usedFraction } }

    var isChartable: Bool { points.count >= 3 && span >= 20 }

    func recent(_ count: Int) -> [Point] { Array(points.suffix(count)) }
}

nonisolated struct PressureEpisode: Codable, Sendable, Identifiable, Equatable {
    struct Culprit: Codable, Sendable, Equatable {
        var name: String
        var bundlePath: String?
        var bytes: UInt64
    }

    var start: Date
    var end: Date?
    var peak: Int
    var peakUsedFraction: Double
    var culprits: [Culprit]
    var lastSeen: Date?

    var id: Date { start }
    var isCritical: Bool { peak >= Probes.Pressure.critical.rawValue }

    func duration(now: Date) -> TimeInterval {
        (end ?? now).timeIntervalSince(start)
    }
}

nonisolated struct PressureJournal: Sendable {
    private(set) var episodes: [PressureEpisode]
    let mergeGap: TimeInterval
    let keep: Int

    init(episodes: [PressureEpisode] = [], mergeGap: TimeInterval = 120, keep: Int = 120) {
        self.episodes = episodes.sorted { $0.start < $1.start }
        self.mergeGap = mergeGap
        self.keep = keep
    }

    var open: PressureEpisode? {
        guard let last = episodes.last, last.end == nil else { return nil }
        return last
    }

    @discardableResult
    mutating func observe(
        _ pressure: Probes.Pressure,
        usedFraction: Double,
        culprits: [PressureEpisode.Culprit],
        at now: Date
    ) -> Bool {
        if pressure == .normal {
            guard var last = episodes.last, last.end == nil else { return false }
            last.end = now
            episodes[episodes.count - 1] = last
            return true
        }

        if var last = episodes.last,
           last.end == nil || now.timeIntervalSince(last.end ?? now) <= mergeGap {
            last.end = nil
            last.lastSeen = now
            let worse = pressure.rawValue > last.peak
                || (pressure.rawValue == last.peak && usedFraction > last.peakUsedFraction)
            if worse {
                last.peak = max(last.peak, pressure.rawValue)
                last.peakUsedFraction = usedFraction
                if !culprits.isEmpty { last.culprits = culprits }
            }
            episodes[episodes.count - 1] = last
            return worse
        }

        episodes.append(PressureEpisode(
            start: now, end: nil, peak: pressure.rawValue,
            peakUsedFraction: usedFraction, culprits: culprits, lastSeen: now
        ))
        if episodes.count > keep { episodes.removeFirst(episodes.count - keep) }
        return true
    }

    mutating func closeDangling() {
        guard var last = episodes.last, last.end == nil else { return }
        last.end = last.lastSeen ?? last.start
        episodes[episodes.count - 1] = last
    }

    struct Summary: Sendable, Equatable {
        var count: Int
        var critical: Int
        var total: TimeInterval
        var usualSuspect: String?
        var suspectCount: Int
    }

    func summary(since: Date, now: Date) -> Summary? {
        let recent = episodes.filter { ($0.end ?? now) >= since }
        guard !recent.isEmpty else { return nil }
        var tally: [String: Int] = [:]
        for episode in recent {
            if let top = episode.culprits.first { tally[top.name, default: 0] += 1 }
        }
        let suspect = tally.max { a, b in a.value == b.value ? a.key > b.key : a.value < b.value }
        return Summary(
            count: recent.count,
            critical: recent.filter(\.isCritical).count,
            total: recent.reduce(0) { $0 + $1.duration(now: now) },
            usualSuspect: suspect.flatMap { $0.value >= 2 || recent.count == 1 ? $0.key : nil },
            suspectCount: suspect?.value ?? 0
        )
    }
}

nonisolated struct DiskHistory: Sendable {
    struct Sample: Codable, Sendable, Equatable {
        var at: Date
        var available: UInt64
    }

    struct Forecast: Sendable, Equatable {
        var bytesPerDay: Double
        var daysUntilFull: Double?
    }

    private(set) var samples: [Sample]
    let spacing: TimeInterval
    let retention: TimeInterval

    init(samples: [Sample] = [], spacing: TimeInterval = 3600, retention: TimeInterval = 30 * 86_400) {
        self.samples = samples.sorted { $0.at < $1.at }
        self.spacing = spacing
        self.retention = retention
    }

    @discardableResult
    mutating func record(available: UInt64, at now: Date) -> Bool {
        if let last = samples.last, now.timeIntervalSince(last.at) < spacing { return false }
        samples.append(Sample(at: now, available: available))
        samples.removeAll { now.timeIntervalSince($0.at) > retention }
        return true
    }

    func forecast(now: Date, window: TimeInterval = 7 * 86_400, floor: UInt64 = 0) -> Forecast? {
        let recent = samples.filter { now.timeIntervalSince($0.at) <= window }
        guard recent.count >= 4,
              let first = recent.first, let last = recent.last,
              last.at.timeIntervalSince(first.at) >= 36 * 3600
        else { return nil }

        let xs = recent.map { $0.at.timeIntervalSince(first.at) / 86_400 }
        let ys = recent.map { Double($0.available) }
        let n = Double(recent.count)
        let meanX = xs.reduce(0, +) / n
        let meanY = ys.reduce(0, +) / n
        var covariance = 0.0
        var variance = 0.0
        for index in recent.indices {
            covariance += (xs[index] - meanX) * (ys[index] - meanY)
            variance += (xs[index] - meanX) * (xs[index] - meanX)
        }
        guard variance > 0 else { return nil }
        let slope = covariance / variance
        let loss = -slope
        guard loss >= 256 * 1_048_576 else { return Forecast(bytesPerDay: loss, daysUntilFull: nil) }
        let headroom = Double(last.available) - Double(floor)
        return Forecast(bytesPerDay: loss, daysUntilFull: headroom > 0 ? headroom / loss : 0)
    }
}

nonisolated struct Wins: Codable, Sendable, Equatable {
    var memoryBytes: UInt64 = 0
    var diskBytes: UInt64 = 0
    var quits: Int = 0
    var cleans: Int = 0
    var since: Date?

    var isEmpty: Bool { memoryBytes == 0 && diskBytes == 0 && quits == 0 && cleans == 0 }

    mutating func addQuit(freed: UInt64, apps: Int = 1, at now: Date) {
        quits += max(apps, 0)
        memoryBytes += freed
        if since == nil { since = now }
    }

    mutating func addClean(freed: UInt64, at now: Date) {
        guard freed > 0 else { return }
        cleans += 1
        diskBytes += freed
        if since == nil { since = now }
    }
}

@MainActor
struct Ledger {
    private let defaults: UserDefaults
    private let encoder = JSONEncoder()
    private let decoder = JSONDecoder()

    init(defaults: UserDefaults) {
        self.defaults = defaults
    }

    private func load<T: Decodable>(_ type: T.Type, _ key: String) -> T? {
        guard let data = defaults.data(forKey: key) else { return nil }
        return try? decoder.decode(type, from: data)
    }

    private func save(_ value: some Encodable, _ key: String) {
        if let data = try? encoder.encode(value) { defaults.set(data, forKey: key) }
    }

    func journal() -> PressureJournal {
        PressureJournal(episodes: load([PressureEpisode].self, "pressureJournal") ?? [])
    }

    func save(_ journal: PressureJournal) { save(journal.episodes, "pressureJournal") }

    func memoryHistory(now: Date = Date()) -> MemoryHistory {
        MemoryHistory(restoring: load([MemoryHistory.Point].self, "memoryHistory") ?? [], now: now)
    }

    func save(_ history: MemoryHistory) { save(history.points, "memoryHistory") }

    func diskHistory() -> DiskHistory {
        DiskHistory(samples: load([DiskHistory.Sample].self, "diskHistory") ?? [])
    }

    func save(_ history: DiskHistory) { save(history.samples, "diskHistory") }

    func wins() -> Wins { load(Wins.self, "wins") ?? Wins() }

    func save(_ wins: Wins) { save(wins, "wins") }
}
