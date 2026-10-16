namespace CodeNinja.Cli;

/// <summary>
///     The catch ladders of the subcommands as data: an action runs, and an exception a mapping knows becomes one
///     stderr line and an exit code; any other exception propagates.
/// </summary>
internal static class CommandFailures
{
    /// <summary>
    ///     Runs <paramref name="action" />. When it throws an exception that <paramref name="failure" /> maps to an exit
    ///     code and a line, writes the line to <paramref name="stderr" /> and returns the code.
    /// </summary>
    public static int Run(Func<int> action, Func<Exception, ExitFailure?> failure, Action<string> stderr)
    {
        try
        {
            return action();
        }
        catch (Exception ex) when (failure(ex) is { } known)
        {
            return Report(known, stderr);
        }
    }

    /// <summary><see cref="Run" /> for an asynchronous <paramref name="action" />, such as a command action.</summary>
    public static async Task<int> RunAsync(Func<Task<int>> action, Func<Exception, ExitFailure?> failure, Action<string> stderr)
    {
        try
        {
            return await action();
        }
        catch (Exception ex) when (failure(ex) is { } known)
        {
            return Report(known, stderr);
        }
    }

    private static int Report(ExitFailure failure, Action<string> stderr)
    {
        if (failure.Message is not null)
        {
            stderr(failure.Message);
        }

        return failure.Code;
    }
}
