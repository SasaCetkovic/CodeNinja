using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Decisions;
using CodeNinja.Exceptions;
using CodeNinja.Tests.Search;

namespace CodeNinja.Tests.Agents;

/// <summary>
/// Every <see cref="DecisionRunner"/> fallback, run for one decision point over a <see cref="RecordingDecisionEngine"/>:
/// the case names, the reason each logs, and a runner that produces it. Shared by the sub-agent question points' tests.
/// </summary>
internal static class PointFallbackCases
{
    /// <summary>Each case and the <c>fallbackReason</c> it logs.</summary>
    public static TheoryData<string, string> All => new()
    {
        { "jev-off", DecisionFallbackReasons.Disabled },
        { "point-off", DecisionFallbackReasons.Disabled },
        { "no-engine", DecisionFallbackReasons.NoKey },
        { "timeout", DecisionFallbackReasons.Timeout },
        { "http-error", DecisionFallbackReasons.HttpError },
        { "invalid-response", DecisionFallbackReasons.InvalidResponse },
        { "low-confidence", DecisionFallbackReasons.LowConfidence },
        { "no-interpretation", DecisionFallbackReasons.NoInterpretation },
        { "backoff", DecisionFallbackReasons.Backoff }
    };

    /// <summary>A result with the noul <paramref name="questionId"/> at <paramref name="p"/>, or without it for null.</summary>
    public static DecisionResult Noul(string questionId, double? p)
    {
        var answers = new Dictionary<string, DecisionAnswer>(StringComparer.Ordinal);
        if (p is { } value) answers[questionId] = new DecisionAnswer("noul", Noul: value);
        using var raw = JsonDocument.Parse(JsonSerializer.Serialize(answers,
            new JsonSerializerOptions(TestJson.Options) { NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals }));
        return new DecisionResult("jev-1.13.0", answers, raw.RootElement.Clone());
    }

    /// <summary>
    /// Runs <paramref name="point"/> once as <paramref name="failure"/> sets it up and returns that decision, its one
    /// <c>jev</c> record (the last, after a 401 for <c>backoff</c>) and the requests the engine got.
    /// <paramref name="lowConfidence"/> is a probability whose reading is not confident enough; <paramref name="pointOff"/>
    /// turns only this point off.
    /// </summary>
    public static async Task<(Decision<string> Decision, DecisionLogEntry Log, int Requests)> RunAsync<TInput>(
        DecisionPoint<TInput, string> point, TInput input, string questionId, double lowConfidence, string failure,
        Func<JevSettings, JevSettings> pointOff)
    {
        var engine = failure switch
        {
            "timeout" => new RecordingDecisionEngine(async (_, _, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                throw new InvalidOperationException("unreachable");
            }),
            "http-error" => RecordingDecisionEngine.Throwing(new DecisionEngineException("Jev request failed with HTTP 500.", 500)),
            "invalid-response" => RecordingDecisionEngine.Throwing(new DecisionEngineException("Jev's answer has no model.")),
            "low-confidence" => RecordingDecisionEngine.Answering(Noul(questionId, lowConfidence)),
            "no-interpretation" => RecordingDecisionEngine.Answering(Noul(questionId, null)),
            "backoff" => RecordingDecisionEngine.Throwing(new DecisionEngineException("Jev request failed with HTTP 401.", 401)),
            _ => RecordingDecisionEngine.Answering(Noul(questionId, 0.99))
        };
        var on = new JevSettings(Enabled: true, Timeout: failure == "timeout" ? 1 : null);
        var settings = failure switch
        {
            "jev-off" => new JevSettings(),
            "point-off" => pointOff(on),
            _ => on
        };
        var diagnostics = new CapturingJevDiagnostics();
        var runner = new DecisionRunner(failure == "no-engine" ? null : engine, settings, diagnostics.LoggerFor<DecisionRunner>(), TimeProvider.System);

        if (failure == "backoff")
        {
            var first = await runner.RunAsync(point, input, CancellationToken.None);
            Assert.Equal(DecisionFallbackReasons.HttpError, first.FallbackReason);
        }

        var decision = await runner.RunAsync(point, input, CancellationToken.None);
        var log = Assert.IsType<DecisionLogEntry>(diagnostics.Events[^1].Fields);
        return (decision, log, engine.Requests.Count);
    }

    /// <summary>A canceled caller: the decision throws and logs <c>canceled</c>, with no fallback value.</summary>
    public static async Task AssertCanceledAsync<TInput>(DecisionPoint<TInput, string> point, TInput input)
    {
        var diagnostics = new CapturingJevDiagnostics();
        var runner = new DecisionRunner(RecordingDecisionEngine.Answering(Noul("x", 0.5)), new JevSettings(Enabled: true),
            diagnostics.LoggerFor<DecisionRunner>(), TimeProvider.System);
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(point, input, canceled.Token));

        var log = diagnostics.Single();
        Assert.Equal((point.Name, DecisionFallbackReasons.Canceled, null), (log.Point, log.FallbackReason, log.Chosen));
    }
}
