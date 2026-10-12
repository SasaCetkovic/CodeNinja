namespace CodeNinja.Cli;

/// <summary>
///     The catch ladders of the subcommands as data (B10): an action runs, and an exception a mapping knows becomes one
///     stderr line and an exit code; any other exception propagates.
/// </summary>
internal static class CommandFailures
{
    /// <summary>
    ///     Runs <paramref name="action" />. When it throws an exception that <paramref name="failure" /> maps to an exit
    ///     code and a line, writes the line to <paramref name="stderr" /> and returns the code.
    /// </summary>
    public static int Run(Func<int> action, Func<Exception, (int Code, string Line)?> failure, Action<string> stderr)
    {
        (int Code, string Line)? known = null;
        try
        {
            return action();
        }
        catch (Exception ex) when ((known = failure(ex)) is not null)
        {
            stderr(known.Value.Line);

            return known.Value.Code;
        }
    }

    /// <summary><see cref="Run" /> for an asynchronous <paramref name="action" />, such as a command action.</summary>
    public static async Task<int> RunAsync(Func<Task<int>> action, Func<Exception, (int Code, string Line)?> failure,
        Action<string> stderr)
    {
        (int Code, string Line)? known = null;
        try
        {
            return await action();
        }
        catch (Exception ex) when ((known = failure(ex)) is not null)
        {
            stderr(known.Value.Line);

            return known.Value.Code;
        }
    }
}
