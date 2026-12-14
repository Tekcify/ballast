namespace Ballast.Core;

public sealed class DeletionGuard
{
    private static readonly StringComparer Ci = StringComparer.OrdinalIgnoreCase;

    private static readonly HashSet<string> ProtectedTop = new(Ci)
    {
        "Documents", "Desktop", "Pictures", "Videos", "Music", "Favorites", "Contacts", "Links",
        "Saved Games", "Searches", "OneDrive", "AppData", "Dropbox",
        ".ssh", ".gnupg", ".aws", ".config", ".kube", ".docker",
        ".codex", ".claude", ".cursor", ".agents", ".openai",
    };

    private static readonly HashSet<string> ForbiddenComponents = new(Ci)
    {
        ".git", ".ssh", ".gnupg", ".aws", ".kube",
        ".codex", ".claude", ".cursor", ".agents", ".openai",
    };

    private enum Kind
    {
        Exact,
        Children,
        Nested,
        Suffix,
        /// <summary>Children whose name ends in the suffix and in none of the excluded suffixes.</summary>
        NamedChildren,
        /// <summary>Children named like a product version, such as IntelliJIdea2024.3.</summary>
        VersionChildren,
    }

    private sealed record Rule(string Base, Kind Kind, int Depth = 0, string? Leaf = null, string Suffix = "", CleanupTarget? Search = null)
    {
        public IReadOnlyList<string> Steps { get; init; } = [];
        public IReadOnlySet<string> ExcludedNames { get; init; } = new HashSet<string>();
        public IReadOnlyList<string> ExcludedSuffixes { get; init; } = [];

        public bool IsExplicit => Kind != Kind.Suffix;

        public bool Matches(string path)
        {
            switch (Kind)
            {
                // One folder or file: that path, nothing inside or beside it.
                case Kind.Exact:
                    return WinPath.SameAs(path, Base);
                case Kind.Children:
                    return WinPath.IsInside(path, Base) && WinPath.SameAs(WinPath.Parent(path), Base);
                case Kind.Nested:
                    if (!WinPath.IsInside(path, Base)) return false;
                    var parts = WinPath.RelativeComponents(path, Base);
                    if (parts.Length != Depth) return false;
                    if (Steps.Count > 0 && (Steps.Count != Depth || parts.Where((part, i) => !CleanupTarget.StepMatches(part, Steps[i])).Any()))
                        return false;
                    if (ExcludedNames.Contains(parts[^1])) return false;
                    return Leaf is null || parts[^1].Equals(Leaf, StringComparison.OrdinalIgnoreCase);
                case Kind.NamedChildren:
                    return WinPath.IsInside(path, Base) && WinPath.SameAs(WinPath.Parent(path), Base)
                        && CleanupTarget.NameMatches(WinPath.Leaf(path), Suffix, ExcludedSuffixes);
                // Any version folder; the scanner offers only the older ones.
                case Kind.VersionChildren:
                    return WinPath.IsInside(path, Base) && WinPath.SameAs(WinPath.Parent(path), Base)
                        && CleanupTarget.ParseVersionFolder(WinPath.Leaf(path)) is not null;
                // A search's match by name, never inside a folder the search leaves out.
                default:
                    return WinPath.IsInside(path, Base) && path.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase)
                        && Search?.Excludes(path) != true;
            }
        }
    }

    private readonly string _home;
    private readonly List<Rule> _rules = [];
    private readonly Func<string, bool> _isLink;

    public DeletionGuard(string home, IEnumerable<CleanupTarget> targets, Func<string, bool> isLink)
    {
        _home = WinPath.Normalize(home);
        _isLink = isLink;

        foreach (var target in targets.Where(t => t.Risk.IsSelectable()))
        {
            var basePath = WinPath.Normalize(target.Path);
            switch (target.Shape)
            {
                case ShapeKind.Directory:
                case ShapeKind.File:
                    _rules.Add(new Rule(basePath, Kind.Exact));
                    break;
                // Emptied entry by entry, and each entry is checked here, so the
                // folder's direct children are allowed as well as the folder.
                case ShapeKind.Contents:
                    _rules.Add(new Rule(basePath, Kind.Exact));
                    _rules.Add(new Rule(basePath, Kind.Children));
                    break;
                case ShapeKind.Children:
                    _rules.Add(new Rule(basePath, Kind.Children));
                    break;
                case ShapeKind.Nested:
                    _rules.Add(new Rule(basePath, Kind.Nested, target.NestedDepth, target.NestedLeaf)
                    {
                        Steps = target.NestedSteps,
                        ExcludedNames = target.ExcludedChildren,
                    });
                    break;
                case ShapeKind.NamedChildren:
                    _rules.Add(new Rule(basePath, Kind.NamedChildren, Suffix: target.NameSuffix)
                    {
                        ExcludedSuffixes = target.ExcludedSuffixes,
                    });
                    break;
                case ShapeKind.OlderVersions:
                    _rules.Add(new Rule(basePath, Kind.VersionChildren));
                    break;
                case ShapeKind.Search:
                    foreach (var name in target.SearchNames)
                    {
                        _rules.Add(new Rule(basePath, Kind.Suffix, Suffix: "\\" + WinPath.Normalize(name).Trim('\\'), Search: target));
                    }
                    break;
                case ShapeKind.Inventory when target.Inventory == InventoryKind.AndroidVirtualDevices:
                    _rules.Add(new Rule(basePath, Kind.Children));
                    break;
                case ShapeKind.Inventory when target.Inventory == InventoryKind.AndroidSystemImages:
                    _rules.Add(new Rule(basePath, Kind.Nested, 3));
                    break;
            }
        }
    }

    public string? Rejection(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return "empty path";
        if (rawPath.StartsWith(@"\\", StringComparison.Ordinal) || rawPath.StartsWith("//", StringComparison.Ordinal))
            return "network or device paths are never cleaned";
        if (!WinPath.IsDriveRooted(rawPath)) return "not an absolute path";

        var path = WinPath.Normalize(rawPath);
        var parts = WinPath.Components(path);
        if (parts.Any(p => p is "." or "..")) return "contains a parent reference";
        if (parts.Skip(1).Any(p => p.Contains(':'))) return "contains a stream or drive marker";
        if (parts.Any(p => p.EndsWith('.') || p.EndsWith(' '))) return "has a name Windows would rewrite";

        if (WinPath.SameAs(path, _home)) return "the home folder itself";
        if (!WinPath.IsInside(path, _home)) return "outside the home folder";

        var relative = WinPath.RelativeComponents(path, _home);
        if (relative.Length < 2) return "too close to the top of the home folder";

        var matching = _rules.Where(r => r.Matches(path)).ToList();
        var explicitRule = matching.FirstOrDefault(r => r.IsExplicit);

        var first = relative[0];
        var protectedTop = ProtectedTop.Contains(first) || first.StartsWith("OneDrive", StringComparison.OrdinalIgnoreCase);
        if (protectedTop)
        {
            var allowed = first.Equals("AppData", StringComparison.OrdinalIgnoreCase) ? matching.Count > 0 : explicitRule is not null;
            if (!allowed) return $"inside {first}, which Ballast never deletes from";
        }

        var checkedParts = explicitRule is not null && WinPath.IsInside(path, explicitRule.Base)
            ? WinPath.RelativeComponents(path, explicitRule.Base)
            : relative;
        var forbidden = checkedParts.FirstOrDefault(ForbiddenComponents.Contains);
        if (forbidden is not null) return $"inside {forbidden}, which Ballast never deletes from";

        if (matching.Count == 0) return "not a path Ballast knows how to clean";

        var cursor = path;
        while (WinPath.IsInside(cursor, _home))
        {
            if (_isLink(cursor)) return "passes through a link or junction";
            cursor = WinPath.Parent(cursor);
        }
        return null;
    }

    public (Risk Risk, string Reason) Offer(Risk risk, string reason, string path)
    {
        if (!risk.IsSelectable() || Rejection(path) is not { } refusal) return (risk, reason);
        return (Risk.ReportOnly, KeptReason(refusal));
    }

    public static string KeptReason(string refusal)
    {
        var brief = refusal.Replace(", which Ballast never deletes from", "");
        return $"{char.ToUpperInvariant(brief[0])}{brief[1..]}.";
    }
}
