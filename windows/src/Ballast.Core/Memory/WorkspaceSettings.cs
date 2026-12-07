using System.Text;

namespace Ballast.Core;

/// <summary>
/// Turns Pylance off for one window by adding a single line to its settings:
/// "python.languageServer": "None", the documented switch that stops VS Code
/// starting Pylance there once the window reloads. A folder window's settings are
/// its .vscode\settings.json; a window opened from a .code-workspace file reads
/// them from that file's "settings" object.
///
/// The edit is one inserted line right after the file's opening brace, so the
/// user's comments, formatting and line endings stay exactly as they were (VS Code
/// reads the file as JSON with comments and trailing commas). A project that already
/// says which language server to use is left alone. Undo removes exactly that line,
/// or the file and folder when Ballast created them. Mirrors the Mac's WorkspaceSettings.
/// </summary>
public static class WorkspaceSettings
{
    public const string Key = "\"python.languageServer\"";
    public const string Line = "  \"python.languageServer\": \"None\",";
    public const string Created = "{\n  \"python.languageServer\": \"None\"\n}\n";

    /// <summary>The line inside a workspace file's "settings".</summary>
    public const string WorkspaceLine = "    \"python.languageServer\": \"None\",";

    /// <summary>The whole "settings" entry, for a workspace file that has none.</summary>
    public const string WorkspaceEntry = "  \"settings\": { \"python.languageServer\": \"None\" },";

    private const string Switch = "\"python.languageServer\": \"None\"";

    /// <summary>What to undo later. <see cref="Inserted"/> is exactly what went in, so Undo takes out only that.</summary>
    public sealed record Change(string File, string Inserted, bool CreatedFile, bool CreatedFolder);

    public enum Failure
    {
        /// <summary>The project already picks a Python language server; Ballast won't override it.</summary>
        AlreadySet,

        /// <summary>The file isn't an object Ballast can add a line to safely.</summary>
        Unreadable,
    }

    public sealed class RefusedException(Failure failure) : Exception(failure == Failure.AlreadySet
        ? "The project already picks a Python language server."
        : "The settings file isn't a JSON object Ballast can add a line to safely.")
    {
        public Failure Failure { get; } = failure;
    }

    /// <summary>The new text and the piece added to it, or why it can't be changed.</summary>
    public sealed record Edit(string? Text, Failure? Failure, string? Inserted = null);

    public enum LookupResult
    {
        /// <summary>The key holds an object; <see cref="Lookup.Brace"/> is its opening brace.</summary>
        Found,

        /// <summary>The top-level object has no such key.</summary>
        Missing,

        /// <summary>The key holds something other than an object, or the text ends before the object does.</summary>
        Unreadable,
    }

    /// <summary>Where a key's object starts in a file, when it has one.</summary>
    public readonly record struct Lookup(LookupResult Result, int Brace = -1);

    public static string SettingsFile(string projectRoot) => Path.Combine(projectRoot, ".vscode", "settings.json");

    /// <summary>The new text, or why it can't be changed. A file that uses \r\n gets its line with \r\n.</summary>
    public static Edit Inserting(string? text)
    {
        if (text is null) return new Edit(Created, null);
        if (text.Contains(Key, StringComparison.Ordinal)) return new Edit(null, Failure.AlreadySet);
        if (OpeningBrace(text) is not { } brace) return new Edit(null, Failure.Unreadable);
        var piece = NewlineOf(text) + Line;
        return new Edit(text[..(brace + 1)] + piece + text[(brace + 1)..], null, piece);
    }

    /// <summary>
    /// The new text of a .code-workspace file: the line goes first in its "settings"
    /// object, or a "settings" entry holding just the line goes first in the file when
    /// it has none. A file that uses \r\n gets its piece with \r\n.
    /// </summary>
    public static Edit InsertingIntoWorkspace(string text)
    {
        if (text.Contains(Key, StringComparison.Ordinal)) return new Edit(null, Failure.AlreadySet);
        if (OpeningBrace(text) is not { } root) return new Edit(null, Failure.Unreadable);
        var newline = NewlineOf(text);
        var lookup = TopLevelObject("settings", text, root);
        var (brace, piece) = lookup.Result switch
        {
            LookupResult.Found => (lookup.Brace, newline + WorkspaceLine),
            LookupResult.Missing => (root, newline + WorkspaceEntry),
            _ => (-1, ""),
        };
        if (brace < 0) return new Edit(null, Failure.Unreadable);
        return new Edit(text[..(brace + 1)] + piece + text[(brace + 1)..], null, piece);
    }

    /// <summary>The text with Ballast's line taken out again, or null when it isn't there.</summary>
    public static string? Removing(string text)
    {
        foreach (var newline in new[] { "\r\n", "\n" })
        {
            if (Removing(newline + Line, text) is { } restored) return restored;
        }
        return null;
    }

    /// <summary>The text with exactly <paramref name="inserted"/> taken out again, or null when it isn't there.</summary>
    public static string? Removing(string inserted, string text)
    {
        var at = text.IndexOf(inserted, StringComparison.Ordinal);
        return at < 0 ? null : text.Remove(at, inserted.Length);
    }

    /// <summary>
    /// The { opening the value of a key in the top-level object that starts at
    /// <paramref name="root"/>, skipping comments and strings. Unreadable when the key
    /// holds something other than an object, or the text ends before the object does.
    /// </summary>
    public static Lookup TopLevelObject(string name, string text, int root)
    {
        var index = root + 1;
        var depth = 1;
        var expectingKey = true;
        string? key = null;
        var expectingValue = false;
        while (index < text.Length)
        {
            if (string.CompareOrdinal(text, index, "//", 0, 2) == 0)
            {
                var newline = text.IndexOf('\n', index);
                index = newline < 0 ? text.Length : newline;
                continue;
            }
            if (string.CompareOrdinal(text, index, "/*", 0, 2) == 0)
            {
                var end = text.IndexOf("*/", index + 2, StringComparison.Ordinal);
                if (end < 0) return new Lookup(LookupResult.Unreadable);
                index = end + 2;
                continue;
            }
            var c = text[index];
            var wanted = depth == 1 && expectingValue && key == name;
            if (c == '"')
            {
                if (wanted) return new Lookup(LookupResult.Unreadable);
                var cursor = index + 1;
                var value = new StringBuilder();
                while (cursor < text.Length && text[cursor] != '"')
                {
                    if (text[cursor] == '\\')
                    {
                        cursor++;
                        if (cursor >= text.Length) return new Lookup(LookupResult.Unreadable);
                    }
                    value.Append(text[cursor]);
                    cursor++;
                }
                if (cursor >= text.Length) return new Lookup(LookupResult.Unreadable);
                if (depth == 1 && expectingKey)
                {
                    key = value.ToString();
                    expectingKey = false;
                }
                index = cursor + 1;
                continue;
            }
            switch (c)
            {
                case '{' when wanted:
                    return new Lookup(LookupResult.Found, index);
                case '{' or '[':
                    if (wanted) return new Lookup(LookupResult.Unreadable);
                    depth++;
                    break;
                case '}' or ']':
                    depth--;
                    if (depth == 0) return new Lookup(LookupResult.Missing);
                    break;
                case ':' when depth == 1:
                    expectingValue = true;
                    break;
                case ',' when depth == 1:
                    expectingKey = true;
                    expectingValue = false;
                    key = null;
                    break;
                default:
                    if (wanted && !char.IsWhiteSpace(c)) return new Lookup(LookupResult.Unreadable);
                    break;
            }
            index++;
        }
        return new Lookup(LookupResult.Unreadable);
    }

    /// <summary>The first { outside a comment, which opens the settings object.</summary>
    public static int? OpeningBrace(string text)
    {
        var index = 0;
        while (index < text.Length)
        {
            if (string.CompareOrdinal(text, index, "//", 0, 2) == 0)
            {
                var newline = text.IndexOf('\n', index);
                if (newline < 0) return null;
                index = newline;
            }
            else if (string.CompareOrdinal(text, index, "/*", 0, 2) == 0)
            {
                var end = text.IndexOf("*/", index + 2, StringComparison.Ordinal);
                if (end < 0) return null;
                index = end + 2;
                continue;
            }
            else if (text[index] == '{')
            {
                return index;
            }
            else if (!char.IsWhiteSpace(text[index]))
            {
                // Anything else before the object means it isn't one.
                return null;
            }
            index++;
        }
        return null;
    }

    public static bool IsOff(string projectRoot) => IsOffInFile(SettingsFile(projectRoot));

    /// <summary>True when a settings or .code-workspace file already has Pylance off.</summary>
    public static bool IsOffInFile(string file)
    {
        try
        {
            return File.Exists(file) && File.ReadAllText(file).Contains(Switch, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Adds the line to a .code-workspace file's settings. The file must exist.</summary>
    public static Change TurnPylanceOffInWorkspaceFile(string file)
    {
        if (!File.Exists(file)) throw new RefusedException(Failure.Unreadable);
        var existing = Read(file);
        var edit = InsertingIntoWorkspace(existing.Text);
        if (edit.Failure is { } failure) throw new RefusedException(failure);
        Write(file, edit.Text!, existing.Bom);
        return new Change(file, edit.Inserted!, false, false);
    }

    /// <summary>Adds the line, creating the file and folder when there is none.</summary>
    public static Change TurnPylanceOff(string projectRoot)
    {
        if (!Directory.Exists(projectRoot)) throw new RefusedException(Failure.Unreadable);
        var folder = Path.Combine(projectRoot, ".vscode");
        var file = SettingsFile(projectRoot);
        (string Text, bool Bom)? existing = File.Exists(file) ? Read(file) : null;
        var createdFolder = !Directory.Exists(folder);
        var edit = Inserting(existing?.Text);
        if (edit.Failure is { } failure) throw new RefusedException(failure);
        if (createdFolder) Directory.CreateDirectory(folder);
        Write(file, edit.Text!, existing?.Bom ?? false);
        return new Change(file, edit.Inserted ?? "\n" + Line, existing is null, createdFolder);
    }

    /// <summary>Takes the change back. A file the user edited since keeps their edits.</summary>
    public static void Undo(Change change)
    {
        (string Text, bool Bom) current;
        try
        {
            if (!File.Exists(change.File)) return;
            current = Read(change.File);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RefusedException)
        {
            return;
        }
        if (change.CreatedFile && current.Text == Created)
        {
            File.Delete(change.File);
            var folder = Path.GetDirectoryName(change.File);
            if (change.CreatedFolder && folder is not null && Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
            {
                Directory.Delete(folder);
            }
            return;
        }
        if (Removing(change.Inserted, current.Text) is { } restored) Write(change.File, restored, current.Bom);
    }

    private static string NewlineOf(string text) => text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    /// <summary>The file as UTF-8, and whether it starts with a byte order mark. Anything else is refused.</summary>
    private static (string Text, bool Bom) Read(string file)
    {
        var bytes = File.ReadAllBytes(file);
        var bom = bytes.AsSpan().StartsWith(Utf8Bom);
        try
        {
            var strict = new UTF8Encoding(false, throwOnInvalidBytes: true);
            return (strict.GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0)), bom);
        }
        catch (DecoderFallbackException)
        {
            throw new RefusedException(Failure.Unreadable);
        }
    }

    /// <summary>Writes beside the file, then swaps it in, so a failed write never leaves half a file.</summary>
    private static void Write(string file, string text, bool bom)
    {
        var temporary = file + ".ballast-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            File.WriteAllText(temporary, text, new UTF8Encoding(bom));
            File.Move(temporary, file, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
