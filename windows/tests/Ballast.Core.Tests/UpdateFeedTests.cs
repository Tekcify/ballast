using System.Runtime.InteropServices;
using System.Text;

namespace Ballast.Core.Tests;

public class UpdateFeedTests
{
    private const string Sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static string Feed(string version = "1.1", string url = "https://cdn.tekcify.com/ballast/1.1/Ballast-1.1-windows-x64.exe", string sha = Sha) => $$"""
        {
          "version": "{{version}}",
          "notes": "Tray fixes.",
          "mac": { "url": "https://cdn.tekcify.com/ballast/1.1/Ballast-1.1-mac.dmg", "sha256": "{{Sha}}" },
          "windows-x64": { "url": "{{url}}", "sha256": "{{sha}}" }
        }
        """;

    [Theory]
    [InlineData("1.1", 1, 1, 0)]
    [InlineData("v2.0.3", 2, 0, 3)]
    [InlineData("1.10", 1, 10, 0)]
    [InlineData(" 3 ", 3, 0, 0)]
    [InlineData("1.2-beta", 1, 2, 0)]
    public void ParsesVersions(string text, int major, int minor, int build)
    {
        Assert.Equal(new Version(major, minor, build, 0), UpdateFeed.ParseVersion(text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("beta")]
    [InlineData("1.2.3.4.5")]
    public void RejectsBadVersions(string text) => Assert.Null(UpdateFeed.ParseVersion(text));

    [Fact]
    public void ComparesNumerically()
    {
        Assert.True(UpdateFeed.IsNewer(new Version(1, 10), new Version(1, 9, 0, 0)));
        Assert.True(UpdateFeed.IsNewer(new Version(1, 1), new Version(1, 0, 0, 0)));
        Assert.False(UpdateFeed.IsNewer(new Version(1, 1), new Version(1, 1, 0, 0)));
        Assert.False(UpdateFeed.IsNewer(new Version(1, 0), new Version(1, 1)));
    }

    [Fact]
    public void ReadsThisPlatformsBuild()
    {
        var release = UpdateFeed.Parse(Feed(), "windows-x64");
        Assert.NotNull(release);
        Assert.Equal("1.1", release.Label);
        Assert.Equal("Tray fixes.", release.Notes);
        Assert.Equal(Sha, release.Asset.Sha256);
        Assert.EndsWith("windows-x64.exe", release.Asset.Url.AbsoluteUri);
    }

    [Fact]
    public void MissingPlatformMeansNoUpdate() => Assert.Null(UpdateFeed.Parse(Feed(), "windows-arm64"));

    [Theory]
    [InlineData("http://cdn.tekcify.com/x.exe")]
    [InlineData("file:///C:/x.exe")]
    [InlineData("not a url")]
    public void RefusesUnsafeUrls(string url) => Assert.Null(UpdateFeed.Parse(Feed(url: url), "windows-x64"));

    [Fact]
    public void AllowsPlainHttpOnlyOnThisMachine() =>
        Assert.NotNull(UpdateFeed.Parse(Feed(url: "http://127.0.0.1:8123/b.exe"), "windows-x64"));

    [Fact]
    public void RefusesBadChecksum() => Assert.Null(UpdateFeed.Parse(Feed(sha: "abc"), "windows-x64"));

    [Fact]
    public void RefusesGarbage()
    {
        Assert.Null(UpdateFeed.Parse("<html>", "windows-x64"));
        Assert.Null(UpdateFeed.Parse("[]", "windows-x64"));
        Assert.Null(UpdateFeed.Parse(Feed(version: "soon"), "windows-x64"));
    }

    [Fact]
    public void PicksAssetByArchitecture()
    {
        Assert.Equal("windows-arm64", UpdateFeed.AssetKey(Architecture.Arm64));
        Assert.Equal("windows-x64", UpdateFeed.AssetKey(Architecture.X64));
    }

    [Fact]
    public void ChecksDownloadedBytes()
    {
        var bytes = Encoding.UTF8.GetBytes("ballast");
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        Assert.True(UpdateFeed.Matches(new MemoryStream(bytes), sha));
        Assert.True(UpdateFeed.Matches(new MemoryStream(bytes), sha.ToUpperInvariant()));
        Assert.False(UpdateFeed.Matches(new MemoryStream(Encoding.UTF8.GetBytes("ballasT")), sha));
    }

    [Theory]
    [InlineData(1, 1, 0, 0, "1.1")]
    [InlineData(1, 1, 2, 0, "1.1.2")]
    public void LabelsDropTrailingZeros(int a, int b, int c, int d, string label) =>
        Assert.Equal(label, UpdateFeed.Label(new Version(a, b, c, d)));
}

public class SelfReplaceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ballast-swap-" + Guid.NewGuid().ToString("N"));

    public SelfReplaceTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void SwapsAndKeepsTheOldCopyUntilCleanup()
    {
        var current = Path.Combine(_dir, "Ballast.exe");
        var downloaded = Path.Combine(_dir, "new.exe");
        File.WriteAllText(current, "1.0");
        File.WriteAllText(SelfReplace.OldPath(current), "stale");
        File.WriteAllText(downloaded, "1.1");

        SelfReplace.Swap(current, downloaded);

        Assert.Equal("1.1", File.ReadAllText(current));
        Assert.Equal("1.0", File.ReadAllText(SelfReplace.OldPath(current)));
        Assert.False(File.Exists(downloaded));

        SelfReplace.CleanUp(current);
        Assert.False(File.Exists(SelfReplace.OldPath(current)));
        Assert.True(File.Exists(current));
    }

    [Fact]
    public void PutsTheOldBuildBackWhenTheNewOneIsMissing()
    {
        var current = Path.Combine(_dir, "Ballast.exe");
        File.WriteAllText(current, "1.0");

        Assert.ThrowsAny<IOException>(() => SelfReplace.Swap(current, Path.Combine(_dir, "gone.exe")));

        Assert.Equal("1.0", File.ReadAllText(current));
        Assert.False(File.Exists(SelfReplace.OldPath(current)));
    }
}
