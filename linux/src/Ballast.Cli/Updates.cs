using System.Runtime.InteropServices;
using Ballast.Core;

namespace Ballast.Cli;

public static class Updates
{
    public static string AssetKey(Architecture architecture) =>
        architecture == Architecture.Arm64 ? "linux-arm64" : "linux-x64";

    public static async Task<int> RunAsync(Version current, bool checkOnly)
    {
        var executable = Environment.ProcessPath;
        var feed = Environment.GetEnvironmentVariable("BALLAST_UPDATE_FEED") is { Length: > 0 } custom ? custom : UpdateFeed.DefaultUrl;
        if (!Uri.TryCreate(feed, UriKind.Absolute, out var address) || !UpdateFeed.IsAllowed(address))
        {
            Console.Error.WriteLine("The update address must use https.");
            return 1;
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"Ballast/{UpdateFeed.Label(current)} (Linux)");
        var release = UpdateFeed.Parse(await http.GetStringAsync(address), AssetKey(RuntimeInformation.ProcessArchitecture));
        if (release is null || !UpdateFeed.IsNewer(release.Version, current))
        {
            Console.WriteLine($"Ballast {UpdateFeed.Label(current)} is the latest.");
            return 0;
        }
        if (checkOnly)
        {
            Console.WriteLine($"Ballast {release.Label} is ready. Run: ballast update");
            return 0;
        }
        if (executable is null || Path.GetFileName(executable) == "dotnet")
        {
            Console.Error.WriteLine("This build can't update itself.");
            return 1;
        }

        var partial = executable + ".part";
        try
        {
            await using (var source = await http.GetStreamAsync(release.Asset.Url))
            await using (var file = File.Create(partial))
            {
                await source.CopyToAsync(file);
            }
            await using (var check = File.OpenRead(partial))
            {
                if (!UpdateFeed.Matches(check, release.Asset.Sha256))
                    throw new InvalidDataException("The download didn't match its checksum.");
            }
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(partial, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
            SelfReplace.Swap(executable, partial);
            SelfReplace.CleanUp(executable);
            Console.WriteLine($"Updated to Ballast {release.Label}.");
            return 0;
        }
        finally
        {
            File.Delete(partial);
        }
    }
}
