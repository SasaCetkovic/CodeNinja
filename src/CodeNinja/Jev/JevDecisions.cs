using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using CodeNinja.Config;
using CodeNinja.Exceptions;
using CodeNinja.Utilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodeNinja.Jev;

/// <summary>
///     The outcome of one decision: the value used, whether it is the fallback (and why), and Jev's confidence and model
///     when Jev answered.
/// </summary>
public sealed record JevDecision<TResult>(
    TResult Value,
    bool FallbackUsed,
    string? FallbackReason,
    double? Confidence,
    string? Model);

/// <summary>
///     The fields of the one <c>jev</c> diagnostics event written per decision. Never carries the API key.
/// </summary>
public sealed record JevDecisionLogEntry(
    string Point,
    string? Model,
    JsonElement? Answers,
    double? Confidence,
    object? Chosen,
    bool FallbackUsed,
    string? FallbackReason) : IDiagnosticFields
{
    /// <summary>
    ///     The metadata <see cref="Chosen" /> is written with, the point's <see cref="JevDecisionPoint{TInput,TResult}.ChosenTypeInfo" />;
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

/// <summary>
///     The fail-open runner: applies disabled (Jev not enabled or point off), key, filter, limit, timeout, error and
///     threshold fallbacks around one Jev request and logs exactly one <c>jev</c> event per decision. Only the caller's own
///     cancellation escapes. Jev is off unless the user opted in with <c>jev.enabled: true</c>; the gate is checked here, not
///     only in <see cref="Create" />, so a runner built around an injected <see cref="IJevClient" /> fails closed too.
/// </summary>
public sealed class JevDecisions
{
    private const string _PreviewModel = "jev-preview";
    private const string _LatestModel = "jev-latest";
    private const string _DefaultApiKey = "${TYPESAFE_API_KEY}";
    public const int DefaultTimeoutSeconds = 2;

    /// <summary>Upper bound on the per-request timeout; larger values would make <c>CancelAfter</c> throw.</summary>
    private static readonly TimeSpan _maxTimeout = TimeSpan.FromDays(1);

    private readonly IJevClient? _client;
    private readonly ILogger<JevDecisions> _logger;
    private readonly JevSettings? _settings;

    /// <param name="logger">Where each decision's <c>jev</c> event goes; none when null.</param>
    public JevDecisions(IJevClient? client, JevSettings? settings, ILogger<JevDecisions>? logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger ?? NullLogger<JevDecisions>.Instance;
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

    /// <summary>
    ///     A runner with the same client and settings that logs its <c>jev</c> events to <paramref name="logger" />,
    ///     so one runner configuration can serve several sessions, each with its own log.
    /// </summary>
    public JevDecisions WithLogger(ILogger<JevDecisions>? logger)
    {
        return new JevDecisions(_client, _settings, logger);
    }

    /// <summary>
    ///     Builds the runner from resolved settings: when <c>jev.enabled</c> is <c>true</c>, expands <c>jev.apiKey</c> (default
    ///     <c>${TYPESAFE_API_KEY}</c>) and picks the model. When Jev is not enabled no key is read and no client is built; with
    ///     no usable key the runner has no client either, and every decision falls back.
    /// </summary>
    /// <param name="httpClient">
    ///     The client every Jev request goes through, which the caller owns; each request bounds itself with
    ///     <see cref="Timeout" />, so it needs no timeout of its own.
    /// </param>
    public static JevDecisions Create(Settings settings, ILogger<JevDecisions>? logger, HttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(httpClient);
        var jev = settings.Jev ?? new JevSettings();
        var apiKey = jev.Enabled == true ? ResolveApiKey(jev) : null;
        IJevClient? client = string.IsNullOrWhiteSpace(apiKey)
            ? null
            : new JevClient(httpClient, apiKey, ResolveModel(jev));

        return new JevDecisions(client, jev, logger);
    }

    /// <summary><c>jev.preview: true</c> selects <c>jev-preview</c>; otherwise <c>jev.model</c>, or <c>jev-latest</c> when blank.</summary>
    private static string ResolveModel(JevSettings? settings)
    {
        if (settings?.Preview == true)
        {
            return _PreviewModel;
        }

        return string.IsNullOrWhiteSpace(settings?.Model) ? _LatestModel : settings.Model.Trim();
    }

    private static string? ResolveApiKey(JevSettings settings)
    {
        try
        {
            return ProfileResolver.ExpandEnv(settings.ApiKey ?? _DefaultApiKey);
        }
        catch (UnsetEnvironmentVariableException)
        {
            return null;
        }
    }

    /// <summary>The threshold for <paramref name="point" />: <c>jev.&lt;point&gt;.threshold</c>, else the point's default.</summary>
    private double ThresholdFor<TInput, TResult>(JevDecisionPoint<TInput, TResult> point)
    {
        return point.Point.ConfiguredThreshold(_settings) ?? point.DefaultThreshold;
    }

    /// <summary>
    ///     Whether <paramref name="point" /> may ask Jev: false when Jev is not enabled (<c>jev.enabled</c> is not
    ///     <c>true</c>), else <c>jev.&lt;point&gt;.enabled</c>, else true.
    /// </summary>
    public bool EnabledFor<TInput, TResult>(JevDecisionPoint<TInput, TResult> point)
    {
        ArgumentNullException.ThrowIfNull(point);

        return IsOptedIn && (point.Point.ConfiguredEnabled(_settings) ?? true);
    }

    /// <summary>
    ///     Runs one decision. Never throws for Jev failures; only <paramref name="cancellationToken" /> cancellation
    ///     propagates as <see cref="OperationCanceledException" />. When Jev is not enabled, or the point has
    ///     <c>jev.&lt;point&gt;.enabled: false</c>, it returns the fallback with reason <c>disabled</c> without building or
    ///     sending a request, even with no key or with an injected client. Precedence: <c>canceled</c>, <c>disabled</c>,
    ///     <c>no-key</c>, then the request-time reasons.
    /// </summary>
    public async Task<JevDecision<TResult>> RunAsync<TInput, TResult>(JevDecisionPoint<TInput, TResult> point, TInput input, CancellationToken cancellationToken = default)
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
            return FallBack(point, input, name, JevFallbackReasons.Disabled, null);
        }

        if (_client == null)
        {
            return FallBack(point, input, name, JevFallbackReasons.NoKey, null);
        }

        if (!TryBuildRequest(point, input, out var request, out var invalidReason))
        {
            return FallBack(point, input, name, invalidReason, null);
        }

        JevResult result;
        using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeoutCts.CancelAfter(Timeout);
            try
            {
                result = await _client.AskAsync(request.State, request.Questions, timeoutCts.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                LogCanceled(name);

                throw;
            }
            catch (Exception ex)
            {
                return FallBack(point, input, name, RequestFailureReason(ex), null);
            }
        }

        return Decide(point, input, name, result);
    }

    /// <summary>
    ///     The point's request within Jev's limits; false with <c>filter-error</c> when the point's state filter throws, or
    ///     with <c>invalid-request</c> when the request breaks a limit.
    /// </summary>
    private static bool TryBuildRequest<TInput, TResult>(JevDecisionPoint<TInput, TResult> point, TInput input, [NotNullWhen(true)] out JevRequest? request, [NotNullWhen(false)] out string? fallbackReason)
    {
        request = null;
        JevRequest built;
        try
        {
            built = point.BuildRequest(input);
        }
        catch (Exception)
        {
            fallbackReason = JevFallbackReasons.FilterError;

            return false;
        }

        try
        {
            request = JevLimits.Enforce(built);
        }
        catch (Exception)
        {
            fallbackReason = JevFallbackReasons.InvalidRequest;

            return false;
        }

        fallbackReason = null;

        return true;
    }

    /// <summary>
    ///     The fallback reason for a request that failed other than by the caller's cancellation: <c>timeout</c>, an
    ///     <c>http-error</c> (a non-2xx status or a failed connection), or an <c>invalid-response</c>.
    /// </summary>
    private static string RequestFailureReason(Exception exception)
    {
        return exception switch
        {
            OperationCanceledException => JevFallbackReasons.Timeout,
            JevException { StatusCode: not null } => JevFallbackReasons.HttpError,
            JevException => JevFallbackReasons.InvalidResponse,
            HttpRequestException => JevFallbackReasons.HttpError,
            _ => JevFallbackReasons.InvalidResponse
        };
    }

    /// <summary>
    ///     Jev's answer interpreted by the point: its value when the confidence reaches the threshold, else the fallback with
    ///     <c>interpret-error</c>, <c>no-interpretation</c> or <c>low-confidence</c>.
    /// </summary>
    private JevDecision<TResult> Decide<TInput, TResult>(JevDecisionPoint<TInput, TResult> point, TInput input, string name, JevResult result)
    {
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

        var threshold = ThresholdFor(point);

        if (!(interpretation.Confidence >= threshold))
        {
            return FallBack(point, input, name, JevFallbackReasons.LowConfidence, result, interpretation.Confidence);
        }

        Log(new JevDecisionLogEntry(
            name,
            result.Model,
            result.RawAnswers,
            interpretation.Confidence,
            interpretation.Value,
            FallbackUsed: false,
            FallbackReason: null) { ChosenTypeInfo = point.ChosenTypeInfo });

        return new JevDecision<TResult>(interpretation.Value, FallbackUsed: false, FallbackReason: null, interpretation.Confidence, result.Model);
    }

    private JevDecision<TResult> FallBack<TInput, TResult>(
        JevDecisionPoint<TInput, TResult> point,
        TInput input,
        string name,
        string reason,
        JevResult? result,
        double? confidence = null)
    {
        var value = point.Fallback(input);
        Log(new JevDecisionLogEntry(name, result?.Model, result?.RawAnswers, confidence, value, FallbackUsed: true, reason) { ChosenTypeInfo = point.ChosenTypeInfo });

        return new JevDecision<TResult>(value, FallbackUsed: true, reason, confidence, result?.Model);
    }

    /// <summary>Logs the caller's cancellation, which the decision then throws.</summary>
    private void LogCanceled(string name)
    {
        Log(new JevDecisionLogEntry(
            name,
            Model: null,
            Answers: null,
            Confidence: null,
            Chosen: null,
            FallbackUsed: true,
            JevFallbackReasons.Canceled));
    }

    private void Log(JevDecisionLogEntry entry)
    {
        try
        {
            _logger.JevDecision(entry);
        }
        catch
        {
            // Diagnostics never break a decision.
        }
    }
}
