using System.Text.Json;
using CodeNinja.Config;

namespace CodeNinja.Jev;

/// <summary>
/// The outcome of one decision: the value used, whether it is the fallback (and why), and Jev's confidence and model
/// when Jev answered.
/// </summary>
public sealed record JevDecision<TResult>(
    TResult Value,
    bool FallbackUsed,
    string? FallbackReason,
    double? Confidence,
    string? Model);

/// <summary>
/// The fields of the one <c>jev</c> diagnostics event written per decision. Never carries the API key.
/// </summary>
public sealed record JevDecisionLogEntry(
    string Point,
    string? Model,
    JsonElement? Answers,
    double? Confidence,
    object? Chosen,
    bool FallbackUsed,
    string? FallbackReason);

/// <summary>
/// The <c>fallbackReason</c> values a decision can log.
/// </summary>
public static class JevFallbackReasons
{
    public const string NoKey = "no-key";

    /// <summary>
    /// Logged when Jev is not enabled (the merged <c>jev.enabled</c> is not <c>true</c>) or <c>jev.&lt;point&gt;.enabled</c>
    /// is false; no request is built or sent.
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
    public const string Cancelled = "cancelled";
}

/// <summary>
/// The fail-open runner (AD-10): applies disabled (Jev not enabled or point off), key, filter, limit, timeout, error and
/// threshold fallbacks around one Jev request and logs exactly one <c>jev</c> event per decision. Only the caller's own
/// cancellation escapes. Jev is off unless the user opted in with <c>jev.enabled: true</c>; the gate is checked here, not
/// only in <see cref="Create"/>, so a runner built around an injected <see cref="IJevClient"/> fails closed too.
/// </summary>
public sealed class JevDecisions
{
    public const string PreviewModel = "jev-preview";
    public const string LatestModel = "jev-latest";
    public const string DefaultApiKey = "${TYPESAFE_API_KEY}";
    public const int DefaultTimeoutSeconds = 2;
    public const string DiagnosticsKind = "jev";

    private static readonly Lazy<HttpClient> SharedHttp = new(() => new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan });

    private readonly IJevClient? _client;
    private readonly JevSettings? _settings;
    private readonly IHookDiagnostics? _diagnostics;

    public JevDecisions(IJevClient? client, JevSettings? settings, IHookDiagnostics? diagnostics)
    {
        _client = client;
        _settings = settings;
        _diagnostics = diagnostics;
    }

    /// <summary>
    /// A runner with the same client and settings that logs its <c>jev</c> events to <paramref name="diagnostics"/>,
    /// so one runner configuration can serve several sessions, each with its own log sink.
    /// </summary>
    public JevDecisions WithDiagnostics(IHookDiagnostics? diagnostics) => new(_client, _settings, diagnostics);

    /// <summary>
    /// True when Jev is enabled (<c>jev.enabled</c> is <c>true</c>) and a client is configured. It does not reflect
    /// <c>jev.&lt;point&gt;.enabled</c>. When Jev is not enabled every decision falls back with <c>disabled</c>; when it is
    /// enabled but has no client, every decision for an enabled point falls back with <c>no-key</c>.
    /// </summary>
    public bool IsEnabled => IsOptedIn && _client != null;

    /// <summary>Fail closed: Jev is on only when the merged <c>jev.enabled</c> is exactly <c>true</c>.</summary>
    private bool IsOptedIn => _settings?.Enabled == true;

    /// <summary>Upper bound on the per-request timeout; larger values would make <c>CancelAfter</c> throw.</summary>
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromDays(1);

    /// <summary>The per-request timeout from <c>jev.timeout</c> (seconds, default 2), clamped to <see cref="MaxTimeout"/>.</summary>
    public TimeSpan Timeout
    {
        get
        {
            var timeout = TimeSpan.FromSeconds(_settings?.Timeout is > 0 and var seconds ? seconds : DefaultTimeoutSeconds);
            return timeout > MaxTimeout ? MaxTimeout : timeout;
        }
    }

    /// <summary>
    /// Builds the runner from resolved settings: when <c>jev.enabled</c> is <c>true</c>, expands <c>jev.apiKey</c> (default
    /// <c>${TYPESAFE_API_KEY}</c>) and picks the model. When Jev is not enabled no key is read and no client is built; with
    /// no usable key the runner has no client either, and every decision falls back.
    /// </summary>
    public static JevDecisions Create(Settings settings, IHookDiagnostics? diagnostics, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var jev = settings.Jev ?? new JevSettings();
        string? apiKey = jev.Enabled == true ? ResolveApiKey(jev) : null;
        IJevClient? client = string.IsNullOrWhiteSpace(apiKey)
            ? null
            : new JevClient(httpClient ?? SharedHttp.Value, apiKey, ResolveModel(jev));
        return new JevDecisions(client, jev, diagnostics);
    }

    /// <summary><c>jev.preview: true</c> selects <c>jev-preview</c>; otherwise <c>jev.model</c>, or <c>jev-latest</c> when blank.</summary>
    public static string ResolveModel(JevSettings? settings)
    {
        if (settings?.Preview == true)
        {
            return PreviewModel;
        }

        return string.IsNullOrWhiteSpace(settings?.Model) ? LatestModel : settings.Model.Trim();
    }

    private static string? ResolveApiKey(JevSettings settings)
    {
        try
        {
            return ProfileResolver.ExpandEnv(settings.ApiKey ?? DefaultApiKey);
        }
        catch (UnsetEnvironmentVariableException)
        {
            return null;
        }
    }

    /// <summary>The threshold for <paramref name="point"/>: <c>jev.&lt;point&gt;.threshold</c>, else the point's default.</summary>
    public double ThresholdFor<TInput, TResult>(JevDecisionPoint<TInput, TResult> point) =>
        point.Point.ConfiguredThreshold(_settings) ?? point.DefaultThreshold;

    /// <summary>
    /// Whether <paramref name="point"/> may ask Jev: false when Jev is not enabled (<c>jev.enabled</c> is not
    /// <c>true</c>), else <c>jev.&lt;point&gt;.enabled</c>, else true.
    /// </summary>
    public bool EnabledFor<TInput, TResult>(JevDecisionPoint<TInput, TResult> point)
    {
        ArgumentNullException.ThrowIfNull(point);
        return IsOptedIn && (point.Point.ConfiguredEnabled(_settings) ?? true);
    }

    /// <summary>
    /// Runs one decision. Never throws for Jev failures; only <paramref name="cancellationToken"/> cancellation
    /// propagates as <see cref="OperationCanceledException"/>. When Jev is not enabled, or the point has
    /// <c>jev.&lt;point&gt;.enabled: false</c>, it returns the fallback with reason <c>disabled</c> without building or
    /// sending a request, even with no key or with an injected client. Precedence: <c>cancelled</c>, <c>disabled</c>,
    /// <c>no-key</c>, then the request-time reasons.
    /// </summary>
    public async Task<JevDecision<TResult>> RunAsync<TInput, TResult>(
        JevDecisionPoint<TInput, TResult> point,
        TInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(point);
        string name = point.Name;

        if (cancellationToken.IsCancellationRequested)
        {
            Log(new JevDecisionLogEntry(name, null, null, null, null, true, JevFallbackReasons.Cancelled));
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (!EnabledFor(point))
        {
            return FallBack(point, input, name, JevFallbackReasons.Disabled, null);
        }

        if (_client == null)
        {
            return FallBack(point, input, name, JevFallbackReasons.NoKey, null);
        }

        JevRequest request;
        try
        {
            request = point.BuildRequest(input);
        }
        catch (Exception)
        {
            return FallBack(point, input, name, JevFallbackReasons.FilterError, null);
        }

        try
        {
            request = JevLimits.Enforce(request);
        }
        catch (Exception)
        {
            return FallBack(point, input, name, JevFallbackReasons.InvalidRequest, null);
        }

        JevResult result;
        using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeoutCts.CancelAfter(Timeout);
            try
            {
                result = await _client.AskAsync(request.State, request.Questions, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Log(new JevDecisionLogEntry(name, null, null, null, null, true, JevFallbackReasons.Cancelled));
                throw;
            }
            catch (OperationCanceledException)
            {
                return FallBack(point, input, name, JevFallbackReasons.Timeout, null);
            }
            catch (JevException ex)
            {
                return FallBack(point, input, name,
                    ex.StatusCode.HasValue ? JevFallbackReasons.HttpError : JevFallbackReasons.InvalidResponse, null);
            }
            catch (HttpRequestException)
            {
                return FallBack(point, input, name, JevFallbackReasons.HttpError, null);
            }
            catch (Exception)
            {
                return FallBack(point, input, name, JevFallbackReasons.InvalidResponse, null);
            }
        }

        JevInterpretation<TResult>? interpretation;
        try
        {
            interpretation = point.Interpret(input, result);
        }
        catch (Exception)
        {
            return FallBack(point, input, name, JevFallbackReasons.InterpretError, result);
        }

        if (interpretation == null)
        {
            return FallBack(point, input, name, JevFallbackReasons.NoInterpretation, result);
        }

        double threshold = ThresholdFor(point);
        if (!(interpretation.Confidence >= threshold))
        {
            return FallBack(point, input, name, JevFallbackReasons.LowConfidence, result, interpretation.Confidence);
        }

        Log(new JevDecisionLogEntry(name, result.Model, result.RawAnswers, interpretation.Confidence,
            interpretation.Value, false, null));
        return new JevDecision<TResult>(interpretation.Value, false, null, interpretation.Confidence, result.Model);
    }

    private JevDecision<TResult> FallBack<TInput, TResult>(
        JevDecisionPoint<TInput, TResult> point,
        TInput input,
        string name,
        string reason,
        JevResult? result,
        double? confidence = null)
    {
        TResult value = point.Fallback(input);
        Log(new JevDecisionLogEntry(name, result?.Model, result?.RawAnswers, confidence, value, true, reason));
        return new JevDecision<TResult>(value, true, reason, confidence, result?.Model);
    }

    private void Log(JevDecisionLogEntry entry)
    {
        try
        {
            _diagnostics?.Write(DiagnosticsKind, entry);
        }
        catch
        {
            // Diagnostics never break a decision.
        }
    }
}
