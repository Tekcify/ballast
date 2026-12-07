using System.Text.Json;

namespace Ballast.Core.Tests;

public class WindowsMachineTests
{
    [Fact]
    public void HybridChipSplitsCoresByEfficiencyClass()
    {
        // A 6P + 8E Intel chip: performance cores report class 1, efficiency cores 0.
        byte[] classes = [1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0];
        Assert.Equal((6, 8), WindowsMachine.CountCores(classes));
    }

    [Fact]
    public void SameClassEverywhereMeansNoEfficiencyCores()
    {
        Assert.Equal((8, 0), WindowsMachine.CountCores(new byte[8]));
    }

    [Fact]
    public void NoReadingFallsBackToTheProcessorCount()
    {
        var (performance, efficiency) = WindowsMachine.CountCores([]);
        Assert.Equal(Math.Max(Environment.ProcessorCount, 1), performance);
        Assert.Equal(0, efficiency);
    }

    [Fact]
    public void ReservedCountsHiddenMemoryAndNonpagedPool()
    {
        const ulong Gig = 1UL << 30;
        Assert.Equal(Gig + Gig / 2, WindowsMachine.ReservedBytes(16 * Gig, 15 * Gig, Gig / 2));
        // Visible above installed (a probe glitch) never goes negative.
        Assert.Equal(Gig / 2, WindowsMachine.ReservedBytes(15 * Gig, 16 * Gig, Gig / 2));
    }

    [Fact]
    public void CardLinesReadPlainly()
    {
        var machine = new MachineProfile(32, 1.5, 6, 8, 953.9, OnBattery: false, IsArm: false, "XPS 15");
        Assert.Equal("x64 · 6 performance + 8 efficiency cores", WindowsMachine.ChipLine(machine));
        Assert.Equal("32 GB memory, 1.5 GB held by Windows, 30.5 GB for apps", WindowsMachine.MemoryLine(machine));
        Assert.Equal("Arm · 12 cores", WindowsMachine.ChipLine(machine with { PerformanceCores = 12, EfficiencyCores = 0, IsArm = true }));
    }

    [Fact]
    public void TuningModeIsSavedByName()
    {
        var settings = new Settings { TuningMode = TuningMode.Max };
        var json = JsonSerializer.Serialize(settings);
        Assert.Contains("\"TuningMode\":\"Max\"", json);
        Assert.Equal(TuningMode.Max, JsonSerializer.Deserialize<Settings>(json)!.TuningMode);
        Assert.Equal(TuningMode.Balanced, JsonSerializer.Deserialize<Settings>("{}")!.TuningMode);
    }
}
