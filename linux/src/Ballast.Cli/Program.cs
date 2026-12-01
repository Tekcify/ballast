using System.Reflection;
using Ballast.Cli;
using Ballast.Core;

var version = UpdateFeed.Normalize(Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0));

if (!OperatingSystem.IsLinux())
{
    Console.Error.WriteLine("This build of Ballast is for Linux and WSL.");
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
