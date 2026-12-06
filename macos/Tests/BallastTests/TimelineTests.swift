import Foundation
import Testing
@testable import Ballast

struct TimelineTests {
    private let start = Date(timeIntervalSince1970: 2_000_000_000)
    private func at(_ seconds: TimeInterval) -> Date { start.addingTimeInterval(seconds) }
    private let chrome = PressureEpisode.Culprit(name: "Chrome", bundlePath: nil, bytes: 6 << 30)
    private let slack = PressureEpisode.Culprit(name: "Slack", bundlePath: nil, bytes: 2 << 30)

    @Test func historyKeepsTheNewestPointsInOrder() {
        var history = MemoryHistory(capacity: 3)
        for second in 0..<5 {
            history.record(.init(at: at(Double(second) * 10), usedFraction: Double(second) / 10, pressure: .normal, swapBytes: 0, cpu: nil))
        }
        history.record(.init(at: at(5), usedFraction: 0.9, pressure: .normal, swapBytes: 0, cpu: nil))
        #expect(history.points.map(\.usedFraction) == [0.2, 0.3, 0.4])
        #expect(history.span == 20)
        #expect(history.peak?.usedFraction == 0.4)
        #expect(history.isChartable)
    }

    @Test func historyNeedsAFewPointsBeforeItCharts() {
        var history = MemoryHistory()
        history.record(.init(at: at(0), usedFraction: 0.5, pressure: .normal, swapBytes: 0, cpu: nil))
        history.record(.init(at: at(5), usedFraction: 0.5, pressure: .normal, swapBytes: 0, cpu: nil))
        #expect(!history.isChartable)
    }

    /// A relaunch keeps the chart, but not readings so old the gap would flatten it.
    @Test func historyRestoredAfterARelaunchDropsStalePoints() throws {
        let saved: [MemoryHistory.Point] = [0, 600, 1500, 1530, 1560].map {
            .init(at: at($0), usedFraction: $0 / 2000, pressure: .normal, swapBytes: 0, cpu: nil)
        }
        let data = try JSONEncoder().encode(saved)
        let decoded = try JSONDecoder().decode([MemoryHistory.Point].self, from: data)

        let restored = MemoryHistory(restoring: decoded.reversed(), now: at(1900))
        #expect(restored.points.map(\.at) == [at(600), at(1500), at(1530), at(1560)])   // 0 is over 30 minutes old
        #expect(restored.isChartable)
        #expect(MemoryHistory(restoring: decoded, now: at(9000)).points.isEmpty)
    }

    @Test func journalOpensAndClosesAnEpisode() {
        var journal = PressureJournal()
        let calm = journal.observe(.normal, usedFraction: 0.5, culprits: [chrome], at: at(0))
        let opened = journal.observe(.warning, usedFraction: 0.9, culprits: [chrome], at: at(10))
        #expect(!calm)
        #expect(opened)
        #expect(journal.open != nil)
        let closed = journal.observe(.normal, usedFraction: 0.6, culprits: [], at: at(70))
        #expect(closed)
        #expect(journal.open == nil)
        #expect(journal.episodes.count == 1)
        #expect(journal.episodes[0].duration(now: at(1000)) == 60)
    }

    @Test func journalKeepsTheCulpritsFromTheWorstMoment() {
        var journal = PressureJournal()
        journal.observe(.warning, usedFraction: 0.85, culprits: [slack], at: at(0))
        journal.observe(.warning, usedFraction: 0.95, culprits: [chrome], at: at(5))
        journal.observe(.warning, usedFraction: 0.90, culprits: [slack], at: at(10))
        journal.observe(.critical, usedFraction: 0.80, culprits: [chrome, slack], at: at(15))
        #expect(journal.episodes.count == 1)
        #expect(journal.episodes[0].isCritical)
        #expect(journal.episodes[0].culprits == [chrome, slack])
    }

    @Test func journalMergesAFlapIntoOneEpisode() {
        var journal = PressureJournal(mergeGap: 120)
        journal.observe(.warning, usedFraction: 0.9, culprits: [chrome], at: at(0))
        journal.observe(.normal, usedFraction: 0.7, culprits: [], at: at(30))
        journal.observe(.warning, usedFraction: 0.9, culprits: [chrome], at: at(90))
        #expect(journal.episodes.count == 1)
        journal.observe(.normal, usedFraction: 0.7, culprits: [], at: at(100))
        journal.observe(.warning, usedFraction: 0.9, culprits: [chrome], at: at(400))
        #expect(journal.episodes.count == 2)
    }

    @Test func danglingEpisodeEndsWhereItWasLastSeen() {
        var journal = PressureJournal()
        journal.observe(.warning, usedFraction: 0.9, culprits: [chrome], at: at(0))
        journal.observe(.warning, usedFraction: 0.9, culprits: [chrome], at: at(45))
        journal.closeDangling()
        #expect(journal.episodes[0].end == at(45))
    }

    @Test func summaryNamesTheUsualSuspect() {
        var journal = PressureJournal(mergeGap: 0)
        for (offset, culprit) in [(0.0, chrome), (1000, slack), (2000, chrome)] {
            journal.observe(.warning, usedFraction: 0.9, culprits: [culprit], at: at(offset))
            journal.observe(.normal, usedFraction: 0.5, culprits: [], at: at(offset + 60))
        }
        let summary = journal.summary(since: at(-1), now: at(3000))
        #expect(summary?.count == 3)
        #expect(summary?.total == 180)
        #expect(summary?.usualSuspect == "Chrome")
        #expect(summary?.suspectCount == 2)
        #expect(journal.summary(since: at(2500), now: at(3000)) == nil)
    }

    @Test func summaryNamesNobodyWhenEveryoneIsTiedAtOne() {
        var journal = PressureJournal(mergeGap: 0)
        for (offset, culprit) in [(0.0, chrome), (1000, slack)] {
            journal.observe(.warning, usedFraction: 0.9, culprits: [culprit], at: at(offset))
            journal.observe(.normal, usedFraction: 0.5, culprits: [], at: at(offset + 60))
        }
        #expect(journal.summary(since: at(-1), now: at(3000))?.usualSuspect == nil)
    }

    @Test func diskHistorySamplesAtMostHourly() {
        var history = DiskHistory()
        let first = history.record(available: 100, at: at(0))
        let tooSoon = history.record(available: 99, at: at(1800))
        let hourLater = history.record(available: 98, at: at(3600))
        #expect(first)
        #expect(!tooSoon)
        #expect(hourLater)
        #expect(history.samples.count == 2)
    }

    @Test func forecastNeedsADayAndAHalfOfData() {
        var history = DiskHistory()
        for hour in 0..<30 {
            history.record(available: UInt64(500 << 30) - UInt64(hour) << 30, at: at(Double(hour) * 3600))
        }
        #expect(history.forecast(now: at(30 * 3600)) == nil)
    }

    @Test func forecastPredictsWhenTheDiskFills() {
        var history = DiskHistory()
        let gb: UInt64 = 1 << 30
        for day in 0...4 {
            history.record(available: 100 * gb - UInt64(day) * 5 * gb, at: at(Double(day) * 86_400))
        }
        let forecast = history.forecast(now: at(4 * 86_400))
        #expect(forecast != nil)
        #expect(abs((forecast?.bytesPerDay ?? 0) - Double(5 * gb)) < 1)
        #expect(abs((forecast?.daysUntilFull ?? 0) - 16) < 0.01)
    }

    @Test func forecastHasNoDeadlineWhenSpaceHolds() {
        var history = DiskHistory()
        let gb: UInt64 = 1 << 30
        for day in 0...4 {
            history.record(available: 100 * gb + UInt64(day % 2) * gb, at: at(Double(day) * 86_400))
        }
        #expect(history.forecast(now: at(4 * 86_400))?.daysUntilFull == nil)
    }

    @Test func winsAddUp() {
        var wins = Wins()
        #expect(wins.isEmpty)
        wins.addQuit(freed: 3 << 30, apps: 2, at: at(0))
        wins.addClean(freed: 0, at: at(10))
        wins.addClean(freed: 5 << 30, at: at(20))
        #expect(wins.quits == 2)
        #expect(wins.cleans == 1)
        #expect(wins.memoryBytes == 3 << 30)
        #expect(wins.diskBytes == 5 << 30)
        #expect(wins.since == at(0))
    }

    @Test @MainActor func ledgerRoundTrips() {
        let suite = "ballast.tests.ledger.\(UUID().uuidString)"
        let defaults = UserDefaults(suiteName: suite)!
        defer { defaults.removePersistentDomain(forName: suite) }
        let ledger = Ledger(defaults: defaults)
        var journal = PressureJournal()
        journal.observe(.critical, usedFraction: 0.97, culprits: [chrome], at: at(0))
        ledger.save(journal)
        var wins = Wins()
        wins.addClean(freed: 42, at: at(0))
        ledger.save(wins)
        #expect(ledger.journal().episodes == journal.episodes)
        #expect(ledger.wins() == wins)
    }
}
