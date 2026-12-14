using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Ballast.Core;

/// <summary>
/// Sets up the gate for Claude Code in one step, and undoes it:
/// <list type="bullet">
/// <item>On a Mac or Linux, links <c>~/.local/bin/ballast</c> to the ballast that
/// runs the setup, the copy inside the app, so the hook follows app updates. A
/// ballast already there is kept aside and comes back on Undo.</item>
/// <item>Writes the plain hook into Claude Code's settings.json, replacing any
/// gate hook already there.</item>
/// <item>Carries limits written into the old hook into Ballast's settings, so
/// nothing changes until they are changed in Ballast.</item>
/// </list>
/// What was done is kept in a record beside the settings, for Undo.
/// </summary>
public sealed class ClaudeCodeSetup(string claudeSettingsFile, string gateSettingsFile, string? linkPath)
{
    public static ClaudeCodeSetup Default() => new(ClaudeCodeHook.SettingsFile(), GateSettings.DefaultFile(), DefaultLink());

    /// <summary>Where the command goes on a Mac or Linux; Windows runs the app's copy by its own path.</summary>
    public static string? DefaultLink() => OperatingSystem.IsWindows()
        ? null
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "ballast");

    public string RecordFile => Path.Combine(Path.GetDirectoryName(gateSettingsFile)!, "claude-code-hook.json");

    /// <summary>What setting up would do, in plain words, and whether it is done already.</summary>
    public sealed record Plan(string Command, string SettingsFile, string? Link, IReadOnlyList<string> Replaced, GateSettings Settings, bool Done, IReadOnlyList<string> Steps);

    /// <summary>The record Undo reads.</summary>
    internal sealed record Record(string SettingsFile, string? Before, string Written, string Command, IReadOnlyList<string> Replaced, string? Link, string? LinkKeptAs, string? LinkWasTo);

    public bool IsSetUp => ReadRecord() is { } record && File.Exists(record.SettingsFile)
        && ClaudeCodeHook.GateHooks(Read(record.SettingsFile)).Contains(record.Command);

    public Plan Preview(string executable)
    {
        var command = ClaudeCodeHook.CommandFor(linkPath ?? executable);
        var text = Read(claudeSettingsFile);
        var existing = ClaudeCodeHook.GateHooks(text);
        var replaced = existing.Where(c => c != command).ToList();
        var settings = ClaudeCodeHook.CarryOver(GateSettings.Read(gateSettingsFile), replaced);
        var done = existing.Count == 1 && existing[0] == command && LinkPointsAt(executable);

        var steps = new List<string>();
        if (linkPath is not null && !LinkPointsAt(executable))
        {
            steps.Add(File.Exists(linkPath) || IsLink(linkPath)
                ? $"Points {Tilde(linkPath)} at the ballast inside the app, so it updates with the app. The one there now is kept aside and comes back on Undo."
                : $"Adds {Tilde(linkPath)}, pointing at the ballast inside the app, so it updates with the app.");
        }
        steps.Add(replaced.Count > 0
            ? $"Replaces the hook in {Tilde(claudeSettingsFile)} with \"{command}\". Nothing else in the file changes."
            : $"Adds a Bash hook to {Tilde(claudeSettingsFile)}: \"{command}\". Nothing else in the file changes.");
        var carried = Describe(settings, GateSettings.Read(gateSettingsFile));
        if (carried.Length > 0) steps.Add($"Keeps the limits the old hook set ({carried}) as Ballast's own, so nothing changes until you change them.");
        return new Plan(command, claudeSettingsFile, linkPath, replaced, settings, done, steps);
    }

    /// <exception cref="FormatException">Claude Code's settings.json isn't a JSON object; nothing was changed.</exception>
    public Plan Apply(string executable)
    {
        var plan = Preview(executable);
        if (plan.Done) return plan;
        var before = Read(claudeSettingsFile);
        var edit = ClaudeCodeHook.Install(before, plan.Command);

        string? keptAs = null, wasTo = null;
        if (linkPath is not null && !LinkPointsAt(executable))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);
            if (IsLink(linkPath))
            {
                wasTo = new FileInfo(linkPath).LinkTarget;
                File.Delete(linkPath);
            }
            else if (File.Exists(linkPath))
            {
                keptAs = linkPath + ".before-ballast-setup";
                File.Move(linkPath, keptAs, overwrite: true);
            }
            File.CreateSymbolicLink(linkPath, executable);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(claudeSettingsFile)!);
        WriteWhole(claudeSettingsFile, edit.Text);
        if (plan.Settings != GateSettings.Read(gateSettingsFile)) plan.Settings.Save(gateSettingsFile);
        var earlier = ReadRecord();
        WriteRecord(new Record(
            claudeSettingsFile,
            earlier?.SettingsFile == claudeSettingsFile ? earlier.Before : before,
            edit.Text,
            plan.Command,
            earlier?.Replaced ?? edit.Replaced,
            linkPath,
            keptAs ?? earlier?.LinkKeptAs,
            wasTo ?? earlier?.LinkWasTo));
        return plan with { Done = true };
    }

    /// <summary>
    /// Takes the setup back: the settings file as it was when nothing else has
    /// changed it since, otherwise just the hook out and the old one back in;
    /// the link removed and what was there before put back. False when there was
    /// nothing to undo.
    /// </summary>
    public bool Undo()
    {
        if (ReadRecord() is not { } record) return false;
        var now = Read(record.SettingsFile);
        if (now is not null)
        {
            if (now == record.Written)
            {
                if (record.Before is null) File.Delete(record.SettingsFile);
                else WriteWhole(record.SettingsFile, record.Before);
            }
            else if (ClaudeCodeHook.Remove(now, record.Command, record.Replaced) is { } restored)
            {
                WriteWhole(record.SettingsFile, restored);
            }
        }
        if (record.Link is { } link && IsLink(link))
        {
            File.Delete(link);
            if (record.LinkKeptAs is { } kept && File.Exists(kept)) File.Move(kept, link);
            else if (record.LinkWasTo is { } target) File.CreateSymbolicLink(link, target);
        }
        File.Delete(RecordFile);
        return true;
    }

    private bool LinkPointsAt(string executable) =>
        linkPath is null || (IsLink(linkPath) && new FileInfo(linkPath).LinkTarget == executable);

    private static bool IsLink(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget is not null;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static string? Read(string file)
    {
        try
        {
            return File.Exists(file) ? File.ReadAllText(file) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void WriteWhole(string file, string text)
    {
        var temporary = file + ".ballast-tmp";
        File.WriteAllText(temporary, text, new UTF8Encoding(false));
        File.Move(temporary, file, overwrite: true);
    }

    private static string Describe(GateSettings after, GateSettings before)
    {
        var parts = new List<string>();
        if (after.Load != before.Load && after.Load is { } load) parts.Add($"load {load:0.#}");
        if (after.MemoryFreePercent != before.MemoryFreePercent && after.MemoryFreePercent is { } free) parts.Add($"{free:0.#}% memory free");
        if (after.Jobs != before.Jobs && after.Jobs is { } jobs) parts.Add($"{jobs} heavy {(jobs == 1 ? "job" : "jobs")} at once");
        return string.Join(", ", parts);
    }

    private static string Tilde(string path)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return !OperatingSystem.IsWindows() && path.StartsWith(home + "/", StringComparison.Ordinal) ? "~" + path[home.Length..] : path;
    }

    private Record? ReadRecord()
    {
        if (Read(RecordFile) is not { } text) return null;
        try
        {
            if (JsonNode.Parse(text) is not JsonObject o) return null;
            string? S(string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            var replaced = o["replaced"] is JsonArray a ? a.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).OfType<string>().ToList() : [];
            if (S("settingsFile") is not { } file || S("written") is not { } written || S("command") is not { } command) return null;
            return new Record(file, S("before"), written, command, replaced, S("link"), S("linkKeptAs"), S("linkWasTo"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void WriteRecord(Record record)
    {
        var o = new JsonObject
        {
            ["settingsFile"] = record.SettingsFile,
            ["before"] = record.Before,
            ["written"] = record.Written,
            ["command"] = record.Command,
            ["replaced"] = new JsonArray(record.Replaced.Select(r => (JsonNode?)JsonValue.Create(r)).ToArray()),
            ["link"] = record.Link,
            ["linkKeptAs"] = record.LinkKeptAs,
            ["linkWasTo"] = record.LinkWasTo,
        };
        Directory.CreateDirectory(Path.GetDirectoryName(RecordFile)!);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, NewLine = "\n" }))
        {
            o.WriteTo(writer);
        }
        WriteWhole(RecordFile, Encoding.UTF8.GetString(buffer.ToArray()) + "\n");
    }
}
