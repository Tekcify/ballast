using Ballast.Core;
using Xunit;

namespace Ballast.Core.Tests;

public sealed class GateSettingsTests
{
    private static readonly MachineProfile Machine = new(16, 3.6, 8, 0, 466, false, false);

    [Fact]
    public void TheModeSetsTheLimitsAndALimitSetByHandReplacesOnlyItself()
    {
        var tuned = GateLimits.From(Tuner.Derive(Machine, TuningMode.Balanced));
        Assert.Equal(tuned, new GateSettings().Resolve(Machine));

        var own = new GateSettings(TuningMode.Balanced, Load: 32).Resolve(Machine);
        Assert.Equal(32, own.Load);
        Assert.Equal(tuned.Jobs, own.Jobs);
        Assert.Equal(tuned.MemoryFreePercent, own.MemoryFreePercent);
        Assert.Equal("balanced mode", new GateSettings().Label);
        Assert.Contains("limits set in Ballast", new GateSettings(Load: 32).Label);
    }

    [Fact]
    public void SettingsRoundTripAndAnythingUnreadableFallsBack()
    {
        var settings = new GateSettings(TuningMode.Max, 2, 32, 20);
        Assert.Equal(settings, GateSettings.Parse(settings.ToJson()));
        Assert.Equal(new GateSettings(), GateSettings.Parse("not json"));
        Assert.Equal(new GateSettings(), GateSettings.Parse("""{ "mode": "turbo", "load": -4, "memoryFreePercent": 140, "jobs": 0 }"""));
        Assert.Equal(new GateSettings(Load: 12), GateSettings.Parse("""{ "load": 12, } // trailing comma"""));
    }

    [Fact]
    public void SavingWritesTheWholeFile()
    {
        var file = Path.Combine(Path.GetTempPath(), "ballast-gate-settings-" + Guid.NewGuid(), "gate.json");
        try
        {
            Assert.Equal(new GateSettings(), GateSettings.Read(file));
            new GateSettings(Load: 24).Save(file);
            Assert.Equal(new GateSettings(Load: 24), GateSettings.Read(file));
            Assert.Single(Directory.GetFiles(Path.GetDirectoryName(file)!));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(file)!, recursive: true);
        }
    }
}

public sealed class ClaudeCodeHookTests
{
    private const string Ours = "/Users/me/.local/bin/ballast gate hook";

    [Theory]
    [InlineData("ballast gate hook", true)]
    [InlineData("/Users/me/.local/bin/ballast gate hook --load 32 --free 20", true)]
    [InlineData("\"C:\\Program Files\\Ballast\\ballast.exe\" gate hook", true)]
    [InlineData("ballast gate -- npx vitest", false)]
    [InlineData("notballast gate hook", false)]
    [InlineData("echo hi", false)]
    public void GateHooksAreFoundByAnyPathAndFlags(string command, bool expected) =>
        Assert.Equal(expected, ClaudeCodeHook.IsGateHook(command));

    [Fact]
    public void AnOldHookIsReplacedInPlaceAndEverythingElseKeepsItsOrder()
    {
        const string before = """
            {
              "model": "opus",
              "hooks": {
                "PreToolUse": [
                  { "matcher": "Edit", "hooks": [ { "type": "command", "command": "lint-staged" } ] },
                  { "matcher": "Bash", "hooks": [ { "type": "command", "command": "/Users/me/.local/bin/ballast gate hook --load 32 --free 20", "timeout": 600 } ] }
                ],
                "Stop": [ { "hooks": [ { "type": "command", "command": "say done" } ] } ]
              },
              "permissions": { "allow": [ "Bash(ls:*)" ] }
            }

            """;
        var edit = ClaudeCodeHook.Install(before, Ours);
        Assert.Equal(["/Users/me/.local/bin/ballast gate hook --load 32 --free 20"], edit.Replaced);
        Assert.Equal([Ours], ClaudeCodeHook.GateHooks(edit.Text));
        Assert.True(edit.Text.IndexOf("\"model\"", StringComparison.Ordinal) < edit.Text.IndexOf("\"hooks\"", StringComparison.Ordinal));
        Assert.True(edit.Text.IndexOf("\"hooks\"", StringComparison.Ordinal) < edit.Text.IndexOf("\"permissions\"", StringComparison.Ordinal));
        Assert.True(edit.Text.IndexOf("lint-staged", StringComparison.Ordinal) < edit.Text.IndexOf(Ours, StringComparison.Ordinal));
        Assert.Contains("say done", edit.Text);
        Assert.Contains("Bash(ls:*)", edit.Text);
        Assert.Matches(@"\}\r?\n$", edit.Text);

        var undone = ClaudeCodeHook.Remove(edit.Text, Ours, edit.Replaced)!;
        Assert.Equal(["/Users/me/.local/bin/ballast gate hook --load 32 --free 20"], ClaudeCodeHook.GateHooks(undone));
        Assert.Contains("lint-staged", undone);
    }

    [Fact]
    public void TheFileKeepsItsOwnLineEndingsOnEveryPlatform()
    {
        var crlf = ClaudeCodeHook.Install("{\r\n  \"model\": \"opus\"\r\n}\r\n", Ours).Text;
        Assert.DoesNotContain("\n", crlf.Replace("\r\n", "", StringComparison.Ordinal));
        Assert.EndsWith("}\r\n", crlf);
        var lf = ClaudeCodeHook.Install("{\n  \"model\": \"opus\"\n}\n", Ours).Text;
        Assert.DoesNotContain("\r", lf);
        Assert.DoesNotContain("\r", ClaudeCodeHook.Install(null, Ours).Text);
        Assert.DoesNotContain("\r", new GateSettings(Load: 4).ToJson());
    }

    [Fact]
    public void AMissingFileGetsJustTheHookAndABrokenOneIsLeftAlone()
    {
        var made = ClaudeCodeHook.Install(null, Ours);
        Assert.Equal([Ours], ClaudeCodeHook.GateHooks(made.Text));
        Assert.Empty(made.Replaced);
        Assert.Equal("{}\n", ClaudeCodeHook.Remove(made.Text, Ours, []));
        Assert.Throws<FormatException>(() => ClaudeCodeHook.Install("[1, 2]", Ours));
        Assert.Throws<FormatException>(() => ClaudeCodeHook.Install("{ \"hooks\": 3 }", Ours));
        Assert.Throws<FormatException>(() => ClaudeCodeHook.Install("{ broken", Ours));
    }

    [Fact]
    public void LimitsWrittenIntoTheOldHookCarryOverUnlessBallastHasItsOwn()
    {
        var carried = ClaudeCodeHook.CarryOver(new GateSettings(), ["ballast gate hook --load 32 --free 20"]);
        Assert.Equal(new GateSettings(Load: 32, MemoryFreePercent: 20), carried);
        var kept = ClaudeCodeHook.CarryOver(new GateSettings(Load: 12), ["ballast gate hook --load 32"]);
        Assert.Equal(12, kept.Load);
        Assert.Equal(new GateSettings(TuningMode.Max), ClaudeCodeHook.CarryOver(new GateSettings(), ["ballast gate hook --mode max"]));
    }

    [Fact]
    public void APathWithSpacesIsQuoted()
    {
        Assert.Equal("\"C:\\Program Files\\Ballast\\ballast.exe\" gate hook", ClaudeCodeHook.CommandFor("C:\\Program Files\\Ballast\\ballast.exe"));
        Assert.Equal(Ours, ClaudeCodeHook.CommandFor("/Users/me/.local/bin/ballast"));
    }
}

public sealed class ClaudeCodeSetupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ballast-claude-setup-" + Guid.NewGuid());
    private string Claude => Path.Combine(_root, "claude", "settings.json");
    private string Gate => Path.Combine(_root, "ballast", "gate.json");
    private string Link => Path.Combine(_root, "bin", "ballast");
    private string App => Path.Combine(_root, "Ballast.app", "Contents", "Helpers", "ballast");

    public ClaudeCodeSetupTests()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(App)!);
        File.WriteAllText(App, "new");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void SettingUpAndUndoingLeavesEverythingAsItWas()
    {
        const string original = """
            {
              "model": "opus",
              "hooks": { "PreToolUse": [ { "matcher": "Bash", "hooks": [ { "type": "command", "command": "ballast gate hook --load 32 --free 20", "timeout": 600 } ] } ] }
            }

            """;
        Directory.CreateDirectory(Path.GetDirectoryName(Claude)!);
        File.WriteAllText(Claude, original);
        var setup = new ClaudeCodeSetup(Claude, Gate, linkPath: null);

        var plan = setup.Preview(App);
        Assert.False(plan.Done);
        Assert.Contains(plan.Steps, s => s.Contains("load 32") && s.Contains("20% memory free"));
        Assert.Equal(original, File.ReadAllText(Claude));

        setup.Apply(App);
        Assert.True(setup.IsSetUp);
        Assert.Equal([ClaudeCodeHook.CommandFor(App)], ClaudeCodeHook.GateHooks(File.ReadAllText(Claude)));
        Assert.Equal(new GateSettings(Load: 32, MemoryFreePercent: 20), GateSettings.Read(Gate));
        Assert.True(setup.Preview(App).Done);

        Assert.True(setup.Undo());
        Assert.Equal(original, File.ReadAllText(Claude));
        Assert.False(setup.IsSetUp);
        Assert.False(setup.Undo());
    }

    [Fact]
    public void UndoAfterOtherEditsTakesOutOnlyTheHook()
    {
        var setup = new ClaudeCodeSetup(Claude, Gate, linkPath: null);
        setup.Apply(App);
        File.WriteAllText(Claude, File.ReadAllText(Claude).Replace("{\n", "{\n  \"theme\": \"dark\",\n", StringComparison.Ordinal));
        Assert.True(setup.Undo());
        var after = File.ReadAllText(Claude);
        Assert.Contains("\"theme\": \"dark\"", after);
        Assert.Empty(ClaudeCodeHook.GateHooks(after));
    }

    [Fact]
    public void AnOlderCopyOfBallastIsKeptAsideAndComesBack()
    {
        if (OperatingSystem.IsWindows()) return; // links are for a Mac and Linux
        Directory.CreateDirectory(Path.GetDirectoryName(Link)!);
        File.WriteAllText(Link, "old");
        var setup = new ClaudeCodeSetup(Claude, Gate, Link);

        setup.Apply(App);
        Assert.Equal(App, new FileInfo(Link).LinkTarget);
        Assert.Equal("new", File.ReadAllText(Link));
        Assert.Equal([ClaudeCodeHook.CommandFor(Link)], ClaudeCodeHook.GateHooks(File.ReadAllText(Claude)));

        Assert.True(setup.Undo());
        Assert.Null(new FileInfo(Link).LinkTarget);
        Assert.Equal("old", File.ReadAllText(Link));
        Assert.False(File.Exists(Claude), "the settings file Ballast created is gone again");
    }

    [Fact]
    public void ABrokenSettingsFileChangesNothing()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Claude)!);
        File.WriteAllText(Claude, "{ broken");
        var setup = new ClaudeCodeSetup(Claude, Gate, linkPath: null);
        Assert.Throws<FormatException>(() => setup.Apply(App));
        Assert.Equal("{ broken", File.ReadAllText(Claude));
        Assert.False(File.Exists(setup.RecordFile));
    }
}
