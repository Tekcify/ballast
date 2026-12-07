using System.Text;

namespace Ballast.Core;

/// <summary>
/// Turns Pylance off for one project by adding a single line to the project's
/// .vscode\settings.json: "python.languageServer": "None", the documented switch
/// that stops VS Code starting Pylance there once the window reloads.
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
    private const string Switch = "\"python.languageServer\": \"None\"";

    /// <summary>What to undo later.</summary>
    public sealed record Change(string File, bool CreatedFile, bool CreatedFolder);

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

    /// <summary>The new text, or why it can't be changed.</summary>
    public sealed record Edit(string? Text, Failure? Failure);

    public static string SettingsFile(string projectRoot) => Path.Combine(projectRoot, ".vscode", "settings.json");

    /// <summary>The new text, or why it can't be changed. A file that uses \r\n gets its line with \r\n.</summary>
    public static Edit Inserting(string? text)
    {
        if (text is null) return new Edit(Created, null);
        if (text.Contains(Key, StringComparison.Ordinal)) return new Edit(null, Failure.AlreadySet);
        if (OpeningBrace(text) is not { } brace) return new Edit(null, Failure.Unreadable);
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        return new Edit(text[..(brace + 1)] + newline + Line + text[(brace + 1)..], null);
    }

    /// <summary>The text with Ballast's line taken out again, or null when it isn't there.</summary>
    public static string? Removing(string text)
    {
        foreach (var newline in new[] { "\r\n", "\n" })
        {
            var at = text.IndexOf(newline + Line, StringComparison.Ordinal);
            if (at >= 0) return text.Remove(at, newline.Length + Line.Length);
        }
        return null;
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

    public static bool IsOff(string projectRoot)
    {
        try
        {
            var file = SettingsFile(projectRoot);
            return File.Exists(file) && File.ReadAllText(file).Contains(Switch, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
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
        return new Change(file, existing is null, createdFolder);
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
        if (Removing(current.Text) is { } restored) Write(change.File, restored, current.Bom);
    }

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
