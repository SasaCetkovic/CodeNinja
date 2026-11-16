using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Decisions;

/// <summary>
///     The outcome of one decision: the value used, whether it is the fallback (and why), and the engine's confidence and
///     model when it answered.
/// </summary>
public sealed record Decision<TResult>(
    TResult Value,
    bool FallbackUsed,
    string? FallbackReason,
    double? Confidence,
    string? Model);

/// <summary>
///     The fields of the one <c>jev</c> diagnostics event written per decision. Never carries the API key.
/// </summary>
public sealed record DecisionLogEntry(
    string Point,
    string? Model,
    JsonElement? Answers,
    double? Confidence,
    object? Chosen,
    bool FallbackUsed,
    string? FallbackReason) : IDiagnosticFields
{
    /// <summary>
    ///     The metadata <see cref="Chosen" /> is written with, the point's <see cref="DecisionPoint{TInput,TResult}.ChosenTypeInfo" />;
    ///     without it a BCL value is written as it is and any other value as its text.
    /// </summary>
    [JsonIgnore]
    public JsonTypeInfo? ChosenTypeInfo { get; init; }

    public JsonObject ToJsonObject()
    {
        return new JsonObject
        {
            ["point"] = Point,
            ["model"] = Model,
            ["answers"] = JsonFreeForm.ToNode(Answers),
            ["confidence"] = Confidence,
            ["chosen"] = ChosenNode(),
            ["fallbackUsed"] = FallbackUsed,
            ["fallbackReason"] = FallbackReason
        };
    }

    private JsonNode? ChosenNode()
    {
        try
        {
            return Chosen is not null && ChosenTypeInfo is { } typeInfo
                ? JsonSerializer.SerializeToNode(Chosen, typeInfo)
                : JsonFreeForm.ToNode(Chosen, DiagnosticFields.Options);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or InvalidCastException)
        {
            return Convert.ToString(Chosen, CultureInfo.InvariantCulture);
        }
    }
}

/// <summary>
///     The fail-open runner: applies disabled (Jev not enabled or point off), key, filter, limit, backoff, timeout, error and
///     threshold fallbacks around one engine request and logs exactly one <c>jev</c> event per decision. Only the caller's
///     own cancellation escapes. Jev is off unless the user opted in with <c>jev.enabled: true</c>; the gate is checked here,
///     not only by the engine factory, so a runner built around an injected <see cref="IDecisionEngine" /> fails closed too.
///     After a 401 or 403 every later decision falls back with <c>backoff</c> and sends nothing; after a 429 or 529 they do
///     until the <c>Retry-After</c> delay (else <see cref="_defaultRetryDelay" />, clamped to 1 s–10 min) has passed. Backoff
///     only skips requests: nothing waits and nothing is retried.
/// </summary>
public sealed class DecisionRunner : IDecisionRunner
{
    public const int DefaultTimeoutSeconds = 2;

    /// <summary>Upper bound on the per-request timeout; larger values would make <c>CancelAfter</c> throw.</summary>
    private static readonly TimeSpan _maxTimeout = TimeSpan.FromDays(1);

    /// <summary>The backoff after a 429 or 529 without a <c>Retry-After</c>.</summary>
    private static readonly TimeSpan _defaultRetryDelay = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan _minRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _maxRetryDelay = TimeSpan.FromMinutes(10);

    private readonly Lock _backoffLock = new();
    private readonly IDecisionEngine? _engine;
    private readonly ILogger<DecisionRunner> _logger;
    private readonly JevSettings? _settings;
    private readonly TimeProvider _time;

    /// <summary>Until when requests are held back, <see cref="DateTimeOffset.MaxValue" /> after a 401 or 403; null for none.</summary>
    private DateTimeOffset? _backoffUntil;

    /// <param name="engine">The engine every decision asks; null when there is none, and enabled points fall back with <c>no-key</c>.</param>
    /// <param name="logger">Where each decision's <c>jev</c> event goes.</param>
    /// <param name="time">The clock a <c>Retry-After</c> delay is measured on.</param>
    public DecisionRunner(IDecisionEngine? engine, JevSettings? settings, ILogger<DecisionRunner> logger, TimeProvider time)
    {
        _engine = engine;
        _settings = settings;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    /// <summary>Fail closed: Jev is on only when the merged <c>jev.enabled</c> is exactly <c>true</c>.</summary>
    private bool IsOptedIn => _settings?.Enabled == true;

    /// <summary>The per-request timeout from <c>jev.timeout</c> (seconds, default 2), clamped to <see cref="_maxTimeout" />.</summary>
    public TimeSpan Timeout
    {
        get
        {
            var timeout = TimeSpan.FromSeconds(_settings?.Timeout is > 0 and var seconds ? seconds : DefaultTimeoutSeconds);

            return timeout > _maxTimeout ? _maxTimeout : timeout;
        }
    }

    /// <summary>The threshold for <paramref name="point" />: <c>jev.&lt;point&gt;.threshold</c>, else the point's default.</summary>
    private double ThresholdFor<TInput, TResult>(DecisionPoint<TInput, TResult> point)
    {
        return point.Point.ConfiguredThreshold(_settings) ?? point.DefaultThreshold;
    }

    public bool EnabledFor<TInput, TResult>(DecisionPoint<TInput, TResult> point)
    {
        ArgumentNullException.ThrowIfNull(point);

        return IsOptedIn && (point.Point.ConfiguredEnabled(_settings) ?? true);
    }

    public bool CanAsk<TInput, TResult>(DecisionPoint<TInput, TResult> point)
    {
        return EnabledFor(point) && _engine != null && !InBackoff();
    }

    /// <summary>
    ///     Runs one decision. When Jev is not enabled, or the point has <c>jev.&lt;point&gt;.enabled: false</c>, it returns
    ///     the fallback with reason <c>disabled</c> without building or sending a request, even with no key or with an
    ///     injected engine. Precedence: <c>canceled</c>, <c>disabled</c>, <c>no-key</c>, <c>filter-error</c>,
    ///     <c>invalid-request</c>, <c>backoff</c>, then the request-time reasons.
    /// </summary>
    public async Task<Decision<TResult>> RunAsync<TInput, TResult>(DecisionPoint<TInput, TResult> point, TInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(point);
        var name = point.Name;

        if (cancellationToken.IsCancellationRequested)
        {
            LogCanceled(name);
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (!EnabledFor(point))
        {
            return FallBack(point, input, name, DecisionFallbackReasons.Disabled, null);
        }

        if (_engine == null)
        {
            return FallBack(point, input, name, DecisionFallbackReasons.NoKey, null);
        }

        if (!TryBuildRequest(point, input, out var request, out var invalidReason))
        {
            return FallBack(point, input, name, invalidReason, null);
        }

        if (InBackoff())
        {
            return FallBack(point, input, name, DecisionFallbackReasons.Backoff, null);
        }

        DecisionResult result;
        using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeoutCts.CancelAfter(Timeout);
            try
            {
                result = await _engine.AskAsync(request.State, request.Questions, timeoutCts.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                LogCanceled(name);

                throw;
            }
            catch (Exception ex)
            {
                BackOffAfter(ex);

                return FallBack(point, input, name, RequestFailureReason(ex), null);
            }
        }

        return Decide(point, input, name, result);
    }

    /// <summary>
    ///     The point's request within the request limits; false with <c>filter-error</c> when the point's state filter throws, or
    ///     with <c>invalid-request</c> when the request breaks a limit.
    /// </summary>
    private static bool TryBuildRequest<TInput, TResult>(DecisionPoint<TInput, TResult> point, TInput input, [NotNullWhen(true)] out DecisionRequest? request, [NotNullWhen(false)] out string? fallbackReason)
    {
        request = null;
        DecisionRequest built;
        try
        {
            built = point.BuildRequest(input);
        }
        catch (Exception)
        {
            fallbackReason = DecisionFallbackReasons.FilterError;

            return false;
        }

        try
        {
            request = DecisionLimits.Enforce(built);
        }
        catch (Exception)
        {
            fallbackReason = DecisionFallbackReasons.InvalidRequest;

            return false;
        }

        fallbackReason = null;

        return true;
    }

    /// <summary>Whether an earlier failure still holds requests back (<see cref="BackOffAfter" />).</summary>
    private bool InBackoff()
    {
        lock (_backoffLock)
        {
            return _backoffUntil is { } until && _time.GetUtcNow() < until;
        }
    }

    /// <summary>
    ///     Holds later requests back after a status that says more requests are pointless: a 401 or 403 for the rest of the
    ///     runner's life, a 429 or 529 for its <c>Retry-After</c> delay (else <see cref="_defaultRetryDelay" />), clamped
    ///     to 1 s–10 min. A backoff already running longer is kept.
    /// </summary>
    private void BackOffAfter(Exception exception)
    {
        if (exception is not DecisionEngineException { StatusCode: { } status } failure)
        {
            return;
        }

        DateTimeOffset until;
        switch (status)
        {
            case 401 or 403:
                until = DateTimeOffset.MaxValue;

                break;
            case 429 or 529:
                var delay = failure.RetryAfter ?? _defaultRetryDelay;
                delay = delay < _minRetryDelay ? _minRetryDelay : delay > _maxRetryDelay ? _maxRetryDelay : delay;
                until = _time.GetUtcNow() + delay;

                break;
            default:
                return;
        }

        lock (_backoffLock)
        {
            if (_backoffUntil is not { } current || until > current)
            {
                _backoffUntil = until;
            }
        }
    }

    /// <summary>
    ///     The fallback reason for a request that failed other than by the caller's cancellation: <c>timeout</c>, an
    ///     <c>http-error</c> (a non-2xx status or a failed connection), or an <c>invalid-response</c>.
    /// </summary>
    private static string RequestFailureReason(Exception exception)
    {
        return exception switch
        {
            OperationCanceledException => DecisionFallbackReasons.Timeout,
            DecisionEngineException { StatusCode: not null } => DecisionFallbackReasons.HttpError,
            DecisionEngineException => DecisionFallbackReasons.InvalidResponse,
            HttpRequestException => DecisionFallbackReasons.HttpError,
            _ => DecisionFallbackReasons.InvalidResponse
        };
    }

    /// <summary>
    ///     The engine's answer interpreted by the point: its value when the confidence reaches the threshold, else the fallback with
    ///     <c>interpret-error</c>, <c>no-interpretation</c> or <c>low-confidence</c>.
    /// </summary>
    private Decision<TResult> Decide<TInput, TResult>(DecisionPoint<TInput, TResult> point, TInput input, string name, DecisionResult result)
    {
        var threshold = ThresholdFor(point);
        DecisionInterpretation<TResult>? interpretation;
        try
        {
            interpretation = point.Interpret(input, result, threshold);
        }
        catch (Exception)
        {
            return FallBack(point, input, name, DecisionFallbackReasons.InterpretError, result);
        }

        if (interpretation == null)
        {
            return FallBack(point, input, name, DecisionFallbackReasons.NoInterpretation, result);
        }

        if (!(interpretation.Confidence >= threshold))
        {
            return FallBack(point, input, name, DecisionFallbackReasons.LowConfidence, result, interpretation.Confidence);
        }

        Log(new DecisionLogEntry(
            name,
            result.Model,
            result.RawAnswers,
            interpretation.Confidence,
            interpretation.Value,
            FallbackUsed: false,
            FallbackReason: null) { ChosenTypeInfo = point.ChosenTypeInfo });

        return new Decision<TResult>(interpretation.Value, FallbackUsed: false, FallbackReason: null, interpretation.Confidence, result.Model);
    }

    private Decision<TResult> FallBack<TInput, TResult>(
        DecisionPoint<TInput, TResult> point,
        TInput input,
        string name,
        string reason,
        DecisionResult? result,
        double? confidence = null)
    {
        var value = point.Fallback(input);
        Log(new DecisionLogEntry(name, result?.Model, result?.RawAnswers, confidence, value, FallbackUsed: true, reason) { ChosenTypeInfo = point.ChosenTypeInfo });

        return new Decision<TResult>(value, FallbackUsed: true, reason, confidence, result?.Model);
    }

    /// <summary>Logs the caller's cancellation, which the decision then throws.</summary>
    private void LogCanceled(string name)
    {
        Log(new DecisionLogEntry(
            name,
            Model: null,
            Answers: null,
            Confidence: null,
            Chosen: null,
            FallbackUsed: true,
            DecisionFallbackReasons.Canceled));
    }

    private void Log(DecisionLogEntry entry)
    {
        try
        {
            _logger.Decision(entry);
        }
        catch
        {
            // Diagnostics never break a decision.
        }
    }
}
