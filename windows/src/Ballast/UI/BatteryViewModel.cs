using System.Collections.ObjectModel;
using System.Windows.Media;
using Ballast.Core;
using Ballast.Platform;

namespace Ballast.UI;

public sealed record StatTileItem(string Label, string Value, string Note, Brush Brush);

public sealed record BusyApp(string Name, string CpuText, System.Windows.Media.ImageSource? Icon);

public sealed class BatteryViewModel : Observable
{
    private readonly BatteryHistory _history = new();
    private BatteryReading? _reading;
    private IReadOnlyList<MeterSegment> _segments = [];
    private IReadOnlyList<StatTileItem> _tiles = [];
    private IReadOnlyList<BusyApp> _busy = [];

    public bool Available => _reading is not null;

    public string PercentText => _reading is { } r ? r.Percent + "%" : "";

    public string Caption
    {
        get
        {
            if (_reading is not { } r) return "";
            var time = r.MinutesRemaining is { } m ? (m < 60 ? $"{m}m" : $"{m / 60}h {m % 60}m") : null;
            return r.State switch
            {
                BatteryState.Full => "fully charged",
                BatteryState.Charging => time is null ? "charging" : $"{time} until full",
                BatteryState.PluggedIn => "on power, not charging",
                _ => time is null ? "on battery" : $"{time} left",
            };
        }
    }

    public IReadOnlyList<MeterSegment> Segments => _segments;

    public IReadOnlyList<StatTileItem> Tiles => _tiles;

    public IReadOnlyList<BusyApp> Busy => _busy;

    public bool HasBusy => _busy.Count > 0;

    public IReadOnlyList<BatteryHistory.Point> Points => _history.Points;

    public bool HasChart => _history.Points.Count > 2;

    public string CapacityText => _reading is { FullChargeMilliwattHours: > 0 and var f, DesignMilliwattHours: > 0 and var d }
        ? $"Holds {f / 1000.0:0.#} Wh now, {d / 1000.0:0.#} Wh when new."
        : "";

    public void Update(BatteryReading? reading, IReadOnlyList<AppGroup> groups, DateTime now)
    {
        _reading = reading;
        if (reading is null)
        {
            _segments = [];
            _tiles = [];
            _busy = [];
            Raise(string.Empty);
            return;
        }

        _history.Record(reading, now);
        var tint = reading.State != BatteryState.OnBattery ? Palette.Positive
            : reading.Percent <= 10 ? Palette.Critical
            : reading.Percent <= 20 ? Palette.Warning
            : Palette.AppMemory;
        _segments = [new MeterSegment(tint, reading.Percent / 100.0)];

        var health = reading.HealthPercent;
        var powerLabel = reading.State == BatteryState.Charging ? "CHARGING AT" : "POWER DRAW";
        _tiles =
        [
            new("HEALTH", health is { } h ? h + "%" : "n/a", reading.NeedsService ? "Service recommended" : "of original capacity",
                reading.NeedsService ? Palette.TextWarning : Palette.TextNeutral),
            new("CYCLES", reading.CycleCount is { } c ? c.ToString() : "n/a", "charge cycles", Palette.TextNeutral),
            new(powerLabel, reading.Watts is { } w ? $"{w:0.0} W" : "n/a", reading.IsPluggedIn ? "adapter connected" : "on battery", Palette.TextNeutral),
            new("VOLTAGE", reading.Volts is { } v ? $"{v:0.00} V" : "n/a", "at the pack", Palette.TextNeutral),
        ];

        _busy = groups
            .Where(g => !Grouping.IsEssential(g) && g.CpuPercent >= 1)
            .OrderByDescending(g => g.CpuPercent)
            .Take(5)
            .Select(g => new BusyApp(g.Name, $"{g.CpuPercent:0}% CPU", IconCache.For(g.ExecutablePath)))
            .ToList();
        Raise(string.Empty);
    }
}
