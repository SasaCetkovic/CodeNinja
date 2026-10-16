namespace CodeNinja.Cli;

/// <summary>The text both terminals write the same way.</summary>
internal static class TerminalText
{
    /// <summary>Streamed reasoning, dimmed (ANSI 2m).</summary>
    public static string Dimmed(string text)
    {
        return $"\u001b[2m{text}\u001b[0m";
    }

    /// <summary>The dimmed line that replaces shown reasoning once it ends: <c>thought for &lt;n&gt;s</c>, at least 1 s.</summary>
    public static string Thought(TimeSpan duration)
    {
        var seconds = Math.Max(1, (int)Math.Round(duration.TotalSeconds));

        return Dimmed($"thought for {seconds}s");
    }

    /// <summary>The line a discarded attempt leaves.</summary>
    public static string Retry(string reason)
    {
        return $"↻ retrying: {reason}";
    }

    /// <summary>What rewrites the last stderr line with <paramref name="line" />.</summary>
    public static string ReplacedErrorLine(string line)
    {
        return ErrorLineRewritable.Replace + line + "\n";
    }
}
