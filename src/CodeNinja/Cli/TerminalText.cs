namespace CodeNinja.Cli;

internal static class TerminalText
{
    public static string Dimmed(string text)
    {
        return $"\u001b[2m{text}\u001b[0m";
    }

    public static string Thought(TimeSpan duration)
    {
        var seconds = Math.Max(1, (int)Math.Round(duration.TotalSeconds));

        return Dimmed($"thought for {seconds}s");
    }

    public static string Retry(string reason)
    {
        return $"↻ retrying: {reason}";
    }

    public static string ReplacedErrorLine(string line)
    {
        return ErrorLineRewritable.Replace + line + "\n";
    }
}
