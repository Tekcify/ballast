using System.Text.RegularExpressions;

namespace Ballast.Core;

public sealed record InstalledApp(
    string Id,
    string Name,
    string Version,
    string Publisher,
    string? InstallLocation,
    ulong Bytes,
    DateTime? Installed,
    string? UninstallCommand,
    string? DisplayIcon,
    string? LockedReason,
    string? Caution);

public static partial class AppEntries
{
    private static readonly string[] VendorManaged =
    [
        "crowdstrike", "sentinelone", "jamf", "eset", "paloalto", "palo alto", "globalprotect", "cisco",
        "kandji", "mosyle", "addigy", "sophos", "carbon black", "forcepoint",
    ];

    private static readonly string[] SharedRuntimes =
    [
        "redistributable", "runtime", ".net", "webview2", "windows sdk", "directx", "vulkan", "visual c++",
    ];

    /// Reads one Uninstall registry key. Returns null for entries that are not apps a person installed.
    public static InstalledApp? FromRegistry(string keyName, IReadOnlyDictionary<string, object?> values)
    {
        string Text(string name) => values.TryGetValue(name, out var v) ? v?.ToString()?.Trim() ?? "" : "";
        long Number(string name) => values.TryGetValue(name, out var v) && v is not null
            && long.TryParse(v.ToString(), out var n) ? n : 0;

        var name = Text("DisplayName");
        if (name.Length == 0) return null;
        if (Number("SystemComponent") == 1) return null;
        if (Text("ParentKeyName").Length > 0 || Text("ParentDisplayName").Length > 0) return null;
        var release = Text("ReleaseType");
        if (release.Equals("Update", StringComparison.OrdinalIgnoreCase)
            || release.Equals("Hotfix", StringComparison.OrdinalIgnoreCase)
            || release.Equals("Security Update", StringComparison.OrdinalIgnoreCase)) return null;
        if (KbName().IsMatch(name)) return null;

        var publisher = Text("Publisher");
        var command = FirstNonEmpty(Text("QuietUninstallString"), Text("UninstallString"));
        var user = FirstNonEmpty(Text("UninstallString"), Text("QuietUninstallString"));
        var chosen = user.Length > 0 ? user : command;

        string? locked = null;
        var haystack = (name + " " + publisher).ToLowerInvariant();
        if (VendorManaged.Any(haystack.Contains)) locked = "Use the vendor's own uninstaller";
        else if (chosen.Length == 0 || Number("NoRemove") == 1) locked = "No uninstaller is registered";
        else if (!UninstallCommand.IsSafe(chosen)) locked = "Its uninstall command looks unsafe";

        var caution = locked is null && SharedRuntimes.Any(haystack.Contains)
            ? "Other apps may depend on this"
            : null;

        DateTime? installed = null;
        var date = Text("InstallDate");
        if (date.Length == 8 && DateTime.TryParseExact(date, "yyyyMMdd", null, System.Globalization.DateTimeStyles.None, out var d))
            installed = d;

        var location = Text("InstallLocation").Trim('"');
        return new InstalledApp(
            keyName, name, Text("DisplayVersion"), publisher,
            location.Length > 0 ? location : null,
            (ulong)Math.Max(Number("EstimatedSize"), 0) * 1024,
            installed, chosen.Length > 0 ? chosen : null,
            Text("DisplayIcon").Length > 0 ? Text("DisplayIcon") : null,
            locked, caution);
    }

    private static string FirstNonEmpty(params string[] values) => values.FirstOrDefault(v => v.Length > 0) ?? "";

    [GeneratedRegex(@"^(KB\d{6,}|Update for |Security Update for |Hotfix for )", RegexOptions.IgnoreCase)]
    private static partial Regex KbName();
}

public static class UninstallCommand
{
    /// The command comes from the registry and is handed to cmd.exe, so refuse anything
    /// that chains another command or redirects output outside quotes.
    public static bool IsSafe(string command)
    {
        if (string.IsNullOrWhiteSpace(command) || command.Length > 2048) return false;
        if (command.Any(char.IsControl)) return false;
        var quoted = false;
        foreach (var c in command)
        {
            if (c == '"') quoted = !quoted;
            else if (!quoted && "&|<>^%".Contains(c)) return false;
        }
        return !quoted;
    }
}

public static class AppList
{
    public enum Sort
    {
        Size,
        Recent,
        Name,
    }

    public static IReadOnlyList<InstalledApp> Visible(IEnumerable<InstalledApp> apps, string query, Sort sort)
    {
        var list = apps.Where(a => string.IsNullOrWhiteSpace(query)
            || a.Name.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase)
            || a.Publisher.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase));
        return (sort switch
        {
            Sort.Recent => list.OrderByDescending(a => a.Installed ?? DateTime.MinValue),
            Sort.Name => list.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => list.OrderByDescending(a => a.Bytes),
        }).ToList();
    }

    /// The same program is often registered under both the 64 and 32 bit keys.
    public static IReadOnlyList<InstalledApp> Dedupe(IEnumerable<InstalledApp> apps) =>
        apps.GroupBy(a => (a.Name.ToLowerInvariant(), a.Version))
            .Select(g => g.OrderByDescending(a => a.Bytes).First())
            .ToList();
}
