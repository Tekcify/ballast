using System.Runtime.CompilerServices;
using System.Xml.Linq;

namespace Ballast.Core.Tests;

public sealed class ResourceKeyTests
{
    private static readonly XName Key = XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml");

    private static string App([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "Ballast"));

    private static List<string> Keys(string file) =>
        XDocument.Load(Path.Combine(App(), file)).Descendants()
            .Select(e => e.Attribute(Key)?.Value)
            .OfType<string>()
            .ToList();

    [Theory]
    [InlineData("UI/Themes/Dark.xaml")]
    [InlineData("UI/Themes/Light.xaml")]
    public void ThemeColoursAreNotShadowedByAppStyles(string theme) =>
        Assert.Empty(Keys("App.xaml").Intersect(Keys(theme)));

    [Fact]
    public void AppResourceKeysAreUnique() =>
        Assert.Empty(Keys("App.xaml").GroupBy(k => k).Where(g => g.Count() > 1).Select(g => g.Key));
}
