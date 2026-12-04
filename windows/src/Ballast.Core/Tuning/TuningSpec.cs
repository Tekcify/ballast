using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ballast.Core;

/// <summary>
/// The shared rule sheet, <c>shared/tuning/tuning.json</c>, as bundled into this
/// library. Every Ballast app reads the same file, so they tune alike.
/// </summary>
public sealed class TuningSpec
{
    public static readonly IReadOnlySet<string> Kinds = new HashSet<string>
    {
        "share", "heavyJobs", "scanJobs", "refresh", "fixed", "flag",
    };

    public static readonly IReadOnlySet<string> Bases = new HashSet<string>
    {
        "usableGB", "usableMB", "ramGB", "diskGB", "effectiveCores",
    };

    public int Version { get; init; }
    public List<string> Modes { get; init; } = [];
    public Dictionary<string, TuningRule> Settings { get; init; } = [];

    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    private static readonly Lazy<TuningSpec> Bundled = new(() =>
    {
        using var stream = typeof(TuningSpec).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidDataException($"{ResourceName} is not bundled");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    });

    internal const string ResourceName = "Ballast.Core.tuning.json";

    public static TuningSpec Default => Bundled.Value;

    public static TuningSpec Parse(string json)
    {
        var spec = JsonSerializer.Deserialize<TuningSpec>(json, Options)
            ?? throw new InvalidDataException("tuning spec is empty");
        spec.Validate();
        return spec;
    }

    public static string ModeKey(TuningMode mode) => mode switch
    {
        TuningMode.Light => "light",
        TuningMode.Balanced => "balanced",
        _ => "max",
    };

    /// <summary>
    /// Refuses a sheet the engine cannot apply in full, so a typo fails a test
    /// instead of quietly leaving a setting at zero.
    /// </summary>
    private void Validate()
    {
        foreach (var mode in Enum.GetValues<TuningMode>())
        {
            if (!Modes.Contains(ModeKey(mode))) throw new InvalidDataException($"mode {ModeKey(mode)} is missing");
        }

        foreach (var (key, rule) in Settings)
        {
            if (!Kinds.Contains(rule.Kind)) throw new InvalidDataException($"{key}: unknown kind {rule.Kind}");
            if (string.IsNullOrWhiteSpace(rule.Label)) throw new InvalidDataException($"{key}: no label");
            var perMode = rule.Kind switch
            {
                "share" => rule.Factor,
                "heavyJobs" or "scanJobs" => rule.Add,
                "refresh" => rule.Seconds,
                _ => null,
            };
            if (rule.Kind is "fixed" or "flag")
            {
                if (Modes.Any(m => rule.Value?.ContainsKey(m) != true)) throw new InvalidDataException($"{key}: a mode has no value");
            }
            else if (Modes.Any(m => perMode?.ContainsKey(m) != true))
            {
                throw new InvalidDataException($"{key}: a mode has no value");
            }
            if (rule.Kind == "share")
            {
                if (rule.Basis is null || !Bases.Contains(rule.Basis)) throw new InvalidDataException($"{key}: unknown basis {rule.Basis}");
                if (rule.Step is not > 0) throw new InvalidDataException($"{key}: step must be positive");
            }
            if (rule.Kind is "share" or "heavyJobs" or "scanJobs" && rule.Min > rule.Max)
            {
                throw new InvalidDataException($"{key}: min is above max");
            }
        }
    }
}

public sealed class TuningRule
{
    public string Kind { get; init; } = "";
    public string Label { get; init; } = "";
    public string? Basis { get; init; }
    public string Unit { get; init; } = "";
    public double? Step { get; init; }
    public Dictionary<string, double>? Factor { get; init; }
    public double Min { get; init; }
    public double Max { get; init; } = double.MaxValue;
    public double GbPerJob { get; init; } = 1;
    public double CoresPerJob { get; init; } = 1;
    public Dictionary<string, double>? Add { get; init; }
    public double BatteryAdd { get; init; }
    public Dictionary<string, double>? Seconds { get; init; }
    public FastRefresh? Fast { get; init; }
    public Dictionary<string, JsonElement>? Value { get; init; }
}

public sealed class FastRefresh
{
    public string Mode { get; init; } = "";
    public double Seconds { get; init; }
    [JsonPropertyName("minCores")]
    public double MinCores { get; init; }
}
