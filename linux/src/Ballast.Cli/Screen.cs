using Ballast.Core;

namespace Ballast.Cli;

public static class Screen
{
    public static bool Color { get; set; } =
        !Console.IsOutputRedirected && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));

    private static string Paint(string code, string text) => Color ? $"\u001b[{code}m{text}\u001b[0m" : text;

    public static string Bold(string text) => Paint("1", text);
    public static string Dim(string text) => Paint("2", text);

    public static string Tone(Pressure pressure, string text) => Paint(pressure switch
    {
        Pressure.Critical => "31",
        Pressure.Warning => "33",
        _ => "32",
    }, text);

    public static string Clip(string text, int width) =>
        text.Length <= width ? text.PadRight(width) : text[..(width - 1)] + "…";

    public static string Bar(double fraction, int width)
    {
        var filled = (int)Math.Round(Math.Clamp(fraction, 0, 1) * width);
        return new string('█', filled) + new string('░', width - filled);
    }

    public static string Printable(string text) => new(text.Select(c => char.IsControl(c) ? '?' : c).ToArray());
}
