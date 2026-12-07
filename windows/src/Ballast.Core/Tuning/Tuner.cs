using System.Globalization;

namespace Ballast.Core;

/// <summary>One tuned setting, with the reason shown beside it.</summary>
/// <param name="Value">Flags are 1 for on and 0 for off.</param>
/// <param name="Why">Plain words for the info button, such as "35% of your usable 12.4 GB".</param>
public sealed record TunedValue(string Key, double Value, string Unit, string Why, string Label = "", bool IsFlag = false)
{
    public bool IsOn => Value != 0;

    /// <summary>The value as shown beside its label, such as "4.3 GB" or "yes".</summary>
    public string Display
    {
        get
        {
            if (IsFlag) return IsOn ? "yes" : "no";
            var number = Value.ToString("0.#", CultureInfo.InvariantCulture);
            if (Unit.Length == 0) return number;
            return Unit.StartsWith('%') ? number + Unit : $"{number} {Unit}";
        }
    }
}

/// <summary>
/// Works out every setting for one machine and mode from the shared rule sheet.
/// Pure arithmetic: the same profile and mode always give the same values, on
/// every platform, which is what <c>shared/tuning/machines.json</c> checks.
/// </summary>
public static class Tuner
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static IReadOnlyDictionary<string, TunedValue> Derive(MachineProfile machine, TuningMode mode, TuningSpec? spec = null)
    {
        spec ??= TuningSpec.Default;
        var key = TuningSpec.ModeKey(mode);
        var values = new Dictionary<string, TunedValue>();
        foreach (var (name, rule) in spec.Settings)
        {
            var value = rule.Kind switch
            {
                "share" => Share(name, rule, machine, key),
                "heavyJobs" => HeavyJobs(name, rule, machine, key),
                "scanJobs" => ScanJobs(name, rule, machine, key),
                "refresh" => Refresh(name, rule, machine, key),
                "fixed" => new TunedValue(name, rule.Value![key].GetDouble(), rule.Unit, ModeReason(mode)),
                _ => new TunedValue(name, rule.Value![key].GetBoolean() ? 1 : 0, rule.Unit, ModeReason(mode), IsFlag: true),
            };
            values[name] = value with { Label = rule.Label };
        }
        return values;
    }

    /// <summary>
    /// Rounds to the rule's step. The tiny nudge makes an exact midpoint round
    /// up here exactly as it does in the Swift and Python copies, where float
    /// error could otherwise land it either side.
    /// </summary>
    public static double RoundToStep(double value, double step)
    {
        var rounded = Math.Floor(value / step + 0.5 + 1e-9) * step;
        return step < 1 ? Math.Round(rounded, 6) : Math.Round(rounded);
    }

    private static TunedValue Share(string name, TuningRule rule, MachineProfile machine, string mode)
    {
        var (basis, label) = rule.Basis switch
        {
            "usableGB" => (machine.UsableGB, $"your usable {Number(machine.UsableGB)} GB"),
            "usableMB" => (machine.UsableGB * 1024, $"your usable {Number(machine.UsableGB)} GB"),
            "ramGB" => (machine.RamGB, $"your {Number(machine.RamGB)} GB of memory"),
            "diskGB" => (machine.DiskGB, $"your {Number(machine.DiskGB)} GB disk"),
            _ => (machine.EffectiveCores, $"your {Number(machine.EffectiveCores)} effective cores"),
        };
        var factor = rule.Factor![mode];
        var raw = basis * factor;
        var value = RoundToStep(Math.Clamp(raw, rule.Min, rule.Max), rule.Step!.Value);

        var why = factor < 1
            ? $"{Number(factor * 100)}% of {label}"
            : rule.Basis == "effectiveCores"
                ? $"{Number(factor)} × {label}"
                : $"{Number(factor)} {rule.Unit} for each GB of {label}";
        return new TunedValue(name, value, rule.Unit, why + Clamped(raw, rule));
    }

    private static TunedValue HeavyJobs(string name, TuningRule rule, MachineProfile machine, string mode)
    {
        var byMemory = Math.Floor(machine.UsableGB / rule.GbPerJob);
        var byCores = Math.Floor(machine.EffectiveCores / rule.CoresPerJob);
        var raw = Math.Min(byMemory, byCores) + rule.Add![mode];
        var why = $"One per {Number(rule.GbPerJob)} GB of usable memory and {Number(rule.CoresPerJob)} cores, whichever allows fewer"
            + Adjusted(rule.Add[mode]);
        return new TunedValue(name, Math.Clamp(raw, rule.Min, rule.Max), rule.Unit, why + Clamped(raw, rule));
    }

    private static TunedValue ScanJobs(string name, TuningRule rule, MachineProfile machine, string mode)
    {
        var raw = Math.Floor(machine.EffectiveCores / rule.CoresPerJob) + rule.Add![mode];
        var why = $"One per {Number(rule.CoresPerJob)} effective cores" + Adjusted(rule.Add[mode]);
        if (machine.OnBattery)
        {
            raw += rule.BatteryAdd;
            why += ", fewer on battery";
        }
        return new TunedValue(name, Math.Clamp(raw, rule.Min, rule.Max), rule.Unit, why + Clamped(raw, rule));
    }

    private static TunedValue Refresh(string name, TuningRule rule, MachineProfile machine, string mode)
    {
        if (rule.Fast is { } fast && fast.Mode == mode && machine.EffectiveCores >= fast.MinCores)
        {
            return new TunedValue(name, fast.Seconds, rule.Unit,
                $"Faster in this mode on machines with {Number(fast.MinCores)} or more effective cores");
        }
        return new TunedValue(name, rule.Seconds![mode], rule.Unit, ModeReason(ParseMode(mode)));
    }

    private static string Adjusted(double add) => add switch
    {
        > 0 => $", plus {Number(add)} in this mode",
        < 0 => $", minus {Number(-add)} in this mode",
        _ => "",
    };

    private static string Clamped(double raw, TuningRule rule)
    {
        var unit = rule.Unit.Length > 0 ? " " + rule.Unit : "";
        if (raw < rule.Min) return $", raised to the {Number(rule.Min)}{unit} minimum";
        if (raw > rule.Max) return $", held at the {Number(rule.Max)}{unit} maximum";
        return "";
    }

    private static string ModeReason(TuningMode mode) => mode switch
    {
        TuningMode.Light => "Set by Light mode",
        TuningMode.Balanced => "Set by Balanced mode",
        _ => "Set by Max mode",
    };

    private static TuningMode ParseMode(string key) => key switch
    {
        "light" => TuningMode.Light,
        "balanced" => TuningMode.Balanced,
        _ => TuningMode.Max,
    };

    /// <summary>A number the way every tuned reason shows it: one decimal at most.</summary>
    public static string Number(double value) => value.ToString("0.#", Invariant);
}
