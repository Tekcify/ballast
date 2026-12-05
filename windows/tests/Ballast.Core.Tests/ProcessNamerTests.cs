using System.Text.Json;

namespace Ballast.Core.Tests;

/// <summary>
/// Checks the namer against shared/naming/samples.json. The Mac app runs the
/// same file, so a process gets the same name on every platform.
/// </summary>
public class ProcessNamerTests
{
    private static readonly JsonDocument Samples =
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "naming-samples.json")));

    public static TheoryData<int> UnixCases()
    {
        var data = new TheoryData<int>();
        for (var i = 0; i < Samples.RootElement.GetProperty("samples").GetArrayLength(); i++) data.Add(i);
        return data;
    }

    public static TheoryData<int> WindowsCases()
    {
        var data = new TheoryData<int>();
        for (var i = 0; i < Samples.RootElement.GetProperty("windows").GetArrayLength(); i++) data.Add(i);
        return data;
    }

    [Fact]
    public void EveryNameGetsItsKind()
    {
        foreach (var sample in Samples.RootElement.GetProperty("kinds").EnumerateArray())
        {
            var name = sample.GetProperty("name").GetString();
            var want = sample.GetProperty("kind").ValueKind == JsonValueKind.Null ? null : sample.GetProperty("kind").GetString();
            Assert.True(want == ToolKind.Of(name), $"{name}: expected {want ?? "null"}, got {ToolKind.Of(name) ?? "null"}");
        }
    }

    [Fact]
    public void LanguageServersSayWhichFilesTheyNeed()
    {
        Assert.Contains(".py", ToolKind.RuleFor("Pylance")!.WorkspaceFiles);
        Assert.Contains(".csproj", ToolKind.RuleFor("Roslyn")!.WorkspaceFiles);
        Assert.Contains("NODE_OPTIONS", ToolKind.RuleFor("Next.js")!.Tip);
        Assert.All(NamingSpec.Default.Rules, r => Assert.False(string.IsNullOrEmpty(r.Kind), $"{r.Name} has no kind"));
    }

    [Theory]
    [MemberData(nameof(UnixCases))]
    public void EverySampleGetsItsName(int index)
    {
        var sample = Samples.RootElement.GetProperty("samples")[index];
        var argv = sample.GetProperty("argv").EnumerateArray().Select(a => a.GetString()!).ToList();
        var name = ProcessNamer.Name(sample.GetProperty("executable").GetString(), argv);
        Assert.True(sample.GetProperty("name").GetString() == name,
            $"{sample.GetProperty("why").GetString()}: expected {sample.GetProperty("name")}, got {name ?? "null"}");
    }

    [Theory]
    [MemberData(nameof(WindowsCases))]
    public void EveryWindowsSampleGetsItsName(int index)
    {
        var sample = Samples.RootElement.GetProperty("windows")[index];
        var argv = ProcessNamer.SplitWindows(sample.GetProperty("commandLine").GetString()!);
        Assert.Equal(sample.GetProperty("name").GetString(), ProcessNamer.Name(sample.GetProperty("executable").GetString(), argv));
    }

    [Fact]
    public void ArgumentsAreReadOnlyForRuntimesAndLaunchers()
    {
        Assert.True(ProcessNamer.WantsArguments("/usr/local/bin/node"));
        Assert.True(ProcessNamer.WantsArguments(@"C:\Python312\python.exe"));
        Assert.True(ProcessNamer.WantsArguments("/opt/homebrew/bin/python3.12"));
        Assert.True(ProcessNamer.WantsArguments("/Users/me/.bun/bin/bun"));
        Assert.False(ProcessNamer.WantsArguments("/opt/homebrew/bin/redis-server"));
        Assert.False(ProcessNamer.WantsArguments(null));
    }

    [Fact]
    public void NoArgumentEverBecomesTheName()
    {
        string[] secrets = ["sk-live-0123456789abcdef", "ghp_0123456789abcdefABCDEF0123456789", "hunter2"];
        foreach (var secret in secrets)
        {
            foreach (var argv in new[]
            {
                new[] { "node", "/Users/me/app/dist/index.js", $"--token={secret}" },
                new[] { "node", "/Users/me/app/dist/index.js", "--api-key", secret },
                new[] { $"npm exec some-mcp@latest --token={secret}" },
                new[] { "python3", "-m", "uvicorn", "--key", secret },
            })
            {
                var name = ProcessNamer.Name("/usr/local/bin/node", argv) ?? "";
                Assert.DoesNotContain(secret, name);
            }
        }
    }

    [Theory]
    [InlineData("chrome-devtools-mcp", true)]
    [InlineData("@modelcontextprotocol/server-filesystem", true)]
    [InlineData("pnpm start:dev", true)]
    [InlineData("", false)]
    [InlineData("--token=abc", false)]
    [InlineData("sk0123456789abcdefABCDEF0123", false)]
    [InlineData("a\u0007b", false)]
    public void OnlyNameShapedResultsAreKept(string name, bool plausible) =>
        Assert.Equal(plausible, ProcessNamer.Plausible(name));

    [Theory]
    [InlineData("\"C:\\Program Files\\x.exe\" a b", new[] { "C:\\Program Files\\x.exe", "a", "b" })]
    [InlineData("x.exe \"a b\" c", new[] { "x.exe", "a b", "c" })]
    [InlineData("x.exe a\\\\\"b c\"", new[] { "x.exe", "a\\b c" })]
    [InlineData("x.exe a\\\"b", new[] { "x.exe", "a\"b" })]
    [InlineData("x.exe C:\\dir\\ end", new[] { "x.exe", "C:\\dir\\", "end" })]
    [InlineData("  x.exe   ", new[] { "x.exe" })]
    public void WindowsCommandLinesSplitLikeWindows(string line, string[] expected) =>
        Assert.Equal(expected, ProcessNamer.SplitWindows(line));

    [Fact]
    public void TheBundledSheetIsTheSharedOne()
    {
        var shared = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../shared/naming/process-names.json"));
        using var stream = typeof(NamingSpec).Assembly.GetManifestResourceStream(NamingSpec.ResourceName)!;
        Assert.Equal(File.ReadAllText(shared), new StreamReader(stream).ReadToEnd());
    }

    [Theory]
    [InlineData("""{"rules":[{"name":"","executables":["x"]}]}""", "no name")]
    [InlineData("""{"rules":[{"name":"X"}]}""", "matches nothing")]
    public void ASheetWithABrokenRuleIsRefused(string json, string reason) =>
        Assert.Contains(reason, Assert.Throws<InvalidDataException>(() => NamingSpec.Parse(json)).Message);
}
