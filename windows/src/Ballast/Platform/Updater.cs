using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Ballast.Platform;

internal static class Updater
{
    private static readonly HttpClient Http = CreateClient();

    public static Version Current { get; } =
        UpdateFeed.Normalize(Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0));

    public static string FeedUrl =>
        Environment.GetEnvironmentVariable("BALLAST_UPDATE_FEED") is { Length: > 0 } custom ? custom : UpdateFeed.DefaultUrl;

    public static string Folder => Path.Combine(Probes.DataFolder, "update");

    public static string? ExePath => Environment.ProcessPath;

    public static bool CanReplaceSelf =>
        !File.Exists(Path.Combine(AppContext.BaseDirectory, "Ballast.dll"))
        && ExePath is { } exe
        && exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
        && IsWritable(Path.GetDirectoryName(exe)!);

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("Ballast", UpdateFeed.Label(Current)));
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("(Windows)"));
        return client;
    }

    public static async Task<UpdateRelease?> CheckAsync(CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, FeedUrl);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        using var response = await Http.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(token);
        var release = UpdateFeed.Parse(json, UpdateFeed.AssetKey(RuntimeInformation.ProcessArchitecture));
        return release is not null && UpdateFeed.IsNewer(release.Version, Current) ? release : null;
    }

    public static async Task<string> DownloadAsync(UpdateRelease release, IProgress<double> progress, CancellationToken token)
    {
        Directory.CreateDirectory(Folder);
        var target = Path.Combine(Folder, $"Ballast-{release.Label}.exe");
        var partial = target + ".part";

        using (var response = await Http.GetAsync(release.Asset.Url, HttpCompletionOption.ResponseHeadersRead, token))
        {
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength;
            await using var source = await response.Content.ReadAsStreamAsync(token);
            await using var file = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
            var buffer = new byte[1 << 16];
            long received = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, token)) > 0)
            {
                await file.WriteAsync(buffer.AsMemory(0, read), token);
                received += read;
                if (total is > 0) progress.Report((double)received / total.Value);
            }
        }

        bool matches;
        await using (var check = File.OpenRead(partial))
        {
            matches = UpdateFeed.Matches(check, release.Asset.Sha256);
        }
        if (!matches)
        {
            File.Delete(partial);
            throw new InvalidDataException("The download didn't match its checksum.");
        }
        File.Move(partial, target, overwrite: true);
        return target;
    }

    public static void Install(string downloaded)
    {
        var exe = ExePath ?? throw new InvalidOperationException("Can't find Ballast.exe.");
        SelfReplace.Swap(exe, downloaded);
    }

    public static void CleanUp()
    {
        if (ExePath is { } exe) SelfReplace.CleanUp(exe);
        try
        {
            if (Directory.Exists(Folder)) Directory.Delete(Folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool IsWritable(string folder)
    {
        try
        {
            var probe = Path.Combine(folder, ".ballast-write-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
