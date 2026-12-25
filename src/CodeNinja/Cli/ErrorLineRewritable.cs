namespace CodeNinja.Cli;

public static class ErrorLineRewritable
{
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

    public static bool Value => _rewritable.Value;

    // An unknown terminal may print the escape sequence instead of acting on it.
    private static bool Evaluate(bool errorRedirected, string? term)
    {
        return !errorRedirected && !string.IsNullOrEmpty(term) && !string.Equals(term, "dumb", StringComparison.Ordinal);
    }
}
