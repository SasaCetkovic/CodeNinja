namespace CodeNinja.Cli;

internal static class CommandFailures
{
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
