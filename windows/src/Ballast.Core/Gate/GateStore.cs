using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Ballast.Core;

/// <summary>A job holding a gate slot.</summary>
public sealed record SlotHolder(int Slot, int Pid, string Name, DateTime StartedUtc);

/// <summary>
/// The gate's shared state: one folder every session on the machine uses.
/// <list type="bullet">
/// <item>A slot is a lock file held open for the life of a job. The system
/// releases it when the holder exits, even if it crashes, so a slot is never
/// stuck.</item>
/// <item>A lease reserves a slot for a short time, for the Claude Code hook,
/// which lets a job start but does not run it.</item>
/// <item>Waiters queue in arrival order, and only the first may take a slot.</item>
/// </list>
/// </summary>
public sealed class GateStore(string folder)
{
    public string Folder { get; } = folder;

    public static string DefaultFolder()
    {
        if (Environment.GetEnvironmentVariable("BALLAST_GATE_DIR") is { Length: > 0 } custom) return custom;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsMacOS()) return Path.Combine(home, "Library", "Caches", "Ballast", "gate");
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ballast", "gate");
        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        return string.IsNullOrEmpty(runtime) ? Path.Combine(home, ".cache", "ballast", "gate") : Path.Combine(runtime, "ballast-gate");
    }

    /// <summary>Holds the folder lock so checking and claiming happen as one step.</summary>
    public IDisposable Lock(TimeSpan? wait = null)
    {
        Directory.CreateDirectory(Folder);
        var deadline = DateTime.UtcNow + (wait ?? TimeSpan.FromSeconds(30));
        while (true)
        {
            try
            {
                return new FileStream(Path.Combine(Folder, "gate.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(50);
            }
        }
    }

    // MARK: Slots

    /// <summary>Jobs holding a slot now. A slot whose holder has exited reads as free.</summary>
    public IReadOnlyList<SlotHolder> Holders()
    {
        if (!Directory.Exists(Folder)) return [];
        var holders = new List<SlotHolder>();
        foreach (var file in Directory.EnumerateFiles(Folder, "slot-*.lock"))
        {
            if (!IsHeld(file)) continue;
            var info = Path.ChangeExtension(file, ".json");
            holders.Add(ReadJson(info, CoreJson.Default.SlotHolder) ?? new SlotHolder(SlotNumber(file), 0, "a gated job", DateTime.UtcNow));
        }
        return holders.OrderBy(h => h.Slot).ToList();
    }

    /// <summary>Takes the lowest free slot below <paramref name="limit"/>; null when all are taken.</summary>
    public Slot? TryClaim(int limit, int pid, string name)
    {
        Directory.CreateDirectory(Folder);
        for (var slot = 0; slot < Math.Max(limit, 1); slot++)
        {
            var file = Path.Combine(Folder, $"slot-{slot}.lock");
            FileStream stream;
            try
            {
                stream = new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                continue;
            }
            var holder = new SlotHolder(slot, pid, name, DateTime.UtcNow);
            File.WriteAllText(Path.ChangeExtension(file, ".json"), JsonSerializer.Serialize(holder, CoreJson.Default.SlotHolder));
            return new Slot(stream, Path.ChangeExtension(file, ".json"), holder);
        }
        return null;
    }

    public sealed class Slot(FileStream stream, string info, SlotHolder holder) : IDisposable
    {
        public SlotHolder Holder { get; private set; } = holder;

        /// <summary>Records the job's own pid, so status shows it and its workers count once.</summary>
        public void Started(int pid)
        {
            Holder = Holder with { Pid = pid };
            File.WriteAllText(info, JsonSerializer.Serialize(Holder, CoreJson.Default.SlotHolder));
        }

        public void Dispose()
        {
            try
            {
                File.Delete(info);
            }
            catch (IOException)
            {
            }
            stream.Dispose();
        }
    }

    private static bool IsHeld(string file)
    {
        try
        {
            using var probe = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    private static int SlotNumber(string file) =>
        int.TryParse(Path.GetFileNameWithoutExtension(file)["slot-".Length..], CultureInfo.InvariantCulture, out var n) ? n : -1;

    // MARK: Leases

    public sealed record Lease(string Name, DateTime ExpiresUtc);

    /// <summary>Reserves a slot until the job the hook let through has started.</summary>
    public void AddLease(string name, TimeSpan length, DateTime now)
    {
        Directory.CreateDirectory(Folder);
        var file = Path.Combine(Folder, $"lease-{now.Ticks:D20}-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, JsonSerializer.Serialize(new Lease(name, now + length), CoreJson.Default.Lease));
    }

    /// <summary>Unexpired leases; expired ones are removed.</summary>
    public IReadOnlyList<Lease> Leases(DateTime now)
    {
        if (!Directory.Exists(Folder)) return [];
        var live = new List<Lease>();
        foreach (var file in Directory.EnumerateFiles(Folder, "lease-*.json"))
        {
            if (ReadJson(file, CoreJson.Default.Lease) is { } lease && lease.ExpiresUtc > now) live.Add(lease);
            else TryDelete(file);
        }
        return live;
    }

    /// <summary>
    /// Ends one lease for a job of this name: once the job is seen running it
    /// counts itself, so keeping the lease would count it twice, and would show
    /// it as starting after it had finished.
    /// </summary>
    public bool EndLease(string name)
    {
        if (!Directory.Exists(Folder)) return false;
        foreach (var file in Directory.EnumerateFiles(Folder, "lease-*.json").Order(StringComparer.Ordinal))
        {
            if (ReadJson(file, CoreJson.Default.Lease) is { } lease && lease.Name == name)
            {
                TryDelete(file);
                return true;
            }
        }
        return false;
    }

    // MARK: Queue

    /// <summary>Joins the queue; dispose the ticket to leave it.</summary>
    public Ticket Enqueue(int pid, DateTime now)
    {
        Directory.CreateDirectory(Folder);
        var file = Path.Combine(Folder, $"wait-{now.Ticks:D20}-{pid}.json");
        File.WriteAllText(file, pid.ToString(CultureInfo.InvariantCulture));
        return new Ticket(file);
    }

    public sealed class Ticket(string file) : IDisposable
    {
        public string File { get; } = file;
        public void Dispose() => TryDelete(File);
    }

    /// <summary>Waiting jobs, oldest first. Tickets of exited waiters are removed.</summary>
    public IReadOnlyList<string> Waiting(Func<int, bool>? isAlive = null)
    {
        if (!Directory.Exists(Folder)) return [];
        isAlive ??= IsAlive;
        var queue = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Folder, "wait-*.json").Order(StringComparer.Ordinal))
        {
            var pidText = Path.GetFileNameWithoutExtension(file).Split('-').Last();
            if (int.TryParse(pidText, CultureInfo.InvariantCulture, out var pid) && isAlive(pid)) queue.Add(file);
            else TryDelete(file);
        }
        return queue;
    }

    public bool IsFirst(Ticket ticket, Func<int, bool>? isAlive = null) =>
        Waiting(isAlive).FirstOrDefault() is { } first && Path.GetFileName(first) == Path.GetFileName(ticket.File);

    public static bool IsAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static T? ReadJson<T>(string file, JsonTypeInfo<T> type) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(file), type);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
