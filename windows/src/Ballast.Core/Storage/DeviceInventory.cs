namespace Ballast.Core;

public static class DeviceInventory
{
    public sealed record VirtualDevice(string Name, string Ini, string Folder, string? SystemImage);

    public static Dictionary<string, string> ParseConfig(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var equals = line.IndexOf('=');
            if (equals < 0) continue;
            map[line[..equals].Trim()] = line[(equals + 1)..].Trim();
        }
        return map;
    }

    public static string ImageKey(string relative) =>
        string.Join('\\', relative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries));

    public static IReadOnlyList<VirtualDevice> VirtualDevices(string avdFolder)
    {
        string[] inis;
        try
        {
            inis = Directory.Exists(avdFolder) ? Directory.GetFiles(avdFolder, "*.ini") : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        var devices = new List<VirtualDevice>();
        foreach (var ini in inis.Order(StringComparer.OrdinalIgnoreCase))
        {
            if (!ini.EndsWith(".ini", StringComparison.OrdinalIgnoreCase)) continue;
            var name = Path.GetFileNameWithoutExtension(ini);
            var settings = ReadConfig(ini);
            var folder = settings.TryGetValue("path", out var declared) && declared.Length > 0
                ? declared
                : Path.Combine(avdFolder, name + ".avd");
            if (!WinPath.IsInside(folder, avdFolder) || !Directory.Exists(folder)) continue;

            var config = ReadConfig(Path.Combine(folder, "config.ini"));
            var image = config.TryGetValue("image.sysdir.1", out var sysdir) && sysdir.Length > 0 ? ImageKey(sysdir) : null;
            devices.Add(new VirtualDevice(name, ini, folder, image));
        }
        return devices;
    }

    public static IReadOnlyList<string> SystemImages(string sdk)
    {
        var root = Path.Combine(sdk, "system-images");
        var found = new List<string>();
        foreach (var api in Folders(root))
        {
            foreach (var tag in Folders(Path.Combine(root, api)))
            {
                foreach (var abi in Folders(Path.Combine(root, api, tag)))
                {
                    found.Add(ImageKey($"system-images/{api}/{tag}/{abi}"));
                }
            }
        }
        return found;
    }

    public static Dictionary<string, List<string>> ImageUsers(IEnumerable<string> images, IReadOnlyList<VirtualDevice> devices)
    {
        var users = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var image in images)
        {
            var names = devices
                .Where(d => d.SystemImage is not null && string.Equals(d.SystemImage, ImageKey(image), StringComparison.OrdinalIgnoreCase))
                .Select(d => d.Name)
                .ToList();
            if (names.Count > 0) users[image] = names;
        }
        return users;
    }

    public static string ImageTitle(string relative)
    {
        var parts = relative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 4) return relative;
        var api = parts[1].Replace("android-", "Android ", StringComparison.OrdinalIgnoreCase);
        var tag = parts[2].Replace('_', ' ');
        return $"{api} · {tag} · {parts[3]}";
    }

    public static string DisplayName(string avdName) => avdName.Replace('_', ' ');

    public static string Names(IReadOnlyList<string> list) => list.Count switch
    {
        0 => "",
        1 => list[0],
        2 => $"{list[0]} and {list[1]}",
        _ => $"{list[0]}, {list[1]} and {list.Count - 2} more",
    };

    private static Dictionary<string, string> ReadConfig(string path)
    {
        try
        {
            return File.Exists(path) ? ParseConfig(File.ReadAllText(path)) : new Dictionary<string, string>();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new Dictionary<string, string>();
        }
    }

    private static IEnumerable<string> Folders(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return [];
            return Directory.EnumerateDirectories(path, "*", DirectoryMeasure.Shallow)
                .Select(Path.GetFileName)
                .OfType<string>()
                .Where(n => !n.StartsWith('.'))
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
