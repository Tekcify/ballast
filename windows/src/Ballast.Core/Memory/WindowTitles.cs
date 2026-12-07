namespace Ballast.Core;

/// <summary>How many of an editor's windows carry a project's name in their title.</summary>
public enum WindowMatch
{
    One,
    None,
    Several,
}

/// <summary>
/// Picks one editor window, such as the VS Code window for one project, by its
/// title, which editors build from the project's name ("app.ts - shop - Visual
/// Studio Code"). When no window, or more than one, carries the name, none is
/// picked. Mirrors <c>WindowCloser.titleNames</c> on the Mac.
/// </summary>
public static class WindowTitles
{
    private static readonly string[] Separators = [" — ", " – ", " - "];

    /// <summary>
    /// Whether a window title names the project: one of its parts, split on the
    /// separators editors use, is exactly the project's name.
    /// </summary>
    public static bool Names(string title, string project)
    {
        if (string.IsNullOrEmpty(project)) return false;
        IEnumerable<string> parts = [title];
        foreach (var separator in Separators)
        {
            parts = parts.SelectMany(p => p.Split(separator));
        }
        return parts.Any(p => p.Trim(' ', '\t') == project);
    }

    /// <summary>The one window whose title names the project; <paramref name="match"/> is set only for <see cref="WindowMatch.One"/>.</summary>
    public static WindowMatch Pick<T>(IEnumerable<(T Window, string Title)> windows, string project, out T? match)
    {
        var found = windows.Where(w => Names(w.Title, project)).Select(w => w.Window).Take(2).ToList();
        match = found.Count == 1 ? found[0] : default;
        return found.Count switch
        {
            0 => WindowMatch.None,
            1 => WindowMatch.One,
            _ => WindowMatch.Several,
        };
    }
}
