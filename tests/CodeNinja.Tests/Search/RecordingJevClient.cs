using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Config;
using CodeNinja.Jev;

namespace CodeNinja.Tests.Search;

/// <summary>Records every request and answers through a delegate (or throws from it).</summary>
internal sealed class RecordingJevClient(Func<string, IReadOnlyList<JevQuestion>, CancellationToken, Task<JevResult>> respond)
    : IJevClient
{
    public List<(string State, IReadOnlyList<JevQuestion> Questions)> Requests { get; } = [];

    public Task<JevResult> AskAsync(string state, IReadOnlyList<JevQuestion> questions, CancellationToken cancellationToken)
    {
        lock (Requests) Requests.Add((state, questions));
        return respond(state, questions, cancellationToken);
    }

    public static RecordingJevClient Answering(JevResult result) => new((_, _, _) => Task.FromResult(result));

    public static RecordingJevClient Throwing(Exception exception) => new((_, _, _) => Task.FromException<JevResult>(exception));

    /// <summary>A confident or unconfident result for the <c>rank</c> choice and the <c>relevant</c> noul.</summary>
    public static JevResult Result(double? relevant, string? choice, double? confidence,
        IReadOnlyDictionary<string, double>? probabilities, bool includeRank = true, bool includeRelevant = true)
    {
        var answers = new Dictionary<string, JevAnswer>(StringComparer.Ordinal);
        if (includeRank) answers["rank"] = new JevAnswer("choice", Choice: choice, Confidence: confidence, Probabilities: probabilities);
        if (includeRelevant) answers["relevant"] = new JevAnswer("noul", Noul: relevant);
        using var raw = JsonDocument.Parse(JsonSerializer.Serialize(answers, TestJson.Options));
        return new JevResult("jev-1.13.0", answers, raw.RootElement.Clone());
    }
}

/// <summary>Captures diagnostics events.</summary>
internal sealed class CapturingJevDiagnostics : IHookDiagnostics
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

    public JevDecisionLogEntry Single()
    {
        var (kind, fields) = Assert.Single(Events);
        Assert.Equal("jev", kind);
        return Assert.IsType<JevDecisionLogEntry>(fields);
    }
}
