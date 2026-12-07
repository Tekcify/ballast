using System.Text.Json;

namespace Ballast.Core.Tests;

/// <summary>
/// Checks the tuning engine against shared/tuning/machines.json, which an
/// independent calculation wrote. The Swift app runs the same file, so the
/// two engines cannot drift apart.
/// </summary>
public class TuningTests
{
    private static readonly JsonDocument Machines =
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "machines.json")));

    private static MachineProfile Profile(JsonElement m) => new(
        RamGB: m.GetProperty("ramGB").GetDouble(),
        ReservedGB: m.GetProperty("reservedGB").GetDouble(),
        PerformanceCores: m.GetProperty("performanceCores").GetInt32(),
        EfficiencyCores: m.GetProperty("efficiencyCores").GetInt32(),
        DiskGB: m.GetProperty("diskGB").GetDouble(),
        OnBattery: m.GetProperty("battery").GetBoolean(),
        IsArm: m.GetProperty("arm").GetBoolean(),
        Model: m.GetProperty("label").GetString() ?? "");

    private static JsonElement Machine(string id) =>
        Machines.RootElement.GetProperty("machines").EnumerateArray().Single(m => m.GetProperty("id").GetString() == id);

    public static TheoryData<string, TuningMode> Cases()
    {
        var data = new TheoryData<string, TuningMode>();
        foreach (var machine in Machines.RootElement.GetProperty("machines").EnumerateArray())
        {
            foreach (var mode in Enum.GetValues<TuningMode>()) data.Add(machine.GetProperty("id").GetString()!, mode);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void EverySampleMachineGetsTheExpectedValues(string id, TuningMode mode)
    {
        var machine = Machine(id);
        var expected = machine.GetProperty("expected").GetProperty(TuningSpec.ModeKey(mode));
        var actual = Tuner.Derive(Profile(machine), mode);

        Assert.Equal(
            expected.EnumerateObject().Select(p => p.Name).Order(),
            actual.Keys.Order());
        foreach (var property in expected.EnumerateObject())
        {
            var value = actual[property.Name].Value;
            var want = property.Value.ValueKind switch
            {
                JsonValueKind.True => 1,
                JsonValueKind.False => 0,
                _ => property.Value.GetDouble(),
            };
            Assert.True(Math.Abs(want - value) < 1e-9, $"{id} {mode} {property.Name}: expected {want}, got {value}");
        }
    }

    [Fact]
    public void TheMachinesCoverTheWholeRange()
    {
        var ram = Machines.RootElement.GetProperty("machines").EnumerateArray()
            .Select(m => m.GetProperty("ramGB").GetDouble()).ToList();
        Assert.Equal(8, ram.Min());
        Assert.True(ram.Max() >= 128);
        Assert.Contains(Machines.RootElement.GetProperty("machines").EnumerateArray(), m => m.GetProperty("diskGB").GetDouble() < 256);
    }

    [Fact]
    public void ReasonsSayWhereEachNumberCameFrom()
    {
        var intel = Tuner.Derive(Profile(Machine("mbp-2019-intel-16")), TuningMode.Balanced);
        Assert.Equal(4.3, intel["appFlagGB"].Value);
        Assert.Equal("35% of your usable 12.4 GB", intel["appFlagGB"].Why);
        Assert.Equal("15% of your 16 GB of memory", intel["swapWarningGB"].Why);
        Assert.Equal("2 × your 4 effective cores", intel["loadLimit"].Why);
        Assert.Equal("8 MB/min for each GB of your usable 12.4 GB", intel["leakMBPerMinute"].Why);
        Assert.Equal("One per 2 effective cores, fewer on battery", intel["scanJobs"].Why);
        Assert.Equal("Set by Balanced mode", intel["idleMinutes"].Why);
    }

    [Fact]
    public void ValuesOutsideTheLimitsSayTheyWereHeld()
    {
        var mini = Tuner.Derive(Profile(Machine("mac-mini-intel-8")), TuningMode.Balanced);
        Assert.Equal(256, mini["adviceFloorMB"].Value);
        Assert.Equal("4% of your usable 6 GB, raised to the 256 MB minimum", mini["adviceFloorMB"].Why);

        var studio = Tuner.Derive(Profile(Machine("studio-m2ultra-192")), TuningMode.Light);
        Assert.Equal(64, studio["appFlagGB"].Value);
        Assert.EndsWith("held at the 64 GB maximum", studio["appFlagGB"].Why);
    }

    [Fact]
    public void EveryValueHasALabelAndReadsNaturally()
    {
        var intel = Tuner.Derive(Profile(Machine("mbp-2019-intel-16")), TuningMode.Balanced);
        Assert.All(intel.Values, v => Assert.False(string.IsNullOrWhiteSpace(v.Label)));
        // ballast tune prints labels in a 32-character column.
        Assert.All(intel.Values, v => Assert.True(v.Label.Length <= 32, v.Label));
        Assert.Equal("Flag an app at", intel["appFlagGB"].Label);
        Assert.Equal("4.3 GB", intel["appFlagGB"].Display);
        Assert.Equal("8", intel["loadLimit"].Display);
        Assert.Equal("99 MB/min", intel["leakMBPerMinute"].Display);
        Assert.Equal("yes", intel["autoScanOnBattery"].Display);
        Assert.Equal("20%", intel["gateMemoryFreePercent"].Display);
        Assert.Equal("no", Tuner.Derive(Profile(Machine("mbp-2019-intel-16")), TuningMode.Light)["autoScanOnBattery"].Display);
    }

    [Fact]
    public void AnEfficiencyCoreCountsAsHalf()
    {
        Assert.Equal(4, new MachineProfile(16, 3, 4, 0, 500, false, false).EffectiveCores);
        Assert.Equal(6, new MachineProfile(8, 1.5, 2, 8, 256, true, false).EffectiveCores);
        Assert.Equal(14, new MachineProfile(64, 4, 12, 4, 2000, true, true).EffectiveCores);
    }

    [Fact]
    public void MaxSamplesFasterOnlyOnBigMachines()
    {
        var small = new MachineProfile(16, 2, 4, 4, 500, false, true);
        var big = new MachineProfile(64, 4, 12, 4, 2000, false, true);
        Assert.Equal(5, Tuner.Derive(small, TuningMode.Max)["refreshSeconds"].Value);
        Assert.Equal(3, Tuner.Derive(big, TuningMode.Max)["refreshSeconds"].Value);
        Assert.Equal(5, Tuner.Derive(big, TuningMode.Balanced)["refreshSeconds"].Value);
    }

    [Fact]
    public void ReservedMemoryAboveTheTotalNeverGoesNegative()
    {
        var odd = new MachineProfile(RamGB: 4, ReservedGB: 6, PerformanceCores: 0, EfficiencyCores: 0,
            DiskGB: 0, OnBattery: true, IsArm: false);
        Assert.Equal(0, odd.UsableGB);
        var values = Tuner.Derive(odd, TuningMode.Max);
        Assert.Equal(1.5, values["appFlagGB"].Value);
        Assert.Equal(1, values["heavyJobs"].Value);
        Assert.Equal(1, values["scanJobs"].Value);
        Assert.Equal(10, values["lowDiskGB"].Value);
        Assert.Equal(2, values["loadLimit"].Value);
    }

    [Fact]
    public void ExactMidpointsRoundUp()
    {
        Assert.Equal(10.8, Tuner.RoundToStep(10.75, 0.1));
        Assert.Equal(108, Tuner.RoundToStep(107.5, 1));
        Assert.Equal(3.3, Tuner.RoundToStep(3.25, 0.1));
        Assert.Equal(4.3, Tuner.RoundToStep(4.34, 0.1));
    }

    [Fact]
    public void LightIsNeverMoreEagerThanMax()
    {
        foreach (var machine in Machines.RootElement.GetProperty("machines").EnumerateArray())
        {
            var profile = Profile(machine);
            var light = Tuner.Derive(profile, TuningMode.Light);
            var max = Tuner.Derive(profile, TuningMode.Max);
            foreach (var key in new[] { "appFlagGB", "swapWarningGB", "leakMBPerMinute", "loadLimit", "idleMinutes", "dormantDays" })
            {
                Assert.True(light[key].Value >= max[key].Value, $"{machine.GetProperty("id")} {key}");
            }
            Assert.True(light["lowDiskGB"].Value <= max["lowDiskGB"].Value);
        }
    }

    [Fact]
    public void TheBundledSheetIsTheSharedOne()
    {
        var shared = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../shared/tuning/tuning.json"));
        Assert.True(File.Exists(shared), shared);
        using var stream = typeof(TuningSpec).Assembly.GetManifestResourceStream(TuningSpec.ResourceName)!;
        Assert.Equal(File.ReadAllText(shared), new StreamReader(stream).ReadToEnd());
    }

    [Theory]
    [InlineData("""{"modes":["light","balanced","max"],"settings":{"x":{"kind":"bogus"}}}""", "unknown kind")]
    [InlineData("""{"modes":["light","balanced"],"settings":{}}""", "mode max is missing")]
    [InlineData("""{"modes":["light","balanced","max"],"settings":{"x":{"label":"x","kind":"share","basis":"usableGB","step":1,"factor":{"light":1,"balanced":1}}}}""", "a mode has no value")]
    [InlineData("""{"modes":["light","balanced","max"],"settings":{"x":{"label":"x","kind":"share","basis":"cpu","step":1,"factor":{"light":1,"balanced":1,"max":1}}}}""", "unknown basis")]
    [InlineData("""{"modes":["light","balanced","max"],"settings":{"x":{"label":"x","kind":"fixed","value":{"light":1,"balanced":1}}}}""", "a mode has no value")]
    [InlineData("""{"modes":["light","balanced","max"],"settings":{"x":{"kind":"fixed","value":{"light":1,"balanced":1,"max":1}}}}""", "no label")]
    public void ASheetTheEngineCannotApplyIsRefused(string json, string reason)
    {
        var error = Assert.Throws<InvalidDataException>(() => TuningSpec.Parse(json));
        Assert.Contains(reason, error.Message);
    }
}
