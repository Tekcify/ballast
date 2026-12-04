using Ballast.Core;

namespace Ballast.Cli;

public sealed record App
{
    public required string Name { get; init; }
    public required IReadOnlyList<LinuxProcess> Processes { get; init; }
    public ulong MemoryBytes { get; init; }
    public bool CanQuit { get; init; }
}

public static class Apps
{
    private static readonly HashSet<string> Essential = new(StringComparer.OrdinalIgnoreCase)
    {
        "init", "systemd", "systemd-journald", "systemd-logind", "systemd-udevd", "systemd-resolved", "dbus-daemon",
        "dbus-broker", "sshd", "login", "agetty", "NetworkManager", "polkitd", "Xorg", "Xwayland", "gnome-shell",
        "gnome-session-binary", "plasmashell", "kwin_wayland", "kwin_x11", "sway", "Hyprland", "weston", "gdm", "sddm",
        "lightdm", "pipewire", "pipewire-pulse", "wireplumber", "pulseaudio", "bash", "zsh", "fish", "sh", "dash", "tmux",
        "tmux: server", "screen", "sudo", "su", "ballast",
    };

    public static IReadOnlyList<App> Group(IReadOnlyList<LinuxProcess> processes, uint currentUser, int ownPid)
    {
        var ancestors = Ancestors(processes, ownPid);
        return processes
            .GroupBy(NameOf, StringComparer.Ordinal)
            .Select(group =>
            {
                var members = group.OrderBy(p => p.Pid).ToList();
                return new App
                {
                    Name = group.Key,
                    Processes = members,
                    MemoryBytes = members.Aggregate(0UL, (sum, p) => sum + p.MemoryBytes),
                    CanQuit = !Essential.Contains(group.Key)
                        && members.All(p => p.UserId == currentUser && p.Pid > 1 && !ancestors.Contains(p.Pid)
                            && !Essential.Contains(p.Command)),
                };
            })
            .OrderByDescending(a => a.MemoryBytes)
            .ToList();
    }

    /// <summary>
    /// What the process runs, such as chrome-devtools-mcp for a node process,
    /// otherwise its executable's name. Shared with the other apps through
    /// <see cref="ProcessNamer"/>.
    /// </summary>
    public static string NameOf(LinuxProcess process)
    {
        if (process.Executable is not { Length: > 0 } executable) return process.Command;
        var leaf = executable[(executable.LastIndexOf('/') + 1)..];
        // Version managers install node as …/22.1.0, so the command name says more.
        var own = leaf.Length == 0 || char.IsAsciiDigit(leaf[0]) ? process.Command : leaf;
        return ProcessNamer.Name(own == leaf ? executable : own, process.Arguments) ?? own;
    }

    private static HashSet<int> Ancestors(IReadOnlyList<LinuxProcess> processes, int pid)
    {
        var parents = processes.ToDictionary(p => p.Pid, p => p.ParentPid);
        var chain = new HashSet<int> { pid };
        while (parents.TryGetValue(pid, out var parent) && parent > 0 && chain.Add(parent)) pid = parent;
        return chain;
    }

    public static IReadOnlyList<App> Suggestions(IReadOnlyList<App> apps, MemorySample memory) =>
        apps.Where(a => a.CanQuit && a.MemoryBytes >= (memory.Pressure > Pressure.Normal ? 512UL : 2048UL) * 1_048_576)
            .Take(3)
            .ToList();
}
