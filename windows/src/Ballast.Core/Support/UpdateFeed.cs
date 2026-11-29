using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Ballast.Core;

public sealed record UpdateAsset(Uri Url, string Sha256);

public sealed record UpdateRelease(Version Version, string Label, string Notes, UpdateAsset Asset);

public static class UpdateFeed
{
    public const string DefaultUrl = "https://cdn.tekcify.com/ballast/latest.json";

    public static string AssetKey(Architecture architecture) =>
        architecture == Architecture.Arm64 ? "windows-arm64" : "windows-x64";

    public static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim().TrimStart('v', 'V');
        var end = 0;
        while (end < trimmed.Length && (char.IsAsciiDigit(trimmed[end]) || trimmed[end] == '.')) end++;
        var parts = trimmed[..end].Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Length > 4) return null;
        var numbers = new int[4];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], System.Globalization.CultureInfo.InvariantCulture, out numbers[i])) return null;
        }
        return new Version(numbers[0], numbers[1], numbers[2], numbers[3]);
    }

    public static Version Normalize(Version v) =>
        new(v.Major, Math.Max(v.Minor, 0), Math.Max(v.Build, 0), Math.Max(v.Revision, 0));

    public static bool IsNewer(Version candidate, Version current) => Normalize(candidate) > Normalize(current);

    public static string Label(Version v)
    {
        var n = Normalize(v);
        if (n.Revision > 0) return n.ToString(4);
        return n.Build > 0 ? n.ToString(3) : n.ToString(2);
    }

    public static UpdateRelease? Parse(string json, string assetKey)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("version", out var v) || ParseVersion(v.GetString()) is not { } version) return null;
            if (!root.TryGetProperty(assetKey, out var asset) || asset.ValueKind != JsonValueKind.Object) return null;
            if (!asset.TryGetProperty("url", out var u) || !Uri.TryCreate(u.GetString(), UriKind.Absolute, out var url)) return null;
            if (!IsAllowed(url)) return null;
            if (!asset.TryGetProperty("sha256", out var s) || s.GetString() is not { } sha || !IsSha256(sha)) return null;
            var notes = root.TryGetProperty("notes", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
            return new UpdateRelease(version, Label(version), notes.Trim(), new UpdateAsset(url, sha.ToLowerInvariant()));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    public static bool IsAllowed(Uri url) =>
        url.Scheme == Uri.UriSchemeHttps || (url.Scheme == Uri.UriSchemeHttp && url.IsLoopback);

    public static bool IsSha256(string text) =>
        text.Length == 64 && text.All(char.IsAsciiHexDigit);

    public static bool Matches(Stream stream, string sha256)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(stream));
        return string.Equals(hash, sha256, StringComparison.OrdinalIgnoreCase);
    }
}

public static class SelfReplace
{
    public static string OldPath(string current) => current + ".old";

    public static void Swap(string current, string downloaded)
    {
        var old = OldPath(current);
        if (File.Exists(old)) File.Delete(old);
        File.Move(current, old);
        try
        {
            File.Move(downloaded, current);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            File.Move(old, current);
            throw;
        }
    }

    public static void CleanUp(string current)
    {
        try
        {
            var old = OldPath(current);
            if (File.Exists(old)) File.Delete(old);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
