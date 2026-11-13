using System.Diagnostics;

namespace Ballast.Core;

public sealed class ProjectActivity
{
    public static readonly IReadOnlySet<string> QuietFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".git", ".next", "build", "Pods", ".gradle", ".cxx", "dist", "target",
        ".turbo", ".expo", "DerivedData", ".openai", ".claude", ".codex", ".cursor", ".agents",
        ".pnpm-store", ".svelte-kit", ".nuxt", ".vite", ".angular", ".parcel-cache", "bin", "obj", ".vs",
    };

    public static readonly IReadOnlySet<string> IgnoredFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "AGENTS.md", "AGENT.md", "CLAUDE.md", "CODEX.md", "CLAUDE.local.md", "desktop.ini", "Thumbs.db",
    };

    public static readonly IReadOnlySet<string> PlatformFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "ios", "android", "app", "apps", "packages",
    };

    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    private readonly string _home;
    private readonly Func<string, bool> _exists;
    private readonly Dictionary<string, string> _roots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _activity = new(StringComparer.OrdinalIgnoreCase);

    public ProjectActivity(string home, double activeDays, DateTime nowUtc, Func<string, bool>? exists = null)
    {
        _home = home;
        Since = nowUtc - TimeSpan.FromDays(activeDays);
        _exists = exists ?? (p => File.Exists(p) || Directory.Exists(p));
    }

    public DateTime Since { get; }

    public string Root(string match)
    {
        var start = WinPath.Parent(match);
        lock (_roots)
        {
            if (_roots.TryGetValue(start, out var cached)) return cached;
        }
        var found = ProjectRoot(start, _home, _exists);
        lock (_roots) _roots[start] = found;
        return found;
    }

    public static string ProjectRoot(string start, string home, Func<string, bool> exists)
    {
        var current = WinPath.Normalize(start);
        while (WinPath.IsInside(current, home))
        {
            if (exists(WinPath.Join(current, ".git"))) return current;
            current = WinPath.Parent(current);
        }

        var fallback = WinPath.Normalize(start);
        while (PlatformFolders.Contains(WinPath.Leaf(fallback)) && WinPath.IsInside(WinPath.Parent(fallback), home))
        {
            fallback = WinPath.Parent(fallback);
        }
        return fallback;
    }

    public bool IsActive(string root)
    {
        lock (_activity)
        {
            if (_activity.TryGetValue(root, out var cached)) return cached;
        }
        var active = HasRecentWork(root, Since);
        lock (_activity) _activity[root] = active;
        return active;
    }

    public static bool HasRecentWork(string root, DateTime sinceUtc, TimeSpan? budget = null)
    {
        var clock = Stopwatch.StartNew();
        var limit = budget ?? Budget;
        var pending = new Stack<string>();
        pending.Push(root);

        while (pending.Count > 0)
        {
            if (clock.Elapsed > limit) return true;
            var folder = pending.Pop();
            List<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(folder).EnumerateFileSystemInfos("*", DirectoryMeasure.Shallow).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var entry in entries)
            {
                if (entry is DirectoryInfo)
                {
                    if (!QuietFolders.Contains(entry.Name)) pending.Push(entry.FullName);
                    continue;
                }
                if (IgnoredFiles.Contains(entry.Name)) continue;
                if (entry.LastWriteTimeUtc > sinceUtc) return true;
            }
        }
        return false;
    }
}

public sealed record RunningProcess(string Executable, string? CommandLine = null);

public sealed class RunningProcesses
{
    public static readonly RunningProcesses None = new([]);

    private readonly IReadOnlyList<RunningProcess> _processes;

    public RunningProcesses(IReadOnlyList<RunningProcess> processes) => _processes = processes;

    public static bool WantsCommandLine(string imageName)
    {
        var name = Grouping.StemOf(Path.GetFileName(imageName));
        return name.StartsWith("qemu-system", StringComparison.OrdinalIgnoreCase)
            || name.Equals("emulator", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("java", StringComparison.OrdinalIgnoreCase);
    }

    public string? Holder(IReadOnlyList<string> patterns)
    {
        if (patterns.Count == 0) return null;
        foreach (var process in _processes)
        {
            var executable = Executable(process.Executable);
            foreach (var pattern in patterns)
            {
                if (executable.Contains(pattern, StringComparison.OrdinalIgnoreCase)
                    || process.CommandLine?.Contains(pattern, StringComparison.OrdinalIgnoreCase) == true)
                {
                    return AppName(process.Executable);
                }
            }
        }
        return null;
    }

    public bool IsEmulatorRunning(string avdName)
    {
        foreach (var process in _processes)
        {
            if (process.CommandLine is not { } line) continue;
            var leaf = Grouping.StemOf(WinPath.Leaf(process.Executable));
            if (!leaf.StartsWith("qemu-system", StringComparison.OrdinalIgnoreCase)
                && !leaf.Equals("emulator", StringComparison.OrdinalIgnoreCase)) continue;

            var tokens = Tokens(line);
            for (var i = 0; i < tokens.Count; i++)
            {
                if (tokens[i].Equals("@" + avdName, StringComparison.OrdinalIgnoreCase)) return true;
                if (tokens[i] == "-avd" && i + 1 < tokens.Count && tokens[i + 1].Equals(avdName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    public static string AppName(string executable) => Grouping.StemOf(WinPath.Leaf(executable));

    public static IReadOnlyList<string> AppPatterns(string supportFolder) => ["\\" + supportFolder + ".exe"];

    private static string Executable(string path) => path.Contains('\\') || path.Contains('/') ? WinPath.Normalize(path) : "\\" + path;

    private static List<string> Tokens(string line)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        foreach (var c in line)
        {
            if (c == '"')
            {
                quoted = !quoted;
                continue;
            }
            if (char.IsWhiteSpace(c) && !quoted)
            {
                if (current.Length > 0) tokens.Add(current.ToString());
                current.Clear();
                continue;
            }
            current.Append(c);
        }
        if (current.Length > 0) tokens.Add(current.ToString());
        return tokens;
    }
}
