namespace CodeNinja.Jev;

/// <summary>
///     The <c>fallbackReason</c> values a decision can log.
/// </summary>
public static class JevFallbackReasons
{
    public const string NoKey = "no-key";

    /// <summary>
    ///     Logged when Jev is not enabled (the merged <c>jev.enabled</c> is not <c>true</c>) or <c>jev.&lt;point&gt;.enabled</c>
    ///     is false; no request is built or sent.
    /// </summary>
    public const string Disabled = "disabled";

    public const string Timeout = "timeout";
    public const string HttpError = "http-error";
    public const string InvalidResponse = "invalid-response";
    public const string InvalidRequest = "invalid-request";
    public const string LowConfidence = "low-confidence";
    public const string FilterError = "filter-error";
    public const string InterpretError = "interpret-error";
    public const string NoInterpretation = "no-interpretation";

    /// <summary>Logged when the caller cancels; the decision then throws instead of returning a fallback.</summary>
    public const string Canceled = "canceled";
}