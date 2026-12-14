namespace Ballast.Core.Tests;

public class WindowTitlesTests
{
    [Fact]
    public void ATitleNamesTheProjectOnlyAsAWholePart()
    {
        Assert.True(WindowTitles.Names("app.ts — shop — Visual Studio Code", "shop"));
        Assert.True(WindowTitles.Names("shop — Cursor", "shop"));
        Assert.True(WindowTitles.Names("README.md - shop - Visual Studio Code", "shop"));
        Assert.True(WindowTitles.Names("● main.py — data tools — Visual Studio Code", "data tools"));
        Assert.False(WindowTitles.Names("app.ts — shopfront — Visual Studio Code", "shop"));
        Assert.False(WindowTitles.Names("shop.md — notes — Visual Studio Code", "shop"));
        Assert.False(WindowTitles.Names("Visual Studio Code", ""));
    }

    [Fact]
    public void OneMatchingWindowIsPickedAndNoneOrSeveralPickNothing()
    {
        (int, string)[] windows =
        [
            (1, "app.ts - shop - Visual Studio Code"),
            (2, "notes - Visual Studio Code"),
            (3, "index.ts - api - Visual Studio Code"),
            (4, "main.go - api - Visual Studio Code"),
        ];

        Assert.Equal(WindowMatch.One, WindowTitles.Pick(windows, "shop", out var shop));
        Assert.Equal(1, shop);
        Assert.Equal(WindowMatch.None, WindowTitles.Pick(windows, "blog", out var blog));
        Assert.Equal(0, blog);
        Assert.Equal(WindowMatch.Several, WindowTitles.Pick(windows, "api", out var api));
        Assert.Equal(0, api);
    }
}
