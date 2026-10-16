namespace CodeNinja.Cli;

/// <summary>
///     How full the model's context is: <see cref="Tokens" />, either the provider-reported prompt tokens of the last
///     root-session request or, when <see cref="Estimated" />, CodeNinja's estimate of every context part; the current
///     profile's <see cref="Window" /> (<c>contextWindow</c>), null when it has none; and <see cref="Percent" />.
///     Display-only: it never reaches a request, the transcript, the session file or a diagnostics record.
/// </summary>
public sealed record ContextFill(long Tokens, bool Estimated, int? Window)
{
    /// <summary>
    ///     <c>floor(Tokens * 100 / Window)</c>; null without a positive window. It may exceed 100.
    /// </summary>
    public long? Percent => Window is int window and > 0
        ? (long)decimal.Floor(Math.Max(0, Tokens) * 100m / window)
        : null;

    /// <summary>
    ///     The fill from <paramref name="reportedPromptTokens" /> when the provider reported them, otherwise from
    ///     <paramref name="estimate" />, which is only called then.
    /// </summary>
    public static ContextFill Of(long? reportedPromptTokens, int? window, Func<long> estimate)
    {
        ArgumentNullException.ThrowIfNull(estimate);

        return reportedPromptTokens is long reported
            ? new ContextFill(reported, Estimated: false, window)
            : new ContextFill(estimate(), Estimated: true, window);
    }
}
