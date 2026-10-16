namespace CodeNinja.Cli;

/// <summary>
///     Whether the process's stderr is a terminal a line can be rewritten on: not redirected, and <c>TERM</c> set and not
///     <c>dumb</c>; and the sequence that moves to the start of the last line and clears it.
/// </summary>
public static class ErrorLineRewritable
{
    /// <summary><c>ESC[1A</c> <c>\r</c> <c>ESC[2K</c>: up one line, to its start, and clear it.</summary>
    public const string Replace = "\u001b[1A\r\u001b[2K";

    private static readonly Lazy<bool> _rewritable = new(() =>
    {
        try
        {
            return Evaluate(Console.IsErrorRedirected, Environment.GetEnvironmentVariable("TERM"));
        }
        catch
        {
            return false;
        }
    });

    /// <summary>The process's stderr, evaluated once.</summary>
    public static bool Value => _rewritable.Value;

    /// <summary>
    ///     False when stderr is redirected, or when <paramref name="term" /> is unset, empty or <c>dumb</c> (an unknown
    ///     terminal may print the escape sequence instead of acting on it).
    /// </summary>
    private static bool Evaluate(bool errorRedirected, string? term)
    {
        return !errorRedirected && !string.IsNullOrEmpty(term) && !string.Equals(term, "dumb", StringComparison.Ordinal);
    }
}
