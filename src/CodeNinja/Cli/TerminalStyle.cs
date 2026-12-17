namespace CodeNinja.Cli;

/// <summary>
///     ANSI styling and color-capability rules for terminal output. Color is enabled only on a non-redirected terminal
///     whose <c>TERM</c> is not <c>dumb</c> and when <c>NO_COLOR</c> is unset or empty.
/// </summary>
internal static class TerminalStyle
{
    public const string Reset = "\u001b[0m";
    public const string Red = "\u001b[31m";
    public const string Green = "\u001b[32m";
    public const string Yellow = "\u001b[33m";
    public const string Magenta = "\u001b[35m";
    public const string Cyan = "\u001b[36m";
    public const string Gray = "\u001b[90m";
    public const string Orange = "\u001b[38;5;208m";
    public const string CommandBackground = "\u001b[48;5;237m";
    public const string BoldWhite = "\u001b[1;97m";
    private const string _ClearToLineEnd = "\u001b[K";

    /// <summary>Whether ANSI color may be written to the process's stdout.</summary>
    public static bool StdoutColorEnabled()
    {
        try
        {
            return Evaluate(
                Console.IsOutputRedirected,
                Environment.GetEnvironmentVariable("TERM"),
                Environment.GetEnvironmentVariable("NO_COLOR"));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Whether ANSI color may be written to the process's stderr.</summary>
    public static bool StderrColorEnabled()
    {
        try
        {
            return Evaluate(
                Console.IsErrorRedirected,
                Environment.GetEnvironmentVariable("TERM"),
                Environment.GetEnvironmentVariable("NO_COLOR"));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    ///     False when the stream is redirected, when <paramref name="term" /> is <c>dumb</c>, or when
    ///     <paramref name="noColor" /> is non-empty (<c>NO_COLOR</c>).
    /// </summary>
    internal static bool Evaluate(bool redirected, string? term, string? noColor)
    {
        return !redirected &&
               string.IsNullOrEmpty(noColor) &&
               !string.Equals(term, "dumb", StringComparison.Ordinal);
    }

    /// <summary>Wraps non-empty <paramref name="text" /> with <paramref name="code" /> and <see cref="Reset" />.</summary>
    public static string Wrap(string text, string code)
    {
        return string.IsNullOrEmpty(text) ? text : code + text + Reset;
    }

    public static string ToolName(string text) => Wrap(text, Orange);

    public static string OrangeText(string text) => Wrap(text, Orange);

    public static string GrayText(string text) => Wrap(text, Gray);

    public static string RedText(string text) => Wrap(text, Red);

    public static string GreenText(string text) => Wrap(text, Green);

    public static string YellowText(string text) => Wrap(text, Yellow);

    public static string CyanText(string text) => Wrap(text, Cyan);

    public static string MagentaText(string text) => Wrap(text, Magenta);

    /// <summary>
    ///     Colors the REPL mode prompts (<c>ask&gt; </c>, <c>plan&gt; </c>, <c>edit&gt; </c>) and mid-turn compose
    ///     prompts (<c>steer&gt; </c>, <c>queue&gt; </c>); leaves other prompts (such as offer questions) unchanged.
    /// </summary>
    public static string StylePrompt(string prompt)
    {
        return prompt switch
        {
            "ask> " => CyanText(prompt),
            "plan> " => MagentaText(prompt),
            "edit> " => GreenText(prompt),
            "steer> " => OrangeText(prompt),
            "queue> " => CyanText(prompt),
            _ => prompt
        };
    }

    /// <summary>
    ///     Renders a submitted user command as a full-width shaded banner (dark-slate background, bold mode-colored prompt,
    ///     bold bright-white command text, filled to the right edge with <c>ESC[K</c> and reset before any trailing screen
    ///     erase or line break) so user commands stand out clearly when scrolling back through a session.
    /// </summary>
    public static string StyleSubmittedCommand(string prompt, string text)
    {
        var promptCode = prompt switch
        {
            "ask> " => "\u001b[48;5;237;1;36m",
            "plan> " => "\u001b[48;5;237;1;35m",
            "edit> " => "\u001b[48;5;237;1;32m",
            "steer> " => "\u001b[48;5;237;1;38;5;208m",
            "queue> " => "\u001b[48;5;237;1;36m",
            _ => "\u001b[48;5;237;1;97m"
        };

        return $"{promptCode}{prompt}{BoldWhite}{text}{_ClearToLineEnd}{Reset}";
    }

    /// <summary>Colors a unified diff line (<c>@@</c> cyan, <c>+</c> green, <c>-</c> red, file headers gray).</summary>
    public static string StyleDiffLine(string line)
    {
        if (string.IsNullOrEmpty(line))
        {
            return line;
        }

        if (line.StartsWith("@@", StringComparison.Ordinal))
        {
            return CyanText(line);
        }

        if (line.StartsWith("diff --git ", StringComparison.Ordinal) ||
            line.StartsWith("index ", StringComparison.Ordinal) ||
            line.StartsWith("--- ", StringComparison.Ordinal) ||
            line.StartsWith("+++ ", StringComparison.Ordinal) ||
            line.StartsWith("new file ", StringComparison.Ordinal) ||
            line.StartsWith("deleted file ", StringComparison.Ordinal))
        {
            return GrayText(line);
        }

        return line[0] switch
        {
            '+' => GreenText(line),
            '-' => RedText(line),
            _ => line
        };
    }

    /// <summary>
    ///     Colors one status line from <see cref="ToolActivityRenderer" />: warnings yellow, errors red, everything else
    ///     gray. Already-styled lines (containing ESC) are returned unchanged.
    /// </summary>
    public static string StyleStatusLine(string line)
    {
        if (string.IsNullOrEmpty(line) || line.Contains('\u001b'))
        {
            return line;
        }

        if (StartsWithErrorPrefix(line))
        {
            return RedText(line);
        }

        if (StartsWithWarningPrefix(line))
        {
            return YellowText(line);
        }

        return GrayText(line);
    }

    /// <summary>
    ///     Applies semantic coloring to a plain stderr line: errors red, warnings/cancellations yellow, quiet status/meter
    ///     lines gray, and everything else unchanged. Already-styled lines (containing ESC) are returned unchanged.
    /// </summary>
    public static string StyleErrorLine(string line)
    {
        if (string.IsNullOrEmpty(line) || line.Contains('\u001b'))
        {
            return line;
        }

        if (StartsWithErrorPrefix(line))
        {
            return RedText(line);
        }

        if (StartsWithWarningPrefix(line) ||
            line.Equals("Turn canceled.", StringComparison.Ordinal) ||
            line.StartsWith("Dropped ", StringComparison.Ordinal) ||
            line.StartsWith("prefix changed:", StringComparison.Ordinal))
        {
            return YellowText(line);
        }

        if (line.StartsWith("context ", StringComparison.Ordinal) ||
            line.StartsWith("connecting ", StringComparison.Ordinal) ||
            line.StartsWith("loading ", StringComparison.Ordinal))
        {
            return GrayText(line);
        }

        return line;
    }

    private static bool StartsWithErrorPrefix(string line)
    {
        return line.StartsWith("Error:", StringComparison.Ordinal) ||
               line.StartsWith("error:", StringComparison.Ordinal) ||
               line.StartsWith("cannot ", StringComparison.Ordinal);
    }

    private static bool StartsWithWarningPrefix(string line)
    {
        return line.StartsWith("warning:", StringComparison.Ordinal) ||
               line.StartsWith("Warning:", StringComparison.Ordinal) ||
               line.StartsWith("note:", StringComparison.Ordinal);
    }
}
