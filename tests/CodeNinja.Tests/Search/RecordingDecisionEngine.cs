using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Config;
using CodeNinja.Decisions;

namespace CodeNinja.Tests.Search;

/// <summary>Records every request and answers through a delegate (or throws from it).</summary>
internal sealed class RecordingDecisionEngine(Func<string, IReadOnlyList<DecisionQuestion>, CancellationToken, Task<DecisionResult>> respond)
    : IDecisionEngine
{
    public List<(string State, IReadOnlyList<DecisionQuestion> Questions)> Requests { get; } = [];

    public Task<DecisionResult> AskAsync(DecisionState state, IReadOnlyList<DecisionQuestion> questions, CancellationToken cancellationToken)
    {
        var wire = state.ToWireText();
        lock (Requests) Requests.Add((wire, questions));
        return respond(wire, questions, cancellationToken);
    }

    public static RecordingDecisionEngine Answering(DecisionResult result) => new((_, _, _) => Task.FromResult(result));

    public static RecordingDecisionEngine Throwing(Exception exception) => new((_, _, _) => Task.FromException<DecisionResult>(exception));

    /// <summary>A confident or unconfident result for the <c>rank</c> choice and the <c>relevant</c> noul.</summary>
    public static DecisionResult Result(double? relevant, string? choice, double? confidence,
        IReadOnlyDictionary<string, double>? probabilities, bool includeRank = true, bool includeRelevant = true)
    {
        var answers = new Dictionary<string, DecisionAnswer>(StringComparer.Ordinal);
        if (includeRank) answers["rank"] = new DecisionAnswer("choice", Choice: choice, Confidence: confidence, Probabilities: probabilities);
        if (includeRelevant) answers["relevant"] = new DecisionAnswer("noul", Noul: relevant);
        using var raw = JsonDocument.Parse(JsonSerializer.Serialize(answers, TestJson.Options));
        return new DecisionResult("jev-1.13.0", answers, raw.RootElement.Clone());
    }
}

/// <summary>Captures diagnostics events.</summary>
internal sealed class CapturingJevDiagnostics : IDiagnosticsSink
{
    public List<(string Kind, object Fields)> Events { get; } = [];

    public void Write(string kind, JsonObject fields)
    {
        lock (Events) Events.Add((kind, fields));
    }

    public void Write(string kind, IDiagnosticFields fields)
    {
        lock (Events) Events.Add((kind, fields));
    }

    public DecisionLogEntry Single()
    {
        var (kind, fields) = Assert.Single(Events);
        Assert.Equal("jev", kind);
        return Assert.IsType<DecisionLogEntry>(fields);
    }
}
