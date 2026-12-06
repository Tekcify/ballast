using System.Text.Json;

namespace Ballast.Core.Tests;

public class VitalsTests
{
    private const ulong GB = 1UL << 30;
    private const long Second = 10_000_000;
    private static readonly DateTime Start = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>A sample <paramref name="seconds"/> in, with the given running totals.</summary>
    private static VitalsCounters At(int seconds, uint pageReads = 0, long compressionCpu = 0, double busyShare = 0.5, int cpus = 8) =>
        new(Start.AddSeconds(seconds), pageReads, 4096, compressionCpu,
            Idle: (long)(seconds * Second * cpus * (1 - busyShare)),
            Busy: seconds * Second * cpus);

    private static MemorySample Calm => new() { TotalBytes = 16 * GB, AvailableBytes = 8 * GB, CommitBytes = 8 * GB, CommitLimitBytes = 24 * GB };

    [Fact]
    public void NothingUntilThirtySecondsHaveBeenSeen()
    {
        var tracker = new VitalsTracker();
        tracker.Record(At(0));
        tracker.Record(At(20));
        Assert.Null(tracker.Churn);
        Assert.Null(tracker.Load(8));

        tracker.Record(At(30));
        Assert.NotNull(tracker.Churn);
        Assert.NotNull(tracker.Load(8));
    }

    [Fact]
    public void CompressionCpuIsAShareOfOneCpu()
    {
        var tracker = new VitalsTracker();
        tracker.Record(At(0, compressionCpu: 0));
        tracker.Record(At(40, compressionCpu: 12 * Second));   // 12 s of CPU in 40 s

        var churn = tracker.Churn!;
        Assert.Equal(0.3, churn.CompressionCpuShare, 3);
        Assert.True(churn.IsThrashing);
    }

    [Fact]
    public void HardFaultsBecomeBytesPerSecondAcrossTheCounterWrap()
    {
        var tracker = new VitalsTracker();
        var nearTop = uint.MaxValue - 1000;
        tracker.Record(At(0, pageReads: nearTop));
        // 160,000 pages of 4 KB over 40 s is 16,000 KB/s, about 15.6 MB/s, past the counter's wrap.
        tracker.Record(At(40, pageReads: unchecked(nearTop + 160_000)));

        var churn = tracker.Churn!;
        Assert.Equal(160_000 * 4096 / 40.0, churn.HardFaultBytesPerSecond, 0);
        Assert.True(churn.IsThrashing);
    }

    [Fact]
    public void QuietMemoryIsNotThrashing()
    {
        var tracker = new VitalsTracker();
        tracker.Record(At(0, pageReads: 100, compressionCpu: 0));
        tracker.Record(At(60, pageReads: 2_100, compressionCpu: 3 * Second));   // 5% of a CPU, 136 KB/s

        Assert.False(tracker.Churn!.IsThrashing);
    }

    [Fact]
    public void ACompressionRestartStartsOver()
    {
        var tracker = new VitalsTracker();
        tracker.Record(At(0, compressionCpu: 50 * Second));
        tracker.Record(At(40, compressionCpu: 60 * Second));
        tracker.Record(At(45, compressionCpu: 1 * Second));   // the process came back with fresh totals

        Assert.Null(tracker.Churn);
    }

    [Fact]
    public void OnlyTheLastMinuteCounts()
    {
        var tracker = new VitalsTracker();
        tracker.Record(At(0, compressionCpu: 0));
        tracker.Record(At(30, compressionCpu: 30 * Second));   // a burst: a whole CPU for 30 s
        tracker.Record(At(95, compressionCpu: 30 * Second));
        tracker.Record(At(130, compressionCpu: 30 * Second));

        Assert.Equal(0, tracker.Churn!.CompressionCpuShare, 3);
    }

    [Fact]
    public void LoadIsTheBusyShareOverTheMinute()
    {
        var tracker = new VitalsTracker();
        tracker.Record(At(0, busyShare: 0.95));
        tracker.Record(At(60, busyShare: 0.95));

        var load = tracker.Load(8)!;
        Assert.Equal(0.95, load.BusyFraction, 3);
        Assert.Equal(7.6, load.Equivalent, 3);
        Assert.True(load.IsOverloaded);
        Assert.Equal("95%", load.Value);
        Assert.Equal("on 8 CPUs", load.Note);

        Assert.False(new LoadReading(0.5, 8).IsOverloaded);
    }

    [Fact]
    public void ChurnCardOnlyWhenPressureLooksFine()
    {
        var churn = new ChurnRate(0.4, 12 * 1_048_576);
        var advice = Advisor.ChurnAdvice(new AdvisorInput { Memory = Calm, Churn = churn });
        Assert.NotNull(advice);
        Assert.Equal("churn", advice.Id);
        Assert.Contains("40% of a CPU", advice.Detail);
        Assert.Contains("back from disk", advice.Detail);

        var strained = Calm with { AvailableBytes = GB / 2 };
        Assert.Null(Advisor.ChurnAdvice(new AdvisorInput { Memory = strained, Churn = churn }));
        Assert.Null(Advisor.ChurnAdvice(new AdvisorInput { Memory = Calm, Churn = new ChurnRate(0.05, 1024) }));
        Assert.Null(Advisor.ChurnAdvice(new AdvisorInput { Memory = Calm }));
    }

    [Fact]
    public void TheChurnCardReachesTheAdvice()
    {
        var advice = Advisor.Advise(new AdvisorInput { Memory = Calm, Churn = new ChurnRate(0.4, 0) }, new Settings(), Start);
        Assert.Contains(advice, a => a.Id == "churn");
    }

    [Fact]
    public void SpikeReasonsNameWhatWentWrong()
    {
        Assert.Empty(SpikeRecorder.Reasons(Pressure.Normal, new LoadReading(0.3, 8), new ChurnRate(0.01, 0)));

        var reasons = SpikeRecorder.Reasons(Pressure.Critical, new LoadReading(0.97, 8), new ChurnRate(0.5, 0));
        Assert.Equal(3, reasons.Count);
        Assert.Equal("memory pressure critical", reasons[0]);
        Assert.Equal("processor 97% busy on 8 CPUs", reasons[1]);
        Assert.StartsWith("compression using 50% of a CPU", reasons[2]);
    }

    [Fact]
    public void SpikesWaitFifteenMinutesBetweenSaves()
    {
        var recorder = new SpikeRecorder();
        string[] why = ["memory pressure warning"];
        Assert.False(recorder.ShouldSave([], Start));
        Assert.True(recorder.ShouldSave(why, Start));
        Assert.False(recorder.ShouldSave(why, Start.AddMinutes(14)));
        Assert.True(recorder.ShouldSave(why, Start.AddMinutes(15)));
    }

    [Fact]
    public void SavedSnapshotsKeepTheNewestTwentyAndNoCommandLines()
    {
        var folder = Path.Combine(Path.GetTempPath(), "ballast-spikes-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "notes.txt"), "mine");
            for (var i = 0; i < 25; i++)
            {
                var path = SpikeRecorder.Save(new SpikeSnapshot
                {
                    At = Start.AddMinutes(i * 15),
                    Reasons = ["memory pressure warning"],
                    Pressure = "warning",
                    UsedBytes = 12 * GB,
                    TotalBytes = 16 * GB,
                    Apps = [new SpikeSnapshot.App("Chrome", 4 * GB, 12.5, 30)],
                    Tools = [new SpikeSnapshot.Tool("ballast", "Pylance", "no Python files here", GB / 2)],
                }, folder);
                Assert.NotNull(path);
            }

            Assert.Equal(SpikeRecorder.Keep, SpikeRecorder.Count(folder));
            Assert.True(File.Exists(Path.Combine(folder, "notes.txt")));   // only its own files are pruned
            var names = Directory.GetFiles(folder, "spike-*.json").Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal("spike-2026-12-06T131500Z.json", names[0]);   // the five oldest are gone

            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, names[^1])));
            var root = json.RootElement;
            Assert.Equal("warning", root.GetProperty("pressure").GetString());
            Assert.Equal("Chrome", root.GetProperty("apps")[0].GetProperty("name").GetString());
            Assert.Equal("Pylance", root.GetProperty("tools")[0].GetProperty("name").GetString());
            Assert.False(root.TryGetProperty("commandLine", out _));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
