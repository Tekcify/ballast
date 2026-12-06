using System.Diagnostics;
using System.Reflection;
using Microsoft.Win32;

namespace Ballast.Platform;

internal static class Installer
{
    public const string UninstallFlag = "--uninstall";
    public const string InstallFlag = "--install";
    public const string QuietFlag = "--quiet";

    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Ballast";

    public static string Target => Path.Combine(StartupItem.InstallFolder, "Ballast.exe");

    private static string StartMenuShortcut =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Ballast.lnk");

    private static string DesktopShortcut =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Ballast.lnk");

    public static bool IsSingleFileBuild => !File.Exists(Path.Combine(AppContext.BaseDirectory, "Ballast.dll"));

    public static Version? InstalledVersion
    {
        get
        {
            if (!File.Exists(Target)) return null;
            var info = FileVersionInfo.GetVersionInfo(Target);
            return UpdateFeed.Normalize(new Version(
                info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart));
        }
    }

    public static void Install()
    {
        var source = StartupItem.ExecutablePath;
        StopOtherCopies();
        Directory.CreateDirectory(StartupItem.InstallFolder);
        CopyWithRetry(source, Target);
        Register();
        CreateShortcut(StartMenuShortcut);
        CreateShortcut(DesktopShortcut);
    }

    public static void RefreshRegistration()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKey);
            if (key is not null && key.GetValue("DisplayVersion") as string != CurrentLabel) Register();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
        }
    }

    public static void Uninstall()
    {
        StopOtherCopies();
        StartupItem.Remove();
        Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);
        DeleteQuietly(StartMenuShortcut);
        DeleteQuietly(DesktopShortcut);
        ScheduleFileRemoval();
    }

    public static void StopOtherCopies()
    {
        using var self = Process.GetCurrentProcess();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (process.Id == self.Id || process.SessionId != self.SessionId) continue;
                if (!process.ProcessName.StartsWith("Ballast", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var file = process.MainModule?.FileName;
                    if (file is null) continue;
                    var info = FileVersionInfo.GetVersionInfo(file);
                    if (info.ProductName != "Ballast" || info.CompanyName?.StartsWith("Tekcify", StringComparison.Ordinal) != true)
                        continue;
                    process.Kill();
                    process.WaitForExit(5000);
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
                {
                    CrashLog.Write("stop copy", ex);
                }
            }
        }
    }

    public static void LaunchInstalled(string arguments)
    {
        Process.Start(new ProcessStartInfo(Target, arguments)
        {
            UseShellExecute = false,
            WorkingDirectory = StartupItem.InstallFolder,
        });
    }

    private static string CurrentLabel => UpdateFeed.Label(Updater.Current);

    private static void Register()
    {
        using var key = Registry.CurrentUser.CreateSubKey(UninstallKey, writable: true);
        key.SetValue("DisplayName", "Ballast");
        key.SetValue("DisplayVersion", CurrentLabel);
        key.SetValue("Publisher", Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyCompanyAttribute>()?.Company ?? "Tekcify");
        key.SetValue("DisplayIcon", Target);
        key.SetValue("InstallLocation", StartupItem.InstallFolder);
        key.SetValue("UninstallString", $"\"{Target}\" {UninstallFlag}");
        key.SetValue("QuietUninstallString", $"\"{Target}\" {UninstallFlag} {QuietFlag}");
        key.SetValue("URLInfoAbout", "https://ballast.tekcify.com");
        key.SetValue("EstimatedSize", (int)(new FileInfo(Target).Length / 1024), RegistryValueKind.DWord);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    private static void CopyWithRetry(string source, string destination)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
                input.CopyTo(output);
                return;
            }
            catch (Exception ex) when (attempt < 10 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(300);
            }
        }
    }

    private static void CreateShortcut(string path)
    {
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell")
                ?? throw new InvalidOperationException("Windows Script Host is not available.");
            var shell = Activator.CreateInstance(type)!;
            var shortcut = type.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, [path])!;
            var kind = shortcut.GetType();
            void Set(string name, string value) =>
                kind.InvokeMember(name, BindingFlags.SetProperty, null, shortcut, [value]);
            Set("TargetPath", Target);
            Set("WorkingDirectory", StartupItem.InstallFolder);
            Set("Description", "Memory and storage, sorted");
            kind.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
        }
        catch (Exception ex)
        {
            CrashLog.Write("shortcut", ex);
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// build.ps1 puts the ballast command-line tool in bin\. It is not this process,
    /// so it goes now, leaving the folder empty for the removal that runs after exit.
    /// A copy still running (a gate holding a job) keeps it; the folder then stays.
    /// </summary>
    private static void RemoveCommandLineTool(string folder)
    {
        var bin = Path.Combine(folder, "bin");
        if (!Directory.Exists(bin)) return;
        DeleteQuietly(Path.Combine(bin, "ballast.exe"));
        try
        {
            if (!Directory.EnumerateFileSystemEntries(bin).Any()) Directory.Delete(bin);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void ScheduleFileRemoval()
    {
        var folder = StartupItem.InstallFolder;
        if (!File.Exists(Target)) return;
        RemoveCommandLineTool(folder);
        var command = $"/d /c \"ping -n 4 127.0.0.1 >nul & del /f /q \"{Target}\" \"{SelfReplace.OldPath(Target)}\" & rmdir \"{folder}\"\"";
        Process.Start(new ProcessStartInfo("cmd.exe", command)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath(),
        });
    }
}
