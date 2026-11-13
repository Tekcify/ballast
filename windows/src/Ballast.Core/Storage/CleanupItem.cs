using System.Text.Json.Serialization;

namespace Ballast.Core;

public enum Risk
{
    Safe = 0,
    Review = 1,
    Caution = 2,
    ReportOnly = 3,
}

public static class RiskInfo
{
    public static string Label(this Risk risk) => risk switch
    {
        Risk.Safe => "Safe",
        Risk.Review => "Rebuilds",
        Risk.Caution => "Careful",
        _ => "Kept",
    };

    public static bool IsSelectable(this Risk risk) => risk != Risk.ReportOnly;
    public static bool DefaultsOn(this Risk risk) => risk == Risk.Safe;
    public static bool UsesRecycleBin(this Risk risk) => risk is Risk.Review or Risk.Caution;
}

public enum StorageGroup
{
    Caches,
    Builds,
    Dependencies,
    Devices,
    Ai,
    Apps,
    Files,
}

public static class StorageGroups
{
    public static IReadOnlyList<StorageGroup> All { get; } = Enum.GetValues<StorageGroup>();

    public static string Title(this StorageGroup group) => group switch
    {
        StorageGroup.Caches => "Caches",
        StorageGroup.Builds => "Build output",
        StorageGroup.Dependencies => "Dependencies",
        StorageGroup.Devices => "Emulators & VMs",
        StorageGroup.Ai => "AI tools",
        StorageGroup.Apps => "App data",
        _ => "Your files",
    };
}

public enum CleanupAction
{
    RemovePath,
    AndroidVirtualDevice,
}

public sealed record CleanupItem
{
    public static readonly TimeSpan BusyWindow = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan DormantAfter = TimeSpan.FromDays(30);
    public const string RecycleBinPath = "::RecycleBin";

    public required string Path { get; init; }
    public required string Title { get; init; }
    public required string Category { get; init; }
    public Risk Risk { get; init; }
    public required string Reason { get; init; }
    public ulong SizeBytes { get; init; }
    public string? HeldBy { get; init; }
    public DateTime? LastTouched { get; init; }
    public string? ProjectRoot { get; init; }
    public TimeSpan? MinimumAge { get; init; }
    public StorageGroup Group { get; init; } = StorageGroup.Caches;
    public CleanupAction Action { get; init; } = CleanupAction.RemovePath;
    public string? Companion { get; init; }
    public string? Note { get; init; }
    public bool? ProjectActive { get; init; }
    public double? DormantAfterDays { get; init; }
    public IReadOnlyList<string> HoldPatterns { get; init; } = [];
    public bool IsFile { get; init; }

    [JsonIgnore] public string Id => Path;
    [JsonIgnore] public bool IsProtected => HeldBy is not null;
    [JsonIgnore] public bool IsSelectable => Risk.IsSelectable() && !IsProtected && SizeBytes > 0;
    [JsonIgnore] public bool IsRecycleBin => Path == RecycleBinPath;

    [JsonIgnore] public bool UsesRecycleBin => Risk.UsesRecycleBin() && !IsRecycleBin;

    [JsonIgnore] public bool IsPermanent => !UsesRecycleBin;

    [JsonIgnore]
    public string Outcome
    {
        get
        {
            if (IsRecycleBin) return "Emptied for good";
            return UsesRecycleBin ? "Moved to the Recycle Bin" : "Deleted right away";
        }
    }

    public TimeSpan? Idle(DateTime now) => LastTouched is { } touched ? now - touched : null;

    public bool IsBusy(DateTime now) => (Idle(now) ?? TimeSpan.MaxValue) < BusyWindow;

    public bool IsDormant(DateTime now)
    {
        if (ProjectActive is { } active) return !active;
        var window = DormantAfterDays is { } days ? TimeSpan.FromDays(days) : DormantAfter;
        return (Idle(now) ?? TimeSpan.Zero) >= window;
    }

    public bool IsDefaultPick(DateTime now) => IsSelectable && Risk.DefaultsOn() && !IsBusy(now) && ProjectActive != true;

    public bool IsSmartPick(DateTime now)
    {
        if (!IsSelectable || IsBusy(now)) return false;
        return Risk switch
        {
            Risk.Safe => ProjectActive != true,
            Risk.Review => IsDormant(now),
            _ => false,
        };
    }
}

public readonly record struct ScanProgress(string Stage, int Completed, int Total);

public enum StorageSort
{
    Size,
    Name,
    Oldest,
}

public static class StorageOrdering
{
    public static string Label(this StorageSort sort) => sort switch
    {
        StorageSort.Name => "Name",
        StorageSort.Oldest => "Oldest",
        _ => "Size",
    };

    public static IReadOnlyList<CleanupItem> Sorted(IEnumerable<CleanupItem> items, StorageSort sort) => sort switch
    {
        StorageSort.Name => items.OrderBy(i => i.Title, NaturalComparer.Instance).ToList(),
        StorageSort.Oldest => items.OrderBy(i => i.LastTouched ?? DateTime.MaxValue).ToList(),
        _ => items.OrderByDescending(i => i.SizeBytes).ToList(),
    };

    public static IReadOnlyList<(StorageGroup Group, IReadOnlyList<CleanupItem> Items)> Sections(IReadOnlyList<CleanupItem> ordered) =>
        StorageGroups.All
            .Select(g => (Group: g, Items: (IReadOnlyList<CleanupItem>)ordered.Where(i => i.Group == g).ToList()))
            .Where(s => s.Items.Count > 0)
            .OrderByDescending(s => s.Items.Aggregate(0UL, (sum, i) => sum + i.SizeBytes))
            .ToList();

    public static IReadOnlyList<CleanupItem> Filter(IEnumerable<CleanupItem> items, string? query)
    {
        var needle = query?.Trim() ?? "";
        if (needle.Length == 0) return items.ToList();
        return items.Where(i =>
            i.Title.Contains(needle, StringComparison.OrdinalIgnoreCase)
            || i.Category.Contains(needle, StringComparison.OrdinalIgnoreCase)
            || i.Path.Contains(needle, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public static string Breakdown(IEnumerable<CleanupItem> items)
    {
        var list = items.ToList();
        var recycled = list.Where(i => i.UsesRecycleBin).Aggregate(0UL, (s, i) => s + i.SizeBytes);
        var gone = list.Where(i => !i.UsesRecycleBin).Aggregate(0UL, (s, i) => s + i.SizeBytes);
        var parts = new List<string>();
        if (gone > 0) parts.Add($"{Fmt.Bytes(gone)} deleted for good");
        if (recycled > 0) parts.Add($"{Fmt.Bytes(recycled)} to the Recycle Bin");
        return string.Join(", ", parts);
    }

    private sealed class NaturalComparer : IComparer<string>
    {
        public static readonly NaturalComparer Instance = new();

        public int Compare(string? x, string? y) =>
            string.Compare(x, y, System.Globalization.CultureInfo.CurrentCulture,
                System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.NumericOrdering);
    }
}
