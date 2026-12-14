using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Ballast.Core;

/// <summary>
/// The gate's limits as Ballast's settings keep them, read fresh by every
/// <c>ballast gate</c> call, so the Claude Code hook needs no numbers of its own.
/// The mode picks the limits tuning fits to this machine. A limit set by hand
/// replaces that one value, and a cleared limit follows the mode again.
/// Flags on the command line still win over both.
/// </summary>
public sealed record GateSettings(TuningMode Mode = TuningMode.Balanced, int? Jobs = null, double? Load = null, double? MemoryFreePercent = null)
{
    /// <summary>
    /// Where the settings live: kept across restarts, unlike the gate's own folder.
    /// <c>BALLAST_GATE_SETTINGS</c> points somewhere else, for tests.
    /// </summary>
    public static string DefaultFile()
    {
        if (Environment.GetEnvironmentVariable("BALLAST_GATE_SETTINGS") is { Length: > 0 } custom) return custom;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsMacOS()) return Path.Combine(home, "Library", "Application Support", "Ballast", "gate.json");
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Ballast", "gate.json");
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        return Path.Combine(string.IsNullOrEmpty(config) ? Path.Combine(home, ".config") : config, "ballast", "gate.json");
    }

    public bool HasOwnLimits => Jobs is not null || Load is not null || MemoryFreePercent is not null;

    /// <summary>The limits in effect on this machine.</summary>
    public GateLimits Resolve(MachineProfile machine)
    {
        var tuned = GateLimits.From(Tuner.Derive(machine, Mode));
        return new GateLimits(Jobs ?? tuned.Jobs, Load ?? tuned.Load, MemoryFreePercent ?? tuned.MemoryFreePercent);
    }

    /// <summary>How <c>gate status</c> says where the limits came from.</summary>
    public string Label => HasOwnLimits ? $"{TuningSpec.ModeKey(Mode)} mode, with limits set in Ballast" : $"{TuningSpec.ModeKey(Mode)} mode";

    /// <summary>The settings in a file, or the defaults when there is none or it can't be read.</summary>
    public static GateSettings Read(string file)
    {
        try
        {
            return File.Exists(file) ? Parse(File.ReadAllText(file)) : new GateSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new GateSettings();
        }
    }

    /// <summary>Reads the JSON the apps and the CLI write. Anything unreadable falls back to its default.</summary>
    public static GateSettings Parse(string text)
    {
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;
        }
        catch (JsonException)
        {
            return new GateSettings();
        }
        if (root is null) return new GateSettings();

        var mode = root["mode"] is JsonValue m && m.TryGetValue<string>(out var text2) && ParseMode(text2) is { } parsed ? parsed : TuningMode.Balanced;
        double? Number(string key, double min, double max) =>
            root[key] is JsonValue v && v.TryGetValue<double>(out var d) && d >= min && d <= max ? d : null;
        var jobs = Number("jobs", 1, 64);
        return new GateSettings(mode, jobs is { } j ? (int)Math.Round(j) : null, Number("load", 0.1, 10_000), Number("memoryFreePercent", 0, 100));
    }

    public string ToJson()
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, NewLine = "\n" }))
        {
            writer.WriteStartObject();
            writer.WriteString("mode", TuningSpec.ModeKey(Mode));
            if (Jobs is { } jobs) writer.WriteNumber("jobs", jobs);
            if (Load is { } load) writer.WriteNumber("load", load);
            if (MemoryFreePercent is { } free) writer.WriteNumber("memoryFreePercent", free);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray()) + "\n";
    }

    /// <summary>Writes the file whole, through a temporary file, so a reader never sees half of it.</summary>
    public void Save(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temporary = file + ".tmp-" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        File.WriteAllText(temporary, ToJson());
        File.Move(temporary, file, overwrite: true);
    }

    private static TuningMode? ParseMode(string? text) => text?.ToLowerInvariant() switch
    {
        "light" => TuningMode.Light,
        "balanced" => TuningMode.Balanced,
        "max" => TuningMode.Max,
        _ => null,
    };
}
