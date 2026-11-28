using System.Text.Json;

namespace Ballast.Core;

public sealed record HistoryPoint(DateTime At, double UsedFraction, Pressure Pressure, double CommitFraction, double? Cpu);

public sealed class MemoryHistory
{
    private readonly List<HistoryPoint> _points = [];

    public MemoryHistory(int capacity = 240)
    {
        Capacity = Math.Max(capacity, 2);
    }

    public int Capacity { get; }

    public IReadOnlyList<HistoryPoint> Points => _points;

    public void Record(HistoryPoint point)
    {
        if (_points.Count > 0 && point.At <= _points[^1].At) return;
        _points.Add(point);
        if (_points.Count > Capacity) _points.RemoveRange(0, _points.Count - Capacity);
    }

    public TimeSpan Span => _points.Count < 2 ? TimeSpan.Zero : _points[^1].At - _points[0].At;

    public HistoryPoint? Peak => _points.Count == 0 ? null : _points.MaxBy(p => p.UsedFraction);

    public bool IsChartable => _points.Count >= 3 && Span.TotalSeconds >= 20;

    public IReadOnlyList<HistoryPoint> Recent(int count) => _points.Skip(Math.Max(_points.Count - count, 0)).ToArray();

    public static (double Lower, double Upper) Range(IReadOnlyList<HistoryPoint> points)
    {
        var low = points.Count == 0 ? 0 : points.Min(p => p.UsedFraction);
        var high = points.Count == 0 ? 1 : points.Max(p => p.UsedFraction);
        var pad = Math.Max((high - low) * 0.25, 0.02);
        var lower = Math.Max(low - pad, 0);
        var upper = Math.Min(high + pad, 1);
        if (upper - lower < 0.2)
        {
            var middle = (upper + lower) / 2;
            lower = Math.Max(middle - 0.1, 0);
            upper = Math.Min(lower + 0.2, 1);
            lower = upper - 0.2;
        }
        return (lower, upper);
    }
}

public sealed record Culprit(string Name, string? ExecutablePath, ulong Bytes);

public sealed record PressureEpisode
{
    public DateTime Start { get; init; }
    public DateTime? End { get; init; }
    public Pressure Peak { get; init; }
    public double PeakUsedFraction { get; init; }
    public IReadOnlyList<Culprit> Culprits { get; init; } = [];
    public DateTime? LastSeen { get; init; }

    public bool IsCritical => Peak >= Pressure.Critical;

    public TimeSpan Duration(DateTime now) => (End ?? now) - Start;

    public bool SameAs(PressureEpisode other) =>
        Start == other.Start && End == other.End && Peak == other.Peak
        && PeakUsedFraction.Equals(other.PeakUsedFraction) && LastSeen == other.LastSeen
        && Culprits.SequenceEqual(other.Culprits);
}

public sealed record PressureSummary(int Count, int Critical, TimeSpan Total, string? UsualSuspect, int SuspectCount);

public sealed class PressureJournal
{
    private readonly List<PressureEpisode> _episodes;

    public PressureJournal(IEnumerable<PressureEpisode>? episodes = null, TimeSpan? mergeGap = null, int keep = 120)
    {
        _episodes = (episodes ?? []).OrderBy(e => e.Start).ToList();
        MergeGap = mergeGap ?? TimeSpan.FromSeconds(120);
        Keep = keep;
    }

    public TimeSpan MergeGap { get; }
    public int Keep { get; }
    public IReadOnlyList<PressureEpisode> Episodes => _episodes;

    public PressureEpisode? Open => _episodes.Count > 0 && _episodes[^1].End is null ? _episodes[^1] : null;

    public bool Observe(Pressure pressure, double usedFraction, IReadOnlyList<Culprit> culprits, DateTime now)
    {
        if (pressure == Pressure.Normal)
        {
            if (Open is not { } open) return false;
            _episodes[^1] = open with { End = now };
            return true;
        }

        if (_episodes.Count > 0)
        {
            var last = _episodes[^1];
            if (last.End is null || now - last.End.Value <= MergeGap)
            {
                var worse = pressure > last.Peak || (pressure == last.Peak && usedFraction > last.PeakUsedFraction);
                var updated = last with { End = null, LastSeen = now };
                if (worse)
                {
                    updated = updated with
                    {
                        Peak = pressure > last.Peak ? pressure : last.Peak,
                        PeakUsedFraction = usedFraction,
                        Culprits = culprits.Count > 0 ? culprits.ToArray() : last.Culprits,
                    };
                }
                _episodes[^1] = updated;
                return worse;
            }
        }

        _episodes.Add(new PressureEpisode
        {
            Start = now,
            Peak = pressure,
            PeakUsedFraction = usedFraction,
            Culprits = culprits.ToArray(),
            LastSeen = now,
        });
        if (_episodes.Count > Keep) _episodes.RemoveRange(0, _episodes.Count - Keep);
        return true;
    }

    public void CloseDangling()
    {
        if (Open is not { } open) return;
        _episodes[^1] = open with { End = open.LastSeen ?? open.Start };
    }

    public PressureSummary? Summary(DateTime since, DateTime now)
    {
        var recent = _episodes.Where(e => (e.End ?? now) >= since).ToList();
        if (recent.Count == 0) return null;
        var tally = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var episode in recent)
        {
            if (episode.Culprits.Count > 0)
            {
                var name = episode.Culprits[0].Name;
                tally[name] = tally.GetValueOrDefault(name) + 1;
            }
        }
        var suspect = tally
            .OrderByDescending(p => p.Value)
            .ThenBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => (KeyValuePair<string, int>?)p)
            .FirstOrDefault();
        var named = suspect is { } s && (s.Value >= 2 || recent.Count == 1) ? s.Key : null;
        return new PressureSummary(
            recent.Count,
            recent.Count(e => e.IsCritical),
            TimeSpan.FromTicks(recent.Sum(e => e.Duration(now).Ticks)),
            named,
            suspect?.Value ?? 0);
    }
}

public sealed record DiskReading(DateTime At, ulong Available);

public sealed record DiskForecast(double BytesPerDay, double? DaysUntilFull);

public sealed class DiskHistory
{
    private readonly List<DiskReading> _samples;

    public DiskHistory(IEnumerable<DiskReading>? samples = null, TimeSpan? spacing = null, TimeSpan? retention = null)
    {
        _samples = (samples ?? []).OrderBy(s => s.At).ToList();
        Spacing = spacing ?? TimeSpan.FromHours(1);
        Retention = retention ?? TimeSpan.FromDays(30);
    }

    public TimeSpan Spacing { get; }
    public TimeSpan Retention { get; }
    public IReadOnlyList<DiskReading> Samples => _samples;

    public bool Record(ulong available, DateTime now)
    {
        if (_samples.Count > 0 && now - _samples[^1].At < Spacing) return false;
        _samples.Add(new DiskReading(now, available));
        _samples.RemoveAll(s => now - s.At > Retention);
        return true;
    }

    public DiskForecast? Forecast(DateTime now, TimeSpan? window = null, ulong floor = 0)
    {
        var span = window ?? TimeSpan.FromDays(7);
        var recent = _samples.Where(s => now - s.At <= span).ToList();
        if (recent.Count < 4 || recent[^1].At - recent[0].At < TimeSpan.FromHours(36)) return null;

        var first = recent[0].At;
        var xs = recent.Select(s => (s.At - first).TotalDays).ToArray();
        var ys = recent.Select(s => (double)s.Available).ToArray();
        var meanX = xs.Average();
        var meanY = ys.Average();
        double covariance = 0, variance = 0;
        for (var i = 0; i < xs.Length; i++)
        {
            covariance += (xs[i] - meanX) * (ys[i] - meanY);
            variance += (xs[i] - meanX) * (xs[i] - meanX);
        }
        if (variance <= 0) return null;
        var loss = -(covariance / variance);
        if (loss < 256d * 1_048_576) return new DiskForecast(loss, null);
        var headroom = (double)recent[^1].Available - floor;
        return new DiskForecast(loss, headroom > 0 ? headroom / loss : 0);
    }
}

public sealed record Wins
{
    public ulong MemoryBytes { get; init; }
    public ulong DiskBytes { get; init; }
    public int Quits { get; init; }
    public int Cleans { get; init; }
    public DateTime? Since { get; init; }

    public bool IsEmpty => MemoryBytes == 0 && DiskBytes == 0 && Quits == 0 && Cleans == 0;

    public Wins AddQuit(ulong freed, int apps, DateTime now) => this with
    {
        Quits = Quits + Math.Max(apps, 0),
        MemoryBytes = MemoryBytes + freed,
        Since = Since ?? now,
    };

    public Wins AddClean(ulong freed, DateTime now) => freed == 0 ? this : this with
    {
        Cleans = Cleans + 1,
        DiskBytes = DiskBytes + freed,
        Since = Since ?? now,
    };
}

public sealed class Ledger(string folder)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public string Folder { get; } = folder;

    private T? Load<T>(string name) where T : class
    {
        try
        {
            var path = Path.Combine(Folder, name);
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private void Save<T>(string name, T value)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var path = Path.Combine(Folder, name);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(value, Json));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public PressureJournal Journal() => new(Load<List<PressureEpisode>>("pressure-journal.json"));

    public void Save(PressureJournal journal) => Save("pressure-journal.json", journal.Episodes);

    public DiskHistory DiskHistory() => new(Load<List<DiskReading>>("disk-history.json"));

    public void Save(DiskHistory history) => Save("disk-history.json", history.Samples);

    public Wins Wins() => Load<Wins>("wins.json") ?? new Wins();

    public void Save(Wins wins) => Save("wins.json", wins);
}

public static class ForecastText
{
    public static string Line(DiskForecast forecast)
    {
        if (forecast.DaysUntilFull is not { } days)
        {
            return forecast.BytesPerDay <= 0
                ? "Free space is holding steady this week."
                : "Free space is barely moving this week.";
        }
        return $"Losing {Fmt.Bytes(Math.Max(forecast.BytesPerDay, 0))} a day. Full in {Horizon(days)}.";
    }

    public static string Horizon(double days) => days switch
    {
        < 1.5 => "about a day",
        < 14 => $"about {Math.Round(days):0} days",
        < 60 => $"about {Math.Round(days / 7):0} weeks",
        < 365 => $"about {Math.Round(days / 30):0} months",
        _ => "over a year",
    };
}
