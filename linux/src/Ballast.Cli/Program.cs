using System.Reflection;
using Ballast.Cli;
using Ballast.Core;

var version = UpdateFeed.Normalize(Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0));

// The Mac app bundles this tool for ballast gate; everything else reads /proc.
if (!OperatingSystem.IsLinux() && !(OperatingSystem.IsMacOS() && args.Length > 0 && args[0] is "gate" or "version" or "--version" or "-v"))
{
    Console.Error.WriteLine(OperatingSystem.IsMacOS()
        ? "On a Mac, this tool runs ballast gate only. Everything else is in the Ballast app."
        : "This build of Ballast is for Linux and WSL.");
    return 1;
}

try
{
    return await new Commands(version).RunAsync(args);
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException
    or InvalidDataException or TaskCanceledException)
{
    Console.Error.WriteLine("ballast: " + ex.Message);
    return 1;
}
