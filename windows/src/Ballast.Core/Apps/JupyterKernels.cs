using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Ballast.Core;

/// <summary>A running Jupyter server, from its jpserver-&lt;pid&gt;.json runtime file.</summary>
public sealed record JupyterServer(string Url, string Token, int? Pid);

/// <summary>One kernel as Jupyter's /api/kernels lists it.</summary>
public sealed record JupyterKernel(string Id, string Name, string? LastActivity, string? ExecutionState, int? Connections);

/// <summary>An idle kernel and the server that runs it.</summary>
public sealed record IdleKernel(JupyterKernel Kernel, JupyterServer Server, TimeSpan IdleFor)
{
    public string Id => Server.Url + Kernel.Id;
}

/// <summary>
/// Idle Jupyter kernels, found and shut down through Jupyter's own server API.
/// Each running Jupyter server writes jpserver-&lt;pid&gt;.json to its runtime folder
/// with its local address and token. Ballast reads those files, asks each server
/// for its kernels, and offers to shut down the ones that are idle, have no
/// notebook connected, and haven't run anything for a while. The token is only
/// ever sent to this machine. Shutting a kernel down loses the variables it held;
/// the notebook file stays. Nothing happens without a confirm. Mirrors the Mac's
/// JupyterKernels.
/// </summary>
public static class JupyterKernels
{
    public static readonly TimeSpan IdleAfter = TimeSpan.FromMinutes(30);

    /// <summary>Where Jupyter keeps its runtime files on Windows, most specific first.</summary>
    public static IReadOnlyList<string> RuntimeFolders(string appData, Func<string, string?> environment)
    {
        var folders = new List<string>();
        if (environment("JUPYTER_RUNTIME_DIR") is { Length: > 0 } custom) folders.Add(custom);
        if (environment("JUPYTER_DATA_DIR") is { Length: > 0 } data) folders.Add(Path.Combine(data, "runtime"));
        folders.Add(Path.Combine(appData, "jupyter", "runtime"));
        return folders;
    }

    /// <summary>The runtime folders for this user.</summary>
    public static IReadOnlyList<string> RuntimeFolders() => RuntimeFolders(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Environment.GetEnvironmentVariable);

    /// <summary>The token goes only to this machine, never to an address on the network.</summary>
    public static bool IsLocal(string? url)
    {
        if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        return uri.Host.ToLowerInvariant() is "localhost" or "127.0.0.1" or "::1" or "[::1]";
    }

    /// <summary>A server from a runtime file's text, or null when it isn't one.</summary>
    public static JupyterServer? ParseServer(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (Text(root, "url") is not { } url) return null;
            int? pid = root.TryGetProperty("pid", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var n) ? n : null;
            return new JupyterServer(url, Text(root, "token") ?? "", pid);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Kernels from the server's /api/kernels answer.</summary>
    public static IReadOnlyList<JupyterKernel> ParseKernels(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw new JsonException("Expected a list of kernels.");
        var kernels = new List<JupyterKernel>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || Text(item, "id") is not { } id) continue;
            int? connections = item.TryGetProperty("connections", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var count) ? count : null;
            kernels.Add(new JupyterKernel(id, Text(item, "name") ?? "", Text(item, "last_activity"), Text(item, "execution_state"), connections));
        }
        return kernels;
    }

    /// <summary>
    /// Servers from runtime files whose process is still running. Files that don't
    /// parse and servers away from this machine are skipped.
    /// </summary>
    public static IReadOnlyList<JupyterServer> Servers(IReadOnlyList<string> folders, Func<int, bool>? isRunning = null)
    {
        isRunning ??= IsRunning;
        var found = new List<JupyterServer>();
        foreach (var folder in folders)
        {
            string[] files;
            try
            {
                files = Directory.Exists(folder) ? Directory.GetFiles(folder, "jpserver-*.json") : [];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            Array.Sort(files, StringComparer.Ordinal);
            foreach (var file in files)
            {
                string text;
                try
                {
                    var info = new FileInfo(file);
                    if (info.Length > 1_000_000) continue;
                    text = File.ReadAllText(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
                if (ParseServer(text) is not { } server || !IsLocal(server.Url)) continue;
                if (server.Pid is { } pid && !isRunning(pid)) continue;
                if (!found.Contains(server)) found.Add(server);
            }
        }
        return found;
    }

    /// <summary>Kernels worth shutting down: idle, no notebook connected, nothing run for a while.</summary>
    public static IReadOnlyList<IdleKernel> Idle(IReadOnlyList<JupyterKernel> kernels, JupyterServer server, DateTimeOffset now, TimeSpan? after = null)
    {
        var threshold = after ?? IdleAfter;
        var idle = new List<IdleKernel>();
        foreach (var kernel in kernels)
        {
            if (kernel.ExecutionState != "idle" || (kernel.Connections ?? 0) != 0) continue;
            if (kernel.LastActivity is not { } stamp || ParseDate(stamp) is not { } last) continue;
            var idleFor = now - last;
            if (idleFor >= threshold) idle.Add(new IdleKernel(kernel, server, idleFor));
        }
        return idle;
    }

    private static readonly string[] DateFormats =
    [
        "yyyy-MM-dd'T'HH:mm:ss'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
        "yyyy-MM-dd'T'HH:mm:sszzz",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz",
    ];

    /// <summary>An ISO 8601 time with a zone, with or without fractional seconds.</summary>
    public static DateTimeOffset? ParseDate(string text) =>
        DateTimeOffset.TryParseExact(text, DateFormats, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)
            ? date
            : null;

    /// <summary>
    /// Every idle kernel across the running servers. A server that doesn't answer
    /// within a few seconds is skipped.
    /// </summary>
    public static async Task<IReadOnlyList<IdleKernel>> FindIdleAsync(DateTimeOffset? now = null, CancellationToken cancel = default)
    {
        var found = new List<IdleKernel>();
        foreach (var server in Servers(RuntimeFolders()))
        {
            IReadOnlyList<JupyterKernel> kernels;
            try
            {
                kernels = await ListAsync(server, cancel).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
            {
                continue;
            }
            found.AddRange(Idle(kernels, server, now ?? DateTimeOffset.UtcNow));
        }
        return found;
    }

    public static async Task<IReadOnlyList<JupyterKernel>> ListAsync(JupyterServer server, CancellationToken cancel = default)
    {
        using var request = Request(server, "api/kernels", HttpMethod.Get);
        using var response = await Client.SendAsync(request, cancel).ConfigureAwait(false);
        if ((int)response.StatusCode != 200) throw new HttpRequestException($"Jupyter answered {(int)response.StatusCode}.");
        var json = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
        return ParseKernels(json);
    }

    /// <summary>Shuts one kernel down. Jupyter answers 204 when it's gone.</summary>
    public static async Task<bool> ShutDownAsync(IdleKernel idle, CancellationToken cancel = default)
    {
        try
        {
            using var request = Request(idle.Server, "api/kernels/" + Uri.EscapeDataString(idle.Kernel.Id), HttpMethod.Delete);
            using var response = await Client.SendAsync(request, cancel).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// A request to a path under the server's address, with its token. Refuses any
    /// server, or any resulting address, that isn't this machine.
    /// </summary>
    internal static HttpRequestMessage Request(JupyterServer server, string path, HttpMethod method)
    {
        if (!IsLocal(server.Url)) throw new InvalidOperationException("Ballast only sends a Jupyter token to this machine.");
        var text = server.Url.EndsWith('/') ? server.Url : server.Url + "/";
        var address = new Uri(new Uri(text), path);
        if (!IsLocal(address.AbsoluteUri)) throw new InvalidOperationException("Ballast only sends a Jupyter token to this machine.");
        var request = new HttpRequestMessage(method, address);
        if (server.Token.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("token", server.Token);
        return request;
    }

    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
    })
    {
        Timeout = TimeSpan.FromSeconds(4),
    };

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
