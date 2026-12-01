using System.Runtime.InteropServices;

namespace Ballast.Cli;

public sealed record QuitResult(int Asked, int Forced, int StillRunning, int Refused);

public static partial class Quitter
{
    private const int Terminate = 15;
    private const int Kill = 9;

    [LibraryImport("libc.so.6", EntryPoint = "kill", SetLastError = true)]
    private static partial int Signal(int pid, int signal);

    [LibraryImport("libc.so.6", EntryPoint = "geteuid")]
    public static partial uint CurrentUser();

    public static async Task<QuitResult> QuitAsync(Procfs proc, IReadOnlyList<LinuxProcess> targets, bool force, TimeSpan patience)
    {
        bool Alive(LinuxProcess p) => proc.StartTicks(p.Pid) == p.StartTicks;

        var asked = 0;
        var refused = 0;
        foreach (var target in targets.Where(Alive))
        {
            if (target.Pid > 1 && Signal(target.Pid, Terminate) == 0) asked++;
            else refused++;
        }

        var deadline = DateTime.UtcNow + patience;
        while (DateTime.UtcNow < deadline && targets.Any(Alive)) await Task.Delay(200);

        var forced = 0;
        if (force)
        {
            foreach (var target in targets.Where(Alive))
            {
                if (target.Pid > 1 && Signal(target.Pid, Kill) == 0) forced++;
            }
            if (forced > 0) await Task.Delay(500);
        }
        return new QuitResult(asked, forced, targets.Count(Alive), refused);
    }
}
