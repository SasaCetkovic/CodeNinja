using System.Net;

namespace CodeNinja.Providers;

// Anthropic can report overload in the first event of a successful HTTP response.
// Retrying after the client has consumed output could duplicate it.
internal sealed record SseRequest(
    HttpClient HttpClient,
    Func<CancellationToken, ValueTask<PreparedRequest>> PrepareRequest,
    Func<HttpStatusCode, bool> IsTransient,
    Func<HttpStatusCode, string?> FailureHint,
    int MaxRetries,
    TimeSpan InitialBackoff,
    TimeProvider? Time = null,
    Func<SseEvent, bool>? IsTransientFirstEvent = null,
    RequestRecovery? Recovery = null);
