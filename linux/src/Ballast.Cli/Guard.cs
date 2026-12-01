namespace Ballast.Cli;

public sealed class Guard
{
    private static readonly HashSet<string> ProtectedTop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Documents", "Desktop", "Pictures", "Videos", "Music", "Public", "Templates", "Dropbox", "OneDrive",
        ".ssh", ".gnupg", ".aws", ".config", ".kube", ".docker", ".local", "snap", ".var",
        ".codex", ".claude", ".cursor", ".agents", ".openai",
    };

    private static readonly HashSet<string> Forbidden = new(StringComparer.Ordinal)
    {
        ".git", ".ssh", ".gnupg", ".aws", ".kube", ".codex", ".claude", ".cursor", ".agents", ".openai",
    };

    private readonly string _home;
    private readonly Func<string, bool> _isLink;
    private readonly IReadOnlyList<string> _mounts;

    public Guard(string home, Func<string, bool> isLink, IReadOnlyList<string> mounts)
    {
        _home = home.Length > 1 ? home.TrimEnd('/') : home;
        _isLink = isLink;
        _mounts = mounts;
    }

    public static bool IsInside(string path, string root) =>
        path.Length > root.Length + 1 && path.StartsWith(root.EndsWith('/') ? root : root + "/", StringComparison.Ordinal);

    public string? Rejection(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "empty path";
        if (!path.StartsWith('/')) return "not an absolute path";
        var parts = path.Split('/')[1..];
        if (parts.Any(p => p is "" or "." or "..")) return "not a plain path";
        if (_home.Length <= 1) return "no usable home folder";
        if (path == _home) return "the home folder itself";
        if (!IsInside(path, _home)) return "outside the home folder";

        var relative = path[(_home.Length + 1)..];
        var known = Targets.Known.Any(t => t.Risk != Core.Risk.ReportOnly && t.Relative == relative);
        var names = relative.Split('/');
        if (!known)
        {
            if (names.Length < 2) return "too close to the top of the home folder";
            if (ProtectedTop.Contains(names[0])) return $"inside {names[0]}, which Ballast never deletes from";
            var match = Targets.Searches.Append(Targets.Dependencies)
                .Any(s => relative.EndsWith("/" + s.Name, StringComparison.Ordinal));
            if (!match) return "not a path Ballast knows how to clean";
            if (names.FirstOrDefault(Forbidden.Contains) is { } forbidden)
                return $"inside {forbidden}, which Ballast never deletes from";
        }

        if (_mounts.Any(m => m == path || IsInside(m, path) || (IsInside(m, _home) && IsInside(path, m))))
            return "crosses a mounted drive";

        for (var cursor = path; IsInside(cursor, _home); cursor = cursor[..cursor.LastIndexOf('/')])
        {
            if (_isLink(cursor)) return "passes through a link";
        }
        return null;
    }

    public static IReadOnlyList<string> ParseMounts(string mountInfo) =>
        mountInfo.Split('\n')
            .Select(line => line.Split(' '))
            .Where(fields => fields.Length > 4)
            .Select(fields => fields[4].Replace(@"\040", " ").Replace(@"\011", "\t").Replace(@"\134", @"\"))
            .ToList();

    public static bool IsLink(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }
}
