using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ballast.Core;

/// <summary>
/// The shared naming sheet, <c>shared/naming/process-names.json</c>, as bundled
/// into this library. The Mac app carries a checked copy of the same file.
/// </summary>
public sealed class NamingSpec
{
    public List<string> Runtimes { get; init; } = [];
    public List<string> Launchers { get; init; } = [];
    public List<string> PackageRunners { get; init; } = [];
    public List<string> PackageCommands { get; init; } = [];
    public List<string> ScriptCommands { get; init; } = [];
    public List<string> SubcommandRuntimes { get; init; } = [];
    public List<string> SubcommandSkips { get; init; } = [];
    public Dictionary<string, string> Aliases { get; init; } = [];
    public List<string> ModuleFlags { get; init; } = [];
    public List<string> JarFlags { get; init; } = [];
    public List<string> ValueFlags { get; init; } = [];
    public List<string> ScriptExtensions { get; init; } = [];
    public List<string> GenericFiles { get; init; } = [];
    public List<string> GenericFolders { get; init; } = [];
    public List<NamingRule> Rules { get; init; } = [];

    internal const string ResourceName = "Ballast.Core.process-names.json";

    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    private static readonly Lazy<NamingSpec> Bundled = new(() =>
    {
        using var stream = typeof(NamingSpec).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidDataException($"{ResourceName} is not bundled");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    });

    public static NamingSpec Default => Bundled.Value;

    public static NamingSpec Parse(string json)
    {
        var spec = JsonSerializer.Deserialize<NamingSpec>(json, Options)
            ?? throw new InvalidDataException("naming sheet is empty");
        foreach (var rule in spec.Rules)
        {
            if (string.IsNullOrWhiteSpace(rule.Name)) throw new InvalidDataException("a naming rule has no name");
            if (rule.Executables.Count + rule.Contains.Count + rule.Names.Count == 0)
                throw new InvalidDataException($"{rule.Name}: the rule matches nothing");
        }
        return spec;
    }
}

public sealed class NamingRule
{
    public string Name { get; init; } = "";
    public List<string> Executables { get; init; } = [];
    [JsonPropertyName("contains")]
    public List<string> Contains { get; init; } = [];
    public List<string> Names { get; init; } = [];
}

/// <summary>
/// Names a process by what it runs: <c>node</c> running
/// <c>npm exec chrome-devtools-mcp@latest</c> becomes <c>chrome-devtools-mcp</c>.
/// Returns null when there is nothing better than the executable's own name.
/// The command line is read here and never kept: only the name leaves.
/// A Swift copy of this algorithm lives in the Mac app; both are checked
/// against <c>shared/naming/samples.json</c>.
/// </summary>
public static class ProcessNamer
{
    private static readonly char[] Separators = ['/', '\\'];

    /// <summary>
    /// True when the command line could change the name, so platforms only
    /// read command lines for runtimes, launchers and named tools.
    /// </summary>
    public static bool WantsArguments(string? executable, NamingSpec? spec = null)
    {
        spec ??= NamingSpec.Default;
        var leaf = Lookup(Leaf(executable ?? ""), spec);
        return spec.Runtimes.Contains(leaf) || spec.Launchers.Contains(leaf);
    }

    public static string? Name(string? executable, IReadOnlyList<string> argv, NamingSpec? spec = null)
    {
        spec ??= NamingSpec.Default;
        var tokens = Tokens(argv);
        var exeLeaf = Lookup(Leaf(executable ?? (tokens.Count > 0 ? tokens[0] : "")), spec);

        foreach (var rule in spec.Rules)
        {
            if (rule.Executables.Contains(exeLeaf)) return rule.Name;
        }
        if (!spec.Runtimes.Contains(exeLeaf) && !spec.Launchers.Contains(exeLeaf)) return null;
        if (tokens.Count == 0) return null;

        if (Derive(tokens, spec) is not { } derived) return null;
        var evidence = derived.Evidence.Replace('\\', '/');
        foreach (var rule in spec.Rules)
        {
            if (rule.Contains.Any(c => evidence.Contains(c, StringComparison.OrdinalIgnoreCase))) return rule.Name;
            if (rule.Names.Concat(rule.Executables).Any(n => n.Equals(derived.Name, StringComparison.OrdinalIgnoreCase))) return rule.Name;
        }
        return Plausible(derived.Name) ? derived.Name : null;
    }

    /// <summary>
    /// A name made from a command line must look like a name, not a token
    /// or a key someone passed as an argument.
    /// </summary>
    public static bool Plausible(string name)
    {
        if (name.Length is 0 or > 60 || name.Contains('=')) return false;
        if (name.Any(char.IsControl)) return false;
        var digits = name.Count(char.IsAsciiDigit);
        return !(name.Length >= 20 && digits >= 6 && name.IndexOfAny(Separators) < 0);
    }

    /// <summary>Splits a Windows command line the way CommandLineToArgvW does.</summary>
    public static IReadOnlyList<string> SplitWindows(string commandLine)
    {
        var args = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        var started = false;
        for (var i = 0; i < commandLine.Length; i++)
        {
            var c = commandLine[i];
            if (c == '\\')
            {
                var run = 0;
                while (i < commandLine.Length && commandLine[i] == '\\')
                {
                    run++;
                    i++;
                }
                if (i < commandLine.Length && commandLine[i] == '"')
                {
                    current.Append('\\', run / 2);
                    if (run % 2 == 1) current.Append('"');
                    else quoted = !quoted;
                }
                else
                {
                    current.Append('\\', run);
                    i--;
                }
                started = true;
            }
            else if (c == '"')
            {
                quoted = !quoted;
                started = true;
            }
            else if (char.IsWhiteSpace(c) && !quoted)
            {
                if (started) args.Add(current.ToString());
                current.Clear();
                started = false;
            }
            else
            {
                current.Append(c);
                started = true;
            }
        }
        if (started) args.Add(current.ToString());
        return args;
    }

    private readonly record struct Derived(string Name, string Evidence);

    /// <summary>
    /// A program that set its own title (<c>npm exec …</c>, <c>next-server (v16)</c>)
    /// leaves the whole title in the first argument, so it is split on spaces.
    /// </summary>
    private static List<string> Tokens(IReadOnlyList<string> argv)
    {
        var tokens = argv.Where(a => a.Length > 0).ToList();
        if (tokens.Count > 0 && tokens[0].Contains(' ') && !RootedPath(tokens[0]))
        {
            var title = tokens[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            tokens.RemoveAt(0);
            tokens.InsertRange(0, title);
        }
        return tokens;
    }

    private static Derived? Derive(List<string> tokens, NamingSpec spec)
    {
        var first = Lookup(Leaf(tokens[0]), spec);
        if (spec.Launchers.Contains(first)) return FromLauncher(first, tokens, 1, spec);
        if (spec.Runtimes.Contains(first)) return FromRuntime(first, tokens, 1, spec);
        // The program replaced its title: that title is its name.
        var title = Leaf(tokens[0]);
        return title.Length > 0 ? new Derived(title, string.Join(' ', tokens)) : null;
    }

    private static Derived? FromRuntime(string runtime, List<string> tokens, int i, NamingSpec spec)
    {
        while (i < tokens.Count)
        {
            var token = tokens[i];
            if (token == "--")
            {
                i++;
                continue;
            }
            if (spec.ModuleFlags.Contains(token))
            {
                return i + 1 < tokens.Count ? new Derived(tokens[i + 1], tokens[i + 1]) : null;
            }
            if (spec.JarFlags.Contains(token))
            {
                return i + 1 < tokens.Count ? new Derived(FromPath(tokens[i + 1], spec), tokens[i + 1]) : null;
            }
            if (token.StartsWith('-'))
            {
                i += spec.ValueFlags.Contains(token) ? 2 : 1;
                continue;
            }
            if (spec.SubcommandRuntimes.Contains(runtime) && !LooksLikeFile(token, spec))
            {
                if (spec.SubcommandSkips.Contains(token))
                {
                    i++;
                    continue;
                }
                return new Derived($"{runtime} {token}", token);
            }
            if (runtime.StartsWith("java", StringComparison.Ordinal) && token.IndexOfAny(Separators) < 0)
            {
                // A main class such as org.gradle.launcher.daemon.bootstrap.GradleDaemon.
                return new Derived(token[(token.LastIndexOf('.') + 1)..], token);
            }
            return FromScript(token, tokens, i, spec);
        }
        return null;
    }

    private static Derived? FromScript(string script, List<string> tokens, int i, NamingSpec spec)
    {
        var leaf = Lookup(Leaf(script), spec);
        var package = PackageOf(script, spec);
        if (spec.Launchers.Contains(leaf)) return FromLauncher(leaf, tokens, i + 1, spec);
        if (package is not null && spec.Launchers.Contains(package)) return FromLauncher(package, tokens, i + 1, spec);
        return new Derived(package ?? FromPath(script, spec), script);
    }

    private static Derived? FromLauncher(string launcher, List<string> tokens, int i, NamingSpec spec)
    {
        var packageNext = spec.PackageRunners.Contains(launcher);
        while (i < tokens.Count)
        {
            var token = tokens[i];
            if (token == "--")
            {
                i++;
                continue;
            }
            if (token.StartsWith("--package=", StringComparison.Ordinal))
            {
                var package = WithoutVersion(token["--package=".Length..]);
                return new Derived(package, package);
            }
            if (token.StartsWith('-'))
            {
                i += spec.ValueFlags.Contains(token) ? 2 : 1;
                continue;
            }
            if (packageNext) return new Derived(WithoutVersion(token), token);
            if (spec.PackageCommands.Contains(token))
            {
                packageNext = true;
                i++;
                continue;
            }
            if (spec.ScriptCommands.Contains(token))
            {
                var j = i + 1;
                while (j < tokens.Count && tokens[j].StartsWith('-')) j++;
                if (j >= tokens.Count) return null;
                return LooksLikeFile(tokens[j], spec)
                    ? FromScript(tokens[j], tokens, j, spec)
                    : new Derived($"{launcher} {token} {tokens[j]}", tokens[j]);
            }
            if (LooksLikeFile(token, spec)) return FromScript(token, tokens, i, spec);
            return new Derived($"{launcher} {token}", token);
        }
        return null;
    }

    /// <summary>The package a script belongs to, from its last node_modules folder.</summary>
    private static string? PackageOf(string path, NamingSpec spec)
    {
        var parts = path.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        var index = Array.LastIndexOf(parts, "node_modules");
        if (index < 0 || index + 1 >= parts.Length) return null;
        var next = parts[index + 1];
        if (next == ".bin") return index + 2 < parts.Length ? WithoutExtension(parts[index + 2], spec) : null;
        if (next.StartsWith('@')) return index + 2 < parts.Length ? $"{next}/{parts[index + 2]}" : null;
        return next;
    }

    /// <summary>
    /// The script's own name, or for a generic one such as dist/server.js the
    /// nearest folder that says what it is.
    /// </summary>
    private static string FromPath(string path, NamingSpec spec)
    {
        var parts = path.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return path;
        var leaf = WithoutExtension(parts[^1], spec);
        if (!spec.GenericFiles.Contains(leaf.ToLowerInvariant())) return leaf;
        for (var index = parts.Length - 2; index >= 0; index--)
        {
            var folder = parts[index];
            if (!spec.GenericFolders.Contains(folder.ToLowerInvariant()) && !folder.EndsWith(':')) return folder;
        }
        return leaf;
    }

    private static string WithoutExtension(string file, NamingSpec spec)
    {
        var dot = file.LastIndexOf('.');
        if (dot <= 0) return file;
        return spec.ScriptExtensions.Contains(file[(dot + 1)..].ToLowerInvariant()) ? file[..dot] : file;
    }

    /// <summary>chrome-devtools-mcp@latest → chrome-devtools-mcp; @scope/pkg@1 → @scope/pkg.</summary>
    private static string WithoutVersion(string package)
    {
        var at = package.LastIndexOf('@');
        return at > 0 ? package[..at] : package;
    }

    private static bool LooksLikeFile(string token, NamingSpec spec) =>
        token.IndexOfAny(Separators) >= 0 || WithoutExtension(token, spec) != token;

    private static bool RootedPath(string token) =>
        token.StartsWith('/') || token.StartsWith('~') || token.StartsWith('.')
        || (token.Length > 2 && char.IsAsciiLetter(token[0]) && token[1] == ':' && token[2] is '\\' or '/');

    private static string Leaf(string path)
    {
        var trimmed = path.TrimEnd(Separators);
        return trimmed[(trimmed.LastIndexOfAny(Separators) + 1)..];
    }

    /// <summary>
    /// The form used for lookups only: lower case, no .exe or script extension,
    /// no version suffix, so python3.12, node.exe and yarn-4.5.0.cjs all match.
    /// </summary>
    private static string Lookup(string leaf, NamingSpec spec)
    {
        var name = WithoutExtension(leaf, spec).ToLowerInvariant();
        var end = name.Length;
        while (end > 0 && (char.IsAsciiDigit(name[end - 1]) || name[end - 1] is '.' or '-' or '_')) end--;
        if (end > 0) name = name[..end];
        return spec.Aliases.TryGetValue(name, out var alias) ? alias : name;
    }
}
