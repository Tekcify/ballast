namespace Ballast.Platform;

public enum WindowCloseOutcome
{
    Closed,
    NotFound,
    Ambiguous,
    Failed,
}

/// <summary>
/// Closes one editor window, such as the VS Code window for one project, by
/// posting it WM_CLOSE, the same message its own X sends. The editor then behaves
/// as if you clicked it: VS Code still asks about unsaved files. Windows needs no
/// permission for this, so there is no trust step as on the Mac.
/// <para>
/// A window is picked by its title among the editor's visible top-level windows
/// (<see cref="WindowTitles.Pick"/>). When no window, or more than one, carries
/// the name, nothing is closed. Mirrors the Mac's WindowCloser.
/// </para>
/// </summary>
internal static class WindowCloser
{
    public static WindowCloseOutcome Close(IReadOnlyCollection<int> pids, string project)
    {
        var windows = Probes.AppWindows(pids).Select(hwnd => (Window: hwnd, Title: Probes.WindowTitle(hwnd))).ToList();
        return WindowTitles.Pick(windows, project, out var match) switch
        {
            WindowMatch.None => WindowCloseOutcome.NotFound,
            WindowMatch.Several => WindowCloseOutcome.Ambiguous,
            _ => Native.PostMessage(match, Native.WmClose, 0, 0) ? WindowCloseOutcome.Closed : WindowCloseOutcome.Failed,
        };
    }
}
