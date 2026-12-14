using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Ballast.Core;

/// <summary>
/// Edits Claude Code's settings.json so every Bash command passes through
/// <c>ballast gate hook</c>. Pure text in, text out: the file's other settings
/// keep their order, and a gate hook already there, with or without numbers of
/// its own, is replaced by the plain one rather than doubled.
/// </summary>
public static partial class ClaudeCodeHook
{
    public const int TimeoutSeconds = 600;

    /// <summary>Claude Code's user settings, honouring CLAUDE_CONFIG_DIR as Claude Code does.</summary>
    public static string SettingsFile()
    {
        var folder = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        return Path.Combine(folder, "settings.json");
    }

    /// <summary>Whether a hook command runs <c>ballast gate hook</c>, by any path and with any flags.</summary>
    public static bool IsGateHook(string? command) => command is not null && GateHookPattern().IsMatch(command);

    /// <summary>The gate hook commands in a settings file's PreToolUse hooks.</summary>
    public static IReadOnlyList<string> GateHooks(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || Parse(text) is not { } root) return [];
        return Commands(root).Where(IsGateHook).ToList();
    }

    /// <summary>The new text, and the gate hook commands it replaced.</summary>
    public sealed record Edit(string Text, IReadOnlyList<string> Replaced);

    /// <summary>
    /// Adds the hook for <paramref name="command"/>, taking out any other gate hook.
    /// A missing or empty file becomes one holding just the hook.
    /// </summary>
    /// <exception cref="FormatException">The file isn't a JSON object, so it is left alone.</exception>
    public static Edit Install(string? text, string command)
    {
        var root = string.IsNullOrWhiteSpace(text) ? new JsonObject() : Parse(text) ?? throw new FormatException("settings.json isn't a JSON object");
        if (root["hooks"] is not JsonObject hooks)
        {
            if (root["hooks"] is not null) throw new FormatException("settings.json has a \"hooks\" that isn't an object");
            hooks = new JsonObject();
            root["hooks"] = hooks;
        }
        if (hooks["PreToolUse"] is not JsonArray pre)
        {
            if (hooks["PreToolUse"] is not null) throw new FormatException("settings.json has a \"PreToolUse\" that isn't a list");
            pre = [];
            hooks["PreToolUse"] = pre;
        }

        var replaced = new List<string>();
        var at = -1;
        for (var index = pre.Count - 1; index >= 0; index--)
        {
            if (pre[index] is not JsonObject entry || entry["hooks"] is not JsonArray list) continue;
            for (var h = list.Count - 1; h >= 0; h--)
            {
                if (list[h] is JsonObject hook && CommandOf(hook) is { } existing && IsGateHook(existing))
                {
                    replaced.Insert(0, existing);
                    list.RemoveAt(h);
                    at = index;
                }
            }
            if (list.Count == 0) pre.RemoveAt(index);
        }

        var ours = new JsonObject
        {
            ["matcher"] = "Bash",
            ["hooks"] = new JsonArray(new JsonObject
            {
                ["type"] = "command",
                ["command"] = command,
                ["timeout"] = TimeoutSeconds,
            }),
        };
        if (at >= 0 && at <= pre.Count) pre.Insert(at, ours);
        else pre.Add((JsonNode)ours);
        return new Edit(Write(root, text), replaced);
    }

    /// <summary>
    /// Takes out the hook for <paramref name="command"/> and puts back the gate hooks
    /// it replaced. Null when the file has no such hook.
    /// </summary>
    public static string? Remove(string text, string command, IReadOnlyList<string> restore)
    {
        if (Parse(text) is not { } root || root["hooks"] is not JsonObject hooks || hooks["PreToolUse"] is not JsonArray pre) return null;
        var found = false;
        for (var index = pre.Count - 1; index >= 0; index--)
        {
            if (pre[index] is not JsonObject entry || entry["hooks"] is not JsonArray list) continue;
            for (var h = list.Count - 1; h >= 0; h--)
            {
                if (list[h] is JsonObject hook && CommandOf(hook) == command)
                {
                    list.RemoveAt(h);
                    found = true;
                }
            }
            if (list.Count == 0) pre.RemoveAt(index);
        }
        if (!found) return null;
        foreach (var old in restore)
        {
            pre.Add((JsonNode)new JsonObject
            {
                ["matcher"] = "Bash",
                ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = old, ["timeout"] = TimeoutSeconds }),
            });
        }
        if (pre.Count == 0) hooks.Remove("PreToolUse");
        if (hooks.Count == 0) root.Remove("hooks");
        return Write(root, text);
    }

    /// <summary>
    /// Limits written into old hook commands, such as <c>--load 32 --free 20</c>,
    /// carried into the settings so taking the numbers out of the hook changes nothing.
    /// A limit the settings already hold is kept.
    /// </summary>
    public static GateSettings CarryOver(GateSettings settings, IEnumerable<string> commands)
    {
        foreach (var command in commands)
        {
            var words = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string? After(string flag)
            {
                var i = Array.IndexOf(words, flag);
                return i >= 0 && i + 1 < words.Length ? words[i + 1].Trim('"', '\'') : null;
            }
            static double? Number(string? text) =>
                double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;

            if (settings.Load is null && Number(After("--load")) is { } load && load > 0) settings = settings with { Load = load };
            if (settings.MemoryFreePercent is null && Number(After("--free")) is { } free && free is >= 0 and <= 100) settings = settings with { MemoryFreePercent = free };
            if (settings.Jobs is null && Number(After("--jobs")) is { } jobs && jobs >= 1) settings = settings with { Jobs = (int)jobs };
            if (After("--mode")?.ToLowerInvariant() is "light" or "balanced" or "max" && !settings.HasOwnLimits)
            {
                settings = settings with { Mode = After("--mode")!.ToLowerInvariant() switch { "light" => TuningMode.Light, "max" => TuningMode.Max, _ => TuningMode.Balanced } };
            }
        }
        return settings;
    }

    /// <summary>The command to put in the hook: the path, quoted when it has spaces, then gate hook.</summary>
    public static string CommandFor(string executable) =>
        (executable.Contains(' ') ? $"\"{executable}\"" : executable) + " gate hook";

    private static JsonObject? Parse(string text)
    {
        try
        {
            return JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IEnumerable<string> Commands(JsonObject root)
    {
        if (root["hooks"] is not JsonObject hooks || hooks["PreToolUse"] is not JsonArray pre) yield break;
        foreach (var entry in pre.OfType<JsonObject>())
        {
            if (entry["hooks"] is not JsonArray list) continue;
            foreach (var hook in list.OfType<JsonObject>())
            {
                if (CommandOf(hook) is { } command) yield return command;
            }
        }
    }

    private static string? CommandOf(JsonObject hook) =>
        hook["command"] is JsonValue value && value.TryGetValue<string>(out var command) ? command : null;

    /// <summary>
    /// Two-space indents as Claude Code writes, with the original's line endings
    /// (\n unless it uses \r\n, whatever the platform) and its final newline.
    /// </summary>
    private static string Write(JsonObject root, string? original)
    {
        var newline = original?.Contains("\r\n", StringComparison.Ordinal) == true ? "\r\n" : "\n";
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, NewLine = newline, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            root.WriteTo(writer);
        }
        var text = Encoding.UTF8.GetString(buffer.ToArray());
        return original is null || original.EndsWith('\n') ? text + newline : text;
    }

    [GeneratedRegex(@"(^|[\\/\s""])ballast(\.exe)?""?\s+gate\s+hook\b", RegexOptions.IgnoreCase)]
    private static partial Regex GateHookPattern();
}
