using System.Text;
using System.Windows;
using Ballast.Platform;
using Ballast.UI;

namespace Ballast;

internal static class Diagnostics
{
    public static async Task<int> RunAsync(string mode, Application app)
    {
        Native.AttachConsole(-1);
        var output = new StringBuilder();
        var code = 0;

        try
        {
            switch (mode)
            {
                case "snapshot":
                    await Snapshot(output);
                    break;
                case "scan":
                    await Scan(output);
                    break;
                case "headsup":
                    await HeadsUp(output);
                    break;
                case "ui":
                    code = await Ui(output, app);
                    break;
                case "quit":
                    code = await Quit(output);
                    break;
                default:
                    output.AppendLine($"Unknown mode '{mode}'. Use snapshot, scan, headsup, quit or ui.");
                    code = 2;
                    break;
            }
        }
        catch (Exception ex)
        {
            output.AppendLine("Failed: " + ex);
            code = 1;
        }

        Console.Out.Write(output.ToString());
        Console.Out.Flush();
        var report = Environment.GetEnvironmentVariable("BALLAST_DIAGNOSTIC_OUT");
        if (!string.IsNullOrEmpty(report)) await File.WriteAllTextAsync(report, output.ToString());
        return code;
    }

    private static async Task Snapshot(StringBuilder o)
    {
        var scratch = Path.Combine(Path.GetTempPath(), "ballast-diagnostic-" + Guid.NewGuid().ToString("N"));
        var monitor = new MonitorViewModel(new Settings(), new Ledger(scratch));
        await monitor.SampleAsync();
        await Task.Delay(1500);
        await monitor.SampleAsync();

        var m = monitor.Memory ?? throw new InvalidOperationException("no memory sample");
        o.AppendLine($"Memory   {Fmt.Bytes(m.UsedBytes)} of {Fmt.Bytes(m.TotalBytes)} in use ({Fmt.Percent(m.UsedFraction)}), pressure {m.Pressure.Label()}");
        o.AppendLine($"         apps {Fmt.Bytes(m.AppBytes)}, kernel {Fmt.Bytes(m.KernelBytes)}, compressed {Fmt.Bytes(m.CompressedBytes)}, cached {Fmt.Bytes(m.CachedBytes)}");
        o.AppendLine($"Commit   {Fmt.Bytes(m.CommitBytes)} of {Fmt.Bytes(m.CommitLimitBytes)} ({Fmt.Percent(m.CommitFraction)}), low memory signal {(m.LowMemorySignaled ? "on" : "off")}");
        if (monitor.Disk is { } d) o.AppendLine($"Disk     {Fmt.Bytes(d.AvailableBytes)} free of {Fmt.Bytes(d.TotalBytes)}");
        o.AppendLine($"History  {monitor.History.Points.Count} points over {Fmt.Duration(monitor.History.Span)}, journal {monitor.Journal.Episodes.Count} episodes");
        o.AppendLine($"Vitals   {string.Join(", ", monitor.Vitals.Select(v => $"{v.Label} {v.Value}"))}");
        // Churn and load need 30 seconds of samples; this shows the counters behind them can be read.
        o.AppendLine(Probes.Counters(DateTime.UtcNow, 0) is { } c
            ? $"Counters hard-fault page reads {c.PageReads} ({c.PageSize} B pages), idle {c.Idle}, busy {c.Busy}; {Fmt.Plural(monitor.SpikeCount, "saved snapshot")}"
            : "Counters not readable");
        o.AppendLine();
        o.AppendLine("Top apps");
        foreach (var g in monitor.AllGroups.Take(12))
        {
            var flags = new List<string>();
            if (g.IsRunningApp) flags.Add("window");
            if (g.IsFrontmost) flags.Add("front");
            if (g.IsHidden) flags.Add("minimized");
            if (Grouping.IsEssential(g)) flags.Add("system");
            o.AppendLine($"  {Fmt.Bytes(g.MemoryBytes),8}  {g.CpuPercent,5:0.0}%  {g.Name} ({g.ProcessCount}) {string.Join(",", flags)}");
        }
        o.AppendLine();
        o.AppendLine("Advice");
        if (monitor.Advice.Count == 0) o.AppendLine("  nothing, you're chillin");
        foreach (var a in monitor.Advice) o.AppendLine($"  {a.Headline}: {a.Detail}");
    }

    private static async Task Scan(StringBuilder o)
    {
        var system = new StorageSystem();
        var deep = Environment.GetEnvironmentVariable("BALLAST_DEEP") == "1";
        var items = new List<CleanupItem>();
        var started = DateTime.UtcNow;
        await new StorageScanner(Probes.Folders, system).ScanAsync(
            deep, _ => { }, found => { lock (items) items.AddRange(found); }, CancellationToken.None);

        var guard = new DeletionGuard(Probes.Folders.Home, CleanupTarget.All(Probes.Folders, true), system.IsLink);
        var now = DateTime.UtcNow;
        o.AppendLine($"Scanned in {Fmt.Duration(now - started)}. Dry run, nothing was deleted.");
        foreach (var item in items.OrderByDescending(i => i.SizeBytes))
        {
            var pick = item.IsSmartPick(now) ? "pick" : "    ";
            var guardNote = item.IsRecycleBin || !item.Risk.IsSelectable() ? "" : guard.Rejection(item.Path) is { } r ? $" [guard: {r}]" : "";
            var held = item.HeldBy is { } h ? $" [held by {h}]" : "";
            o.AppendLine($"  {pick} {Fmt.Bytes(item.SizeBytes),8}  {item.Risk.Label(),-8} {item.Title}  {item.Path}{held}{guardNote}");
        }
        var picked = items.Where(i => i.IsSmartPick(now)).Aggregate(0UL, (s, i) => s + i.SizeBytes);
        o.AppendLine($"Smart pick would clear {Fmt.Bytes(picked)} of {Fmt.Bytes(items.Aggregate(0UL, (s, i) => s + i.SizeBytes))} found.");
    }

    /// <summary>
    /// Quits throwaway console processes to check the quitter end to end: a
    /// windowless console tool should stop on Ctrl+C without being forced, and
    /// a pid paired with the wrong start time must be left alone.
    /// </summary>
    private static async Task<int> Quit(StringBuilder o)
    {
        var failures = 0;

        // Children inherit "ignore Ctrl+C", so start the test tools before this
        // process ignores it for itself.
        using var signalled = StartConsoleTool();
        using var gentle = StartConsoleTool();
        Native.SetConsoleCtrlHandler(0, true);

        var sent = await ConsoleInterrupt.SendAsync(signalled.Id);
        var stoppedBySignal = signalled.WaitForExit(5000);
        o.AppendLine($"Ctrl+C reaches a windowless console tool: {(sent && stoppedBySignal ? "ok" : "FAILED")} (sent {sent}, stopped {stoppedBySignal})");
        if (!sent || !stoppedBySignal) failures++;
        if (!signalled.HasExited) signalled.Kill();

        var target = ProcessIdentity.Of(gentle.Id) ?? throw new InvalidOperationException("test process vanished");
        var outcome = await Quitter.QuitAsync("ping", [target], TimeSpan.FromSeconds(6));
        var stopped = gentle.WaitForExit(5000);
        var gentleOk = stopped && !outcome.Forced && outcome.StillRunning == 0;
        o.AppendLine($"Quitting it stops it without forcing: {(gentleOk ? "ok" : "FAILED")} ({outcome.Summary})");
        if (!gentleOk) failures++;
        if (!gentle.HasExited) gentle.Kill();

        using (var bystander = StartConsoleTool())
        {
            var real = ProcessIdentity.Of(bystander.Id) ?? throw new InvalidOperationException("test process vanished");
            var stale = real with { StartedAtUtc = real.StartedAtUtc.AddMinutes(-5) };
            await Quitter.QuitAsync("ping", [stale], TimeSpan.FromSeconds(1));
            var ok = !bystander.HasExited;
            o.AppendLine($"Reused pid is left alone: {(ok ? "ok" : "FAILED")}");
            if (!ok) failures++;
            if (!bystander.HasExited) bystander.Kill();
        }

        return failures == 0 ? 0 : 1;
    }

    private static System.Diagnostics.Process StartConsoleTool()
    {
        var start = new System.Diagnostics.ProcessStartInfo("ping.exe", "-n 120 127.0.0.1")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        var process = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("couldn't start ping");
        Thread.Sleep(500);
        return process;
    }

    private static async Task<int> Ui(StringBuilder o, Application app)
    {
        var shots = Environment.GetEnvironmentVariable("BALLAST_DIAGNOSTIC_SHOTS");
        var scratch = Path.Combine(Path.GetTempPath(), "ballast-diagnostic-" + Guid.NewGuid().ToString("N"));
        var monitor = new MonitorViewModel(new Settings { AutoScanEnabled = false, CheckForUpdates = false }, new Ledger(scratch));
        var failures = 0;
        await monitor.SampleAsync();

        async Task Check(string name, Func<Window?> show)
        {
            var before = CrashLog.Written;
            try
            {
                var window = show();
                await Task.Delay(2500);
                window?.UpdateLayout();
                var ok = CrashLog.Written == before && (window is null || (window.IsVisible && window.ActualHeight > 100));
                o.AppendLine($"{name}: {(ok ? "ok" : "FAILED")}");
                if (!ok) failures++;
                if (window is not null && !string.IsNullOrEmpty(shots)) Capture(window, Path.Combine(shots, name + ".png"));
            }
            catch (Exception ex)
            {
                o.AppendLine($"{name}: FAILED {ex}");
                failures++;
            }
        }

        monitor.Storage.Preview(
        [
            Sample("clackboard", "target", Risk.ReportOnly, 21, "Inside Documents."),
            Sample("sureCoverWholesaleMarketplace", "admin\\.next", Risk.ReportOnly, 5, "Kept.", "bash"),
            Sample("teslazone", ".next", Risk.Review, 4, "Rebuilt on the next build."),
            Sample("npm", "_cacache", Risk.Safe, 2, "Packages download again when needed."),
        ]);

        var panel = new PanelWindow(monitor);
        foreach (var pane in Enum.GetValues<Pane>())
        {
            await Check("panel-" + pane.ToString().ToLowerInvariant(), () =>
            {
                panel.Open(pane);
                return panel;
            });
        }
        panel.HideNow();

        await Check("storage-manager", () =>
        {
            StorageWindow.Open(monitor.Storage);
            return app.Windows.OfType<StorageWindow>().FirstOrDefault();
        });

        monitor.FakePressure(Pressure.Warning);
        await monitor.SampleAsync();
        var headsUp = new HeadsUpWindow(monitor);
        await Check("heads-up", () =>
        {
            headsUp.ShowFor(TimeSpan.FromSeconds(10));
            return headsUp;
        });

        var setup = new SetupWindow(updating: false);
        await Check("setup", () =>
        {
            setup.Show();
            return setup;
        });

        await Check("tray", () =>
        {
            using var tray = new TrayIcon(monitor);
            foreach (var style in Enum.GetValues<TrayStyle>())
            {
                monitor.Settings.TrayStyle = style;
                tray.Update();
            }
            return null;
        });

        try
        {
            await Updater.CheckAsync(CancellationToken.None);
            o.AppendLine($"update-check: ok, running {UpdateFeed.Label(Updater.Current)}");
        }
        catch (Exception ex)
        {
            o.AppendLine($"update-check: FAILED {ex}");
            failures++;
        }

        return failures == 0 ? 0 : 1;
    }

    private static CleanupItem Sample(string project, string leaf, Risk risk, ulong gigabytes, string reason, string? holder = null) => new()
    {
        Path = Path.Combine(Probes.Home, "Documents", project, leaf),
        Title = $"Documents/{project} · {leaf}",
        Category = "Next.js",
        Risk = risk,
        Reason = reason,
        SizeBytes = gigabytes << 30,
        HeldBy = holder,
        Group = StorageGroup.Builds,
    };

    private static void Capture(Window window, string path)
    {
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(window);
        var width = (int)Math.Ceiling(window.ActualWidth * dpi.DpiScaleX);
        var height = (int)Math.Ceiling(window.ActualHeight * dpi.DpiScaleY);
        if (width <= 0 || height <= 0) return;
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
            width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var file = File.Create(path);
        encoder.Save(file);
    }

    private static async Task HeadsUp(StringBuilder o)
    {
        var scratch = Path.Combine(Path.GetTempPath(), "ballast-diagnostic-" + Guid.NewGuid().ToString("N"));
        var monitor = new MonitorViewModel(new Settings(), new Ledger(scratch));
        monitor.FakePressure(Pressure.Warning);
        await monitor.SampleAsync();
        var window = new HeadsUpWindow(monitor);
        window.ShowFor(TimeSpan.FromSeconds(12));
        o.AppendLine($"Heads-up shown with faked pressure: {window.IsAlertVisible}");
        await Task.Delay(TimeSpan.FromSeconds(12));
        window.Close(dismissed: false);
    }
}
