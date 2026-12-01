using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;

namespace Ballast.UI;

public sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly MonitorViewModel _monitor;
    private readonly Forms.ToolStripMenuItem _update;
    private readonly Forms.ToolStripSeparator _updateSeparator;
    private bool _announcing;
    private (int Percent, Pressure Pressure, bool Light, TrayStyle Style, int Points) _drawn = (-1, Pressure.Normal, false, TrayStyle.Gauge, 0);

    public TrayIcon(MonitorViewModel monitor)
    {
        _monitor = monitor;
        _icon = new Forms.NotifyIcon { Text = "Ballast", Visible = true };

        var menu = new Forms.ContextMenuStrip();
        _update = new Forms.ToolStripMenuItem("Update Ballast", null, (_, _) => UpdateRequested?.Invoke()) { Visible = false };
        _updateSeparator = new Forms.ToolStripSeparator { Visible = false };
        menu.Items.Add(_update);
        menu.Items.Add(_updateSeparator);
        menu.Items.Add("Open Ballast", null, (_, _) => OpenRequested?.Invoke(Pane.Memory));
        menu.Items.Add("Storage", null, (_, _) => OpenRequested?.Invoke(Pane.Storage));
        menu.Items.Add("Settings", null, (_, _) => OpenRequested?.Invoke(Pane.Settings));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit Ballast", null, (_, _) => QuitRequested?.Invoke());
        _icon.ContextMenuStrip = menu;
        _icon.BalloonTipClicked += (_, _) =>
        {
            OpenRequested?.Invoke(_announcing ? Pane.Settings : Pane.Memory);
            _announcing = false;
        };

        _icon.MouseClick += (_, e) =>
        {
            if (e.Button != Forms.MouseButtons.Left) return;
            try
            {
                ToggleRequested?.Invoke();
            }
            catch (Exception ex)
            {
                CrashLog.Write("tray click", ex);
            }
        };

        Update();
    }

    public event Action? ToggleRequested;
    public event Action<Pane>? OpenRequested;
    public event Action? QuitRequested;
    public event Action? UpdateRequested;

    public void ShowUpdate(string? text)
    {
        _update.Visible = text is not null;
        _updateSeparator.Visible = text is not null;
        if (text is not null) _update.Text = text;
    }

    public void Announce(UpdateRelease release)
    {
        var body = string.IsNullOrEmpty(release.Notes)
            ? "Click to see what's new and update."
            : release.Notes + " Click to update.";
        _announcing = true;
        _icon.ShowBalloonTip(10_000, $"Ballast {release.Label} is ready", body, Forms.ToolTipIcon.None);
    }

    public void Welcome() =>
        _icon.ShowBalloonTip(10_000, "Ballast is running",
            "Click its icon near the clock to open it. Look under the ^ arrow if you don't see it.", Forms.ToolTipIcon.None);

    public void Update()
    {
        try
        {
            Redraw();
        }
        catch (Exception ex) when (ex is ExternalException or ArgumentException or OverflowException or InvalidOperationException)
        {
            _drawn = (-1, Pressure.Normal, false, TrayStyle.Gauge, 0);
            CrashLog.Write("tray icon", ex);
        }
    }

    private void Redraw()
    {
        var tip = _monitor.Tooltip;
        _icon.Text = tip.Length > 127 ? tip[..127] : tip;

        var style = _monitor.Settings.TrayStyle;
        var points = _monitor.History.Points;
        var stamp = style == TrayStyle.Graph && points.Count > 0 ? (int)(points[^1].At.Ticks % int.MaxValue) : 0;
        var state = ((int)Math.Round(_monitor.UsedFraction * 100), _monitor.Pressure, Theme.TaskbarIsLight, style, stamp);
        if (state == _drawn) return;
        _drawn = state;

        var size = Math.Max(Forms.SystemInformation.SmallIconSize.Width, 16);
        using var bitmap = style switch
        {
            TrayStyle.Graph when points.Count >= 2 => DrawGraph(size, _monitor.History.Recent(GraphBars), _monitor.Pressure, state.Item3),
            TrayStyle.Percent when _monitor.HasMemory => DrawPercent(size, _monitor.UsedFraction, _monitor.Pressure, state.Item3),
            _ => Draw(size, _monitor.UsedFraction, _monitor.Pressure, state.Item3),
        };
        var handle = bitmap.GetHicon();
        var previous = _icon.Icon;
        using (var icon = Icon.FromHandle(handle))
        {
            _icon.Icon = (Icon)icon.Clone();
        }
        previous?.Dispose();
        DestroyIcon(handle);
    }

    private static Bitmap Draw(int size, double fraction, Pressure pressure, bool lightTaskbar)
    {
        var bitmap = new Bitmap(size, size);
        using var g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        var ink = lightTaskbar ? Color.FromArgb(255, 28, 28, 30) : Color.FromArgb(255, 245, 245, 247);
        var fill = pressure switch
        {
            Pressure.Critical => Color.FromArgb(255, 226, 92, 80),
            Pressure.Warning => Color.FromArgb(255, 232, 145, 60),
            _ => ink,
        };

        var unit = size / 16f;
        var body = new RectangleF(3.5f * unit, 1.5f * unit, 9f * unit, 13f * unit);
        using (var path = Rounded(body, 2.6f * unit))
        using (var pen = new Pen(ink, 1.4f * unit))
        {
            g.DrawPath(pen, path);
        }

        var inner = RectangleF.Inflate(body, -2.1f * unit, -2.1f * unit);
        var level = (float)Math.Clamp(fraction, 0.08, 1);
        var filled = new RectangleF(inner.X, inner.Bottom - inner.Height * level, inner.Width, inner.Height * level);
        using (var path = Rounded(filled, 1.1f * unit))
        using (var brush = new SolidBrush(fill))
        {
            g.FillPath(brush, path);
        }
        return bitmap;
    }

    private const int GraphBars = 8;

    private static Color Ink(bool lightTaskbar) =>
        lightTaskbar ? Color.FromArgb(255, 28, 28, 30) : Color.FromArgb(255, 245, 245, 247);

    private static Color Tint(Pressure pressure, Color ink) => pressure switch
    {
        Pressure.Critical => Color.FromArgb(255, 226, 92, 80),
        Pressure.Warning => Color.FromArgb(255, 232, 145, 60),
        _ => ink,
    };

    private static Bitmap DrawGraph(int size, IReadOnlyList<HistoryPoint> points, Pressure pressure, bool lightTaskbar)
    {
        var bitmap = new Bitmap(size, size);
        using var g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        var color = Tint(pressure, Ink(lightTaskbar));
        var (lower, upper) = MemoryHistory.Range(points);
        var slot = size / (float)GraphBars;
        var width = Math.Max(slot * 0.62f, 1);
        var offset = GraphBars - points.Count;
        for (var i = 0; i < GraphBars; i++)
        {
            var x = i * slot + (slot - width) / 2;
            var present = i >= offset;
            var fraction = present ? Math.Clamp((points[i - offset].UsedFraction - lower) / (upper - lower), 0, 1) : 0;
            var height = present ? Math.Max(size * 0.2f, (size - 2) * (float)fraction) : 1;
            using var brush = new SolidBrush(present ? color : Color.FromArgb(64, color));
            using var path = Rounded(new RectangleF(x, size - 1 - height, width, height), width / 2);
            g.FillPath(brush, path);
        }
        return bitmap;
    }

    private static Bitmap DrawPercent(int size, double fraction, Pressure pressure, bool lightTaskbar)
    {
        var bitmap = new Bitmap(size, size);
        using var g = Graphics.FromImage(bitmap);
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.Transparent);

        var value = Math.Clamp((int)Math.Round(fraction * 100), 0, 99).ToString(System.Globalization.CultureInfo.InvariantCulture);
        using var font = new Font("Segoe UI", size * 0.62f, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);
        using var brush = new SolidBrush(Tint(pressure, Ink(lightTaskbar)));
        using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(value, font, brush, new RectangleF(-1, 0, size + 2, size), format);
        return bitmap;
    }

    private static GraphicsPath Rounded(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        var d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        if (d <= 0.5f)
        {
            path.AddRectangle(r);
            return path;
        }
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint handle);
}
