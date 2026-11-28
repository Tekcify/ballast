namespace Ballast.Core.Tests;

public class TimelineTests
{
    private const ulong GB = 1UL << 30;
    private static readonly DateTime Start = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly Culprit Chrome = new("Chrome", null, 6 * GB);
    private static readonly Culprit Slack = new("Slack", null, 2 * GB);

    private static DateTime At(double seconds) => Start.AddSeconds(seconds);

    private static HistoryPoint Point(double seconds, double used) => new(At(seconds), used, Pressure.Normal, 0.5, null);

    [Fact]
    public void HistoryKeepsTheNewestPointsInOrder()
    {
        var history = new MemoryHistory(capacity: 3);
        for (var second = 0; second < 5; second++) history.Record(Point(second * 10, second / 10.0));
        history.Record(Point(5, 0.9));
        Assert.Equal([0.2, 0.3, 0.4], history.Points.Select(p => p.UsedFraction));
        Assert.Equal(TimeSpan.FromSeconds(20), history.Span);
        Assert.Equal(0.4, history.Peak?.UsedFraction);
        Assert.True(history.IsChartable);
    }

    [Fact]
    public void HistoryNeedsAFewPointsBeforeItCharts()
    {
        var history = new MemoryHistory();
        history.Record(Point(0, 0.5));
        history.Record(Point(5, 0.5));
        Assert.False(history.IsChartable);
    }

    [Fact]
    public void ChartRangeHasAMinimumSpanInsideZeroToOne()
    {
        var flat = MemoryHistory.Range([Point(0, 0.99), Point(10, 0.99)]);
        Assert.Equal(1, flat.Upper, 6);
        Assert.Equal(0.8, flat.Lower, 6);
        var wide = MemoryHistory.Range([Point(0, 0.2), Point(10, 0.8)]);
        Assert.Equal(0.05, wide.Lower, 6);
        Assert.Equal(0.95, wide.Upper, 6);
    }

    [Fact]
    public void JournalOpensAndClosesAnEpisode()
    {
        var journal = new PressureJournal();
        Assert.False(journal.Observe(Pressure.Normal, 0.5, [Chrome], At(0)));
        Assert.True(journal.Observe(Pressure.Warning, 0.9, [Chrome], At(10)));
        Assert.NotNull(journal.Open);
        Assert.True(journal.Observe(Pressure.Normal, 0.6, [], At(70)));
        Assert.Null(journal.Open);
        Assert.Single(journal.Episodes);
        Assert.Equal(TimeSpan.FromSeconds(60), journal.Episodes[0].Duration(At(1000)));
    }

    [Fact]
    public void JournalKeepsTheCulpritsFromTheWorstMoment()
    {
        var journal = new PressureJournal();
        journal.Observe(Pressure.Warning, 0.85, [Slack], At(0));
        journal.Observe(Pressure.Warning, 0.95, [Chrome], At(5));
        journal.Observe(Pressure.Warning, 0.90, [Slack], At(10));
        journal.Observe(Pressure.Critical, 0.80, [Chrome, Slack], At(15));
        Assert.Single(journal.Episodes);
        Assert.True(journal.Episodes[0].IsCritical);
        Assert.Equal([Chrome, Slack], journal.Episodes[0].Culprits);
    }

    [Fact]
    public void JournalMergesAFlapIntoOneEpisode()
    {
        var journal = new PressureJournal(mergeGap: TimeSpan.FromSeconds(120));
        journal.Observe(Pressure.Warning, 0.9, [Chrome], At(0));
        journal.Observe(Pressure.Normal, 0.7, [], At(30));
        journal.Observe(Pressure.Warning, 0.9, [Chrome], At(90));
        Assert.Single(journal.Episodes);
        journal.Observe(Pressure.Normal, 0.7, [], At(100));
        journal.Observe(Pressure.Warning, 0.9, [Chrome], At(400));
        Assert.Equal(2, journal.Episodes.Count);
    }

    [Fact]
    public void DanglingEpisodeEndsWhereItWasLastSeen()
    {
        var journal = new PressureJournal();
        journal.Observe(Pressure.Warning, 0.9, [Chrome], At(0));
        journal.Observe(Pressure.Warning, 0.9, [Chrome], At(45));
        journal.CloseDangling();
        Assert.Equal(At(45), journal.Episodes[0].End);
    }

    [Fact]
    public void SummaryNamesTheUsualSuspect()
    {
        var journal = new PressureJournal(mergeGap: TimeSpan.Zero);
        foreach (var (offset, culprit) in new[] { (0.0, Chrome), (1000, Slack), (2000, Chrome) })
        {
            journal.Observe(Pressure.Warning, 0.9, [culprit], At(offset));
            journal.Observe(Pressure.Normal, 0.5, [], At(offset + 60));
        }
        var summary = journal.Summary(At(-1), At(3000));
        Assert.Equal(3, summary?.Count);
        Assert.Equal(TimeSpan.FromSeconds(180), summary?.Total);
        Assert.Equal("Chrome", summary?.UsualSuspect);
        Assert.Equal(2, summary?.SuspectCount);
        Assert.Null(journal.Summary(At(2500), At(3000)));
    }

    [Fact]
    public void SummaryNamesNobodyWhenEveryoneIsTiedAtOne()
    {
        var journal = new PressureJournal(mergeGap: TimeSpan.Zero);
        foreach (var (offset, culprit) in new[] { (0.0, Chrome), (1000, Slack) })
        {
            journal.Observe(Pressure.Warning, 0.9, [culprit], At(offset));
            journal.Observe(Pressure.Normal, 0.5, [], At(offset + 60));
        }
        Assert.Null(journal.Summary(At(-1), At(3000))?.UsualSuspect);
    }

    [Fact]
    public void DiskHistorySamplesAtMostHourly()
    {
        var history = new DiskHistory();
        Assert.True(history.Record(100, At(0)));
        Assert.False(history.Record(99, At(1800)));
        Assert.True(history.Record(98, At(3600)));
        Assert.Equal(2, history.Samples.Count);
    }

    [Fact]
    public void ForecastNeedsADayAndAHalfOfData()
    {
        var history = new DiskHistory();
        for (var hour = 0; hour < 30; hour++) history.Record(500 * GB - (ulong)hour * GB, At(hour * 3600));
        Assert.Null(history.Forecast(At(30 * 3600)));
    }

    [Fact]
    public void ForecastPredictsWhenTheDiskFills()
    {
        var history = new DiskHistory();
        for (var day = 0; day <= 4; day++) history.Record(100 * GB - (ulong)day * 5 * GB, At(day * 86_400));
        var forecast = history.Forecast(At(4 * 86_400));
        Assert.NotNull(forecast);
        Assert.Equal(5.0 * GB, forecast!.BytesPerDay, 0);
        Assert.Equal(16, forecast.DaysUntilFull!.Value, 2);
    }

    [Fact]
    public void ForecastHasNoDeadlineWhenSpaceHolds()
    {
        var history = new DiskHistory();
        for (var day = 0; day <= 4; day++) history.Record(100 * GB + (ulong)(day % 2) * GB, At(day * 86_400));
        Assert.Null(history.Forecast(At(4 * 86_400))?.DaysUntilFull);
    }

    [Fact]
    public void WinsAddUp()
    {
        var wins = new Wins();
        Assert.True(wins.IsEmpty);
        wins = wins.AddQuit(3 * GB, 2, At(0)).AddClean(0, At(10)).AddClean(5 * GB, At(20));
        Assert.Equal(2, wins.Quits);
        Assert.Equal(1, wins.Cleans);
        Assert.Equal(3 * GB, wins.MemoryBytes);
        Assert.Equal(5 * GB, wins.DiskBytes);
        Assert.Equal(At(0), wins.Since);
    }

    [Fact]
    public void LedgerRoundTrips()
    {
        var folder = Path.Combine(Path.GetTempPath(), "ballast-ledger-" + Guid.NewGuid().ToString("N"));
        try
        {
            var ledger = new Ledger(folder);
            Assert.Empty(ledger.Journal().Episodes);
            Assert.True(ledger.Wins().IsEmpty);

            var journal = new PressureJournal();
            journal.Observe(Pressure.Critical, 0.97, [Chrome], At(0));
            ledger.Save(journal);
            var wins = new Wins().AddClean(42, At(0));
            ledger.Save(wins);
            var disk = new DiskHistory();
            disk.Record(7 * GB, At(0));
            ledger.Save(disk);

            var loaded = ledger.Journal().Episodes;
            Assert.Single(loaded);
            Assert.True(loaded[0].SameAs(journal.Episodes[0]));
            Assert.Equal(wins, ledger.Wins());
            Assert.Equal(disk.Samples, ledger.DiskHistory().Samples);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void LedgerShrugsOffACorruptFile()
    {
        var folder = Path.Combine(Path.GetTempPath(), "ballast-ledger-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "wins.json"), "{not json");
            Assert.True(new Ledger(folder).Wins().IsEmpty);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}

public class ForecastTextTests
{
    [Theory]
    [InlineData(0.8, "about a day")]
    [InlineData(5.4, "about 5 days")]
    [InlineData(40, "about 6 weeks")]
    [InlineData(120, "about 4 months")]
    [InlineData(400, "over a year")]
    public void Horizons(double days, string expected) => Assert.Equal(expected, ForecastText.Horizon(days));

    [Fact]
    public void LinesReadPlainly()
    {
        Assert.Equal("Losing 2.0 GB a day. Full in about 6 weeks.", ForecastText.Line(new DiskForecast(2.0 * (1UL << 30), 41)));
        Assert.Equal("Free space is holding steady this week.", ForecastText.Line(new DiskForecast(-5, null)));
        Assert.Equal("Free space is barely moving this week.", ForecastText.Line(new DiskForecast(100, null)));
    }
}
