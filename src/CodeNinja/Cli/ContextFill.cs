namespace CodeNinja.Cli;

// Display only. Keep these counts out of requests, transcripts, saved sessions and diagnostics.
public sealed record ContextFill(long Tokens, bool Estimated, int? Window)
{
    // The token count can exceed the current profile's window, so percentages above 100 are valid.
    public long? Percent => Window is int window and > 0
        ? (long)decimal.Floor(Math.Max(0, Tokens) * 100m / window)
        : null;

    public static ContextFill Of(long? reportedPromptTokens, int? window, Func<long> estimate)
    {
        ArgumentNullException.ThrowIfNull(estimate);

        return reportedPromptTokens is long reported
            ? new ContextFill(reported, Estimated: false, window)
            : new ContextFill(estimate(), Estimated: true, window);
    }
}
