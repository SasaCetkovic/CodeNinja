namespace CodeNinja.Decisions;

public static class DecisionFallbackReasons
{
    public const string NoKey = "no-key";
    public const string Disabled = "disabled";
    public const string Timeout = "timeout";
    public const string HttpError = "http-error";
    public const string InvalidResponse = "invalid-response";
    public const string InvalidRequest = "invalid-request";
    public const string Backoff = "backoff";
    public const string LowConfidence = "low-confidence";
    public const string FilterError = "filter-error";
    public const string InterpretError = "interpret-error";
    public const string NoInterpretation = "no-interpretation";

    // For diagnostics only: caller cancellation must propagate rather than return a fallback.
    public const string Canceled = "canceled";
}