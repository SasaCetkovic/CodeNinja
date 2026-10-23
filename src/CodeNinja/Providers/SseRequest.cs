using System.Net;

namespace CodeNinja.Providers;

/// <summary>
///     A request <see cref="ProtocolClientSupport.OpenAsync" /> sends until its stream has produced a first SSE event: the
///     transport, how each attempt is prepared and signed, which statuses and first events are retried, what a failure
///     appends to its error, and the retry budget.
/// </summary>
/// <param name="HttpClient">The transport.</param>
/// <param name="PrepareRequest">Prepares one attempt's request and the credential it is signed with.</param>
/// <param name="IsTransient">Whether a response with a status is retried before the first event.</param>
/// <param name="FailureHint">What to do next after a non-success status, appended to its error; null for nothing.</param>
/// <param name="MaxRetries">Retries before the first event.</param>
/// <param name="InitialBackoff">The first retry's wait, doubled for each further one.</param>
/// <param name="Time">The clock a <c>Retry-After</c> date and the waits are measured on; the system clock when null.</param>
/// <param name="IsTransientFirstEvent">
///     Whether a stream's first SSE event is a transient failure that is retried like a transient status (an Anthropic
///     <c>overloaded_error</c> event); null for none. Only the first event of an attempt is asked, and only while a retry is
///     left.
/// </param>
internal sealed record SseRequest(
    HttpClient HttpClient,
    Func<CancellationToken, ValueTask<PreparedRequest>> PrepareRequest,
    Func<HttpStatusCode, bool> IsTransient,
    Func<HttpStatusCode, string?> FailureHint,
    int MaxRetries,
    TimeSpan InitialBackoff,
    TimeProvider? Time = null,
    Func<SseEvent, bool>? IsTransientFirstEvent = null);
