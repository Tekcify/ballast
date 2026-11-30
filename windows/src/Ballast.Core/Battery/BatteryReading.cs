namespace Ballast.Core;

public enum BatteryState
{
    Charging,
    Full,
    PluggedIn,
    OnBattery,
}

public sealed record BatteryReading(
    int Percent,
    bool IsCharging,
    bool IsPluggedIn,
    int? MinutesRemaining = null,
    int? CycleCount = null,
    int? FullChargeMilliwattHours = null,
    int? DesignMilliwattHours = null,
    double? Watts = null,
    double? Volts = null)
{
    public BatteryState State =>
        IsPluggedIn && Percent >= 100 ? BatteryState.Full
        : IsCharging ? BatteryState.Charging
        : IsPluggedIn ? BatteryState.PluggedIn
        : BatteryState.OnBattery;

    public int? HealthPercent =>
        FullChargeMilliwattHours is > 0 and var full && DesignMilliwattHours is > 0 and var design
            ? Math.Min(full * 100 / design, 100)
            : null;

    public bool NeedsService => HealthPercent is < 80;

    /// Builds a reading from GetSystemPowerStatus. Returns null for a desktop (no battery) or an unknown level.
    public static BatteryReading? FromPowerStatus(byte acLine, byte flag, byte percent, int lifeSeconds)
    {
        const byte noBattery = 128;
        const byte charging = 8;
        const byte unknown = 255;
        if ((flag & noBattery) != 0 || flag == unknown || percent > 100) return null;
        var minutes = lifeSeconds > 0 && lifeSeconds < 360_000 ? lifeSeconds / 60 : (int?)null;
        return new BatteryReading(percent, (flag & charging) != 0, acLine == 1, minutes);
    }
}

/// A few hours of charge, one point a minute, kept in memory only.
public sealed class BatteryHistory
{
    public const int Capacity = 240;

    public sealed record Point(DateTime At, int Percent, bool Charging);

    private readonly List<Point> _points = [];

    public IReadOnlyList<Point> Points => _points;

    public void Record(BatteryReading reading, DateTime at)
    {
        if (_points.Count > 0 && (at - _points[^1].At).TotalSeconds < 60) return;
        _points.Add(new Point(at, reading.Percent, reading.IsCharging));
        if (_points.Count > Capacity) _points.RemoveRange(0, _points.Count - Capacity);
    }
}
