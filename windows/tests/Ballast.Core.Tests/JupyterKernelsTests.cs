namespace Ballast.Core.Tests;

public class JupyterKernelsTests
{
    private static readonly JupyterServer Server = new("http://localhost:8888/", "abc", 42);
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(2_000_000_000);

    private static JupyterKernel Kernel(string id, string state = "idle", int connections = 0, double minutesAgo = 0) =>
        new(id, "python3", Now.AddMinutes(-minutesAgo).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"), state, connections);

    [Fact]
    public void TheTokenOnlyGoesToThisMachine()
    {
        Assert.True(JupyterKernels.IsLocal("http://localhost:8888/"));
        Assert.True(JupyterKernels.IsLocal("http://127.0.0.1:8890/lab/"));
        Assert.True(JupyterKernels.IsLocal("http://[::1]:8888/"));
        Assert.False(JupyterKernels.IsLocal("http://192.168.1.4:8888/"));
        Assert.False(JupyterKernels.IsLocal("https://hub.example.com/user/me/"));
        Assert.False(JupyterKernels.IsLocal("http://localhost.example.com/"));
        Assert.False(JupyterKernels.IsLocal("http://localhost@evil.example.com/"));
        Assert.False(JupyterKernels.IsLocal("file:///C:/localhost"));
        Assert.False(JupyterKernels.IsLocal("not a url"));
    }

    [Fact]
    public void RequestsCarryTheTokenAndRefuseOtherMachines()
    {
        using var list = JupyterKernels.Request(new JupyterServer("http://127.0.0.1:8890/lab", "t", null), "api/kernels", HttpMethod.Get);
        Assert.Equal("http://127.0.0.1:8890/lab/api/kernels", list.RequestUri!.AbsoluteUri);
        Assert.Equal("token t", list.Headers.Authorization!.ToString());

        using var noToken = JupyterKernels.Request(new JupyterServer("http://localhost:8888/", "", null), "api/kernels/k1", HttpMethod.Delete);
        Assert.Null(noToken.Headers.Authorization);

        Assert.Throws<InvalidOperationException>(() => JupyterKernels.Request(new JupyterServer("http://10.0.0.5:8888/", "t", null), "api/kernels", HttpMethod.Get));
        Assert.Throws<InvalidOperationException>(() => JupyterKernels.Request(Server, "//evil.example.com/api/kernels", HttpMethod.Get));
    }

    [Fact]
    public void OnlyIdleKernelsWithNoNotebookOpenForHalfAnHourCount()
    {
        var kernels = new[]
        {
            Kernel("old", minutesAgo: 45),
            Kernel("recent", minutesAgo: 5),
            Kernel("busy", state: "busy", minutesAgo: 90),
            Kernel("watched", connections: 1, minutesAgo: 90),
            new JupyterKernel("undated", "python3", null, "idle", 0),
        };
        var idle = JupyterKernels.Idle(kernels, Server, Now);
        Assert.Equal(["old"], idle.Select(i => i.Kernel.Id));
        Assert.True(Math.Abs(idle[0].IdleFor.TotalSeconds - 45 * 60) < 1);
        Assert.Equal("http://localhost:8888/old", idle[0].Id);
    }

    [Fact]
    public void JupytersTimestampsParseWithOrWithoutFractions()
    {
        Assert.NotNull(JupyterKernels.ParseDate("2026-12-07T10:15:30.123456Z"));
        Assert.NotNull(JupyterKernels.ParseDate("2026-12-07T10:15:30.123Z"));
        Assert.NotNull(JupyterKernels.ParseDate("2026-12-07T10:15:30Z"));
        Assert.NotNull(JupyterKernels.ParseDate("2026-12-07T10:15:30.123456+00:00"));
        Assert.Null(JupyterKernels.ParseDate("yesterday"));
        Assert.Equal(new DateTimeOffset(2026, 12, 7, 9, 15, 30, TimeSpan.Zero), JupyterKernels.ParseDate("2026-12-07T10:15:30+01:00"));
    }

    [Fact]
    public void KernelsDecodeFromTheServersJson()
    {
        const string json = """[{"id":"k1","name":"python3","last_activity":"2026-12-07T10:15:30.123456Z","execution_state":"idle","connections":0}]""";
        var kernels = JupyterKernels.ParseKernels(json);
        Assert.Equal("idle", kernels[0].ExecutionState);
        Assert.Equal(0, kernels[0].Connections);
        Assert.Equal("2026-12-07T10:15:30.123456Z", kernels[0].LastActivity);
    }

    [Fact]
    public void RuntimeFoldersPreferJupytersOwnVariables()
    {
        var env = new Dictionary<string, string> { ["JUPYTER_RUNTIME_DIR"] = @"D:\rt", ["JUPYTER_DATA_DIR"] = @"D:\data" };
        var folders = JupyterKernels.RuntimeFolders(@"C:\Users\me\AppData\Roaming", name => env.GetValueOrDefault(name));
        Assert.Equal(3, folders.Count);
        Assert.Equal(@"D:\rt", folders[0]);
        Assert.Equal(Path.Combine(@"D:\data", "runtime"), folders[1]);
        Assert.Equal(Path.Combine(@"C:\Users\me\AppData\Roaming", "jupyter", "runtime"), folders[2]);

        Assert.Single(JupyterKernels.RuntimeFolders("roaming", _ => null));
    }

    [Fact]
    public void ServersComeFromRuntimeFilesOfRunningLocalServersOnly()
    {
        var runtime = Directory.CreateTempSubdirectory("ballast-jupyter-").FullName;
        try
        {
            var files = new Dictionary<string, string>
            {
                ["jpserver-100.json"] = """{"url":"http://localhost:8888/","token":"t1","pid":100}""",
                ["jpserver-200.json"] = """{"url":"http://localhost:8889/","token":"t2","pid":200}""",
                ["jpserver-300.json"] = """{"url":"http://10.0.0.5:8888/","token":"t3","pid":300}""",
                ["kernel-abc.json"] = """{"key":"secret"}""",
                ["jpserver-400.json"] = "not json",
            };
            foreach (var (name, body) in files) File.WriteAllText(Path.Combine(runtime, name), body);

            var found = JupyterKernels.Servers([runtime, Path.Combine(runtime, "missing")], pid => pid != 200);
            Assert.Equal(["http://localhost:8888/"], found.Select(s => s.Url));
            Assert.Equal("t1", found[0].Token);
        }
        finally
        {
            Directory.Delete(runtime, recursive: true);
        }
    }
}
