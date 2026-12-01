using System.Runtime.InteropServices;
using System.Text;

namespace Ballast;

internal static class CrashLog
{
    private const long MaxBytes = 512 * 1024;
    private static readonly object Gate = new();

    public static string? Folder { get; set; }

    public static string? Path => Folder is null ? null : System.IO.Path.Combine(Folder, "crash.log");

    private static int _written;

    public static int Written => _written;

    public static void Write(string where, Exception exception)
    {
        Interlocked.Increment(ref _written);
        try
        {
            var path = Path;
            if (path is null) return;
            var entry = new StringBuilder()
                .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture))
                .Append(' ').Append(where)
                .Append(" | Ballast ").Append(typeof(CrashLog).Assembly.GetName().Version)
                .Append(" | ").Append(RuntimeInformation.OSDescription)
                .Append(' ').Append(RuntimeInformation.ProcessArchitecture)
                .AppendLine()
                .AppendLine(exception.ToString())
                .AppendLine()
                .ToString();

            lock (Gate)
            {
                Directory.CreateDirectory(Folder!);
                var file = new FileInfo(path);
                if (file.Exists && file.Length > MaxBytes)
                {
                    var keep = File.ReadAllText(path);
                    File.WriteAllText(path, keep[(keep.Length / 2)..]);
                }
                File.AppendAllText(path, entry);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
