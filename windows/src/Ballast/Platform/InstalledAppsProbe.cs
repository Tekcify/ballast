using System.Diagnostics;
using Ballast.Core;
using Microsoft.Win32;

namespace Ballast.Platform;

internal static class InstalledAppsProbe
{
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    public static IReadOnlyList<InstalledApp> Scan(CancellationToken cancel)
    {
        var found = new List<InstalledApp>();
        Read(RegistryHive.LocalMachine, RegistryView.Registry64, found, cancel);
        Read(RegistryHive.LocalMachine, RegistryView.Registry32, found, cancel);
        Read(RegistryHive.CurrentUser, RegistryView.Default, found, cancel);

        var apps = AppList.Dedupe(found).ToList();
        for (var i = 0; i < apps.Count; i++)
        {
            if (cancel.IsCancellationRequested) break;
            if (apps[i].Bytes == 0 && SafeLocation(apps[i].InstallLocation) is { } folder)
                apps[i] = apps[i] with { Bytes = FolderSize(folder, cancel) };
        }
        return apps;
    }

    private static void Read(RegistryHive hive, RegistryView view, List<InstalledApp> into, CancellationToken cancel)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var key = root.OpenSubKey(Uninstall);
            if (key is null) return;
            foreach (var name in key.GetSubKeyNames())
            {
                if (cancel.IsCancellationRequested) return;
                using var sub = key.OpenSubKey(name);
                if (sub is null) continue;
                var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var valueName in sub.GetValueNames()) values[valueName] = sub.GetValue(valueName);
                if (AppEntries.FromRegistry(name, values) is { } app) into.Add(app);
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
        }
    }

    private static string? SafeLocation(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return null;
        var full = Path.GetFullPath(path);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return full.StartsWith(windows, StringComparison.OrdinalIgnoreCase) || full.Length <= 3 ? null : full;
    }

    private static ulong FolderSize(string folder, CancellationToken cancel)
    {
        ulong total = 0;
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", options))
            {
                if (cancel.IsCancellationRequested) break;
                total += (ulong)file.Length;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return total;
    }

    /// Hands the registered uninstall command to Windows. The vendor's own uninstaller does the removal.
    public static Process? Launch(InstalledApp app)
    {
        if (app.LockedReason is not null || app.UninstallCommand is not { } command || !UninstallCommand.IsSafe(command)) return null;
        var info = new ProcessStartInfo("cmd.exe", "/c \"" + command + "\"")
        {
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        return Process.Start(info);
    }
}
