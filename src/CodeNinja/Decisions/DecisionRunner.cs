using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Decisions;

public sealed record Decision<TResult>(
    TResult Value,
    bool FallbackUsed,
    string? FallbackReason,
    double? Confidence,
    string? Model);

// Keep the API key out of diagnostics.
public sealed record DecisionLogEntry(
    string Point,
    string? Model,
    JsonElement? Answers,
    double? Confidence,
    JsonElement? Chosen,
    bool FallbackUsed,
    string? FallbackReason) : IDiagnosticFields
{
    public JsonObject ToJsonObject()
    {
        return DiagnosticFields.From(this, DecisionsJsonContext.Diagnostics.DecisionLogEntry);
    }
}

public sealed class DecisionRunner : IDecisionRunner
{
    public const int DefaultTimeoutSeconds = 2;

    // CancelAfter throws on excessively large timeouts.
    private static readonly TimeSpan _maxTimeout = TimeSpan.FromDays(1);

    private static readonly TimeSpan _defaultRetryDelay = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan _minRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _maxRetryDelay = TimeSpan.FromMinutes(10);

    private readonly Lock _backoffLock = new();
    private readonly IDecisionEngine? _engine;
    private readonly ILogger<DecisionRunner> _logger;
    private readonly JevSettings? _settings;
    private readonly TimeProvider _time;

    private DateTimeOffset? _backoffUntil;

    public DecisionRunner(IDecisionEngine? engine, JevSettings? settings, ILogger<DecisionRunner> logger, TimeProvider time)
    {
        _engine = engine;
        _settings = settings;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    // An injected engine bypasses the factory, so the runner must check opt-in too.
    private bool IsOptedIn => _settings?.Enabled == true;

    public TimeSpan Timeout
    {
        get
        {
            var timeout = TimeSpan.FromSeconds(_settings?.Timeout is > 0 and var seconds ? seconds : DefaultTimeoutSeconds);

            return timeout > _maxTimeout ? _maxTimeout : timeout;
        }
    }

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

    // The order of the guards determines which fallback reason appears in diagnostics.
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

    private static bool TryBuildRequest<TInput, TResult>(DecisionPoint<TInput, TResult> point, TInput input, [NotNullWhen(true)] out DecisionRequest? request, [NotNullWhen(false)] out string? fallbackReason)
    {
        request = null;
        DecisionRequest built;
        try
        {
            built = point.BuildRequest(input);
        }
        catch (Exception ex)
        {
            fallbackReason = ex is DecisionRequestException ? DecisionFallbackReasons.InvalidRequest : DecisionFallbackReasons.FilterError;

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

    private bool InBackoff()
    {
        lock (_backoffLock)
        {
            return _backoffUntil is { } until && _time.GetUtcNow() < until;
        }
    }

    // Throttling can clear, but the runner's credentials won't change after an authorization failure.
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

    // Caller cancellation has already propagated, so cancellation here means a request timeout.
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

        Log(point, interpretation.Value, name, result.Model, result.RawAnswers, interpretation.Confidence, fallbackUsed: false, fallbackReason: null);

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
        Log(point, value, name, result?.Model, result?.RawAnswers, confidence, fallbackUsed: true, reason);

        return new Decision<TResult>(value, FallbackUsed: true, reason, confidence, result?.Model);
    }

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

    private void Log<TInput, TResult>(
        DecisionPoint<TInput, TResult> point,
        TResult chosen,
        string name,
        string? model,
        JsonElement? answers,
        double? confidence,
        bool fallbackUsed,
        string? fallbackReason)
    {
        try
        {
            JsonElement? formatted;
            try
            {
                formatted = point.FormatChosen(chosen);
            }
            catch
            {
                formatted = null;
            }

            _logger.Decision(new DecisionLogEntry(name, model, answers, confidence, formatted, fallbackUsed, fallbackReason));
        }
        catch
        {
            // Diagnostics never break a decision.
        }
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
