using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Exceptions;
using CodeNinja.Jev;

namespace CodeNinja.Tests.Jev;

/// <summary>
/// Fake transport for Jev tests: counts requests, captures their bodies and headers, and answers via a callback.
/// </summary>
internal sealed class FakeJevHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, string, CancellationToken, Task<HttpResponseMessage>> _respond;
    private int _requestCount;

    public FakeJevHandler(Func<HttpRequestMessage, string, CancellationToken, Task<HttpResponseMessage>> respond)
    {
        _respond = respond;
    }

    public int RequestCount => _requestCount;
    public List<string> Bodies { get; } = [];
    public List<HttpRequestMessage> Requests { get; } = [];

    public static FakeJevHandler Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new((_, _, _) => Task.FromResult(Response(json, status)));

    public static FakeJevHandler Hanging() =>
        new(async (_, _, ct) =>
        {
            await Task.Delay(System.Threading.Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        });

    public static HttpResponseMessage Response(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _requestCount);
        string body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (Bodies)
        {
            Bodies.Add(body);
            Requests.Add(request);
        }

        return await _respond(request, body, cancellationToken);
    }
}

/// <summary>The Jev wire client over a fake transport: the batched request, its answers and its failures.</summary>
public class JevClientTests
{
    private const string Key = "test-jev-key-123";

    private static readonly JevQuestion[] ThreeQuestions =
    [
        new NoulQuestion("relevant", "Does any hit answer the query?", "a hit answers it", "no hit answers it"),
        new ChoiceQuestion("pick", "Which tool fits the task?", new Dictionary<string, string>
        {
            ["edit"] = "change a file",
            ["read"] = "inspect a file"
        }),
        new ScoreQuestion("effort", "How hard is the task?", ["simple", "moderate", "hard"])
    ];

    private const string ThreeAnswers = """
    {
      "model": "jev-1.13.0",
      "answers": {
        "relevant": { "type": "noul", "noul": 0.25 },
        "pick": { "type": "choice", "choice": "edit", "confidence": 0.9, "probabilities": { "edit": 0.9, "read": 0.1 } },
        "effort": { "type": "score", "score": 0.01, "confidence": 0.99, "legend": { "0": "simple", "1": "moderate", "2": "hard" },
                    "probabilities": { "0": 0.99, "1": 0.01, "2": 0.0 } }
      },
      "usage": { "input_tokens": 10, "output_tokens": 3 }
    }
    """;

    private static JevClient Client(FakeJevHandler handler) => new(new HttpClient(handler), Key, "jev-latest");

    [Theory]
    [InlineData(null, "jev-latest")]
    [InlineData("http://localhost:9/v1/systemone", "jev-preview")]
    public async Task AskAsync_ThreeQuestions_SendsOneBatchedPostWithBearerKeyAndModel(string? endpoint, string model)
    {
        var handler = FakeJevHandler.Json(ThreeAnswers);
        var client = new JevClient(new HttpClient(handler), Key, model, endpoint is null ? null : new Uri(endpoint));

        var result = await client.AskAsync("the state", ThreeQuestions, CancellationToken.None);

        Assert.Equal(1, handler.RequestCount);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        if (endpoint is null) Assert.Equal(("https", "api.typesafe.ai"), (request.RequestUri!.Scheme, request.RequestUri.Host));
        else Assert.Equal(new Uri(endpoint), request.RequestUri);
        Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
        Assert.Equal(Key, request.Headers.Authorization?.Parameter);

        using var body = JsonDocument.Parse(handler.Bodies[0]);
        var root = body.RootElement;
        Assert.Equal(model, root.GetProperty("model").GetString());
        Assert.Equal("the state", root.GetProperty("state").GetString());
        var questions = root.GetProperty("questions");
        Assert.Equal(3, questions.EnumerateObject().Count());

        var noul = questions.GetProperty("relevant");
        Assert.Equal("noul", noul.GetProperty("type").GetString());
        Assert.Equal("Does any hit answer the query?", noul.GetProperty("instructions").GetString());
        Assert.Equal("a hit answers it", noul.GetProperty("criteria").GetProperty("true").GetString());
        Assert.Equal("no hit answers it", noul.GetProperty("criteria").GetProperty("false").GetString());

        var choice = questions.GetProperty("pick");
        Assert.Equal("choice", choice.GetProperty("type").GetString());
        Assert.Equal("change a file", choice.GetProperty("criteria").GetProperty("edit").GetString());
        Assert.Equal("inspect a file", choice.GetProperty("criteria").GetProperty("read").GetString());

        var score = questions.GetProperty("effort");
        Assert.Equal("score", score.GetProperty("type").GetString());
        Assert.Equal(["simple", "moderate", "hard"],
            score.GetProperty("criteria").EnumerateArray().Select(e => e.GetString()!).ToArray());

        Assert.Equal("jev-1.13.0", result.Model);
        Assert.Equal(0.25, result.Answers["relevant"].Noul);
        Assert.Null(result.Answers["relevant"].Confidence);
        Assert.Equal("edit", result.Answers["pick"].Choice);
        Assert.Equal(0.9, result.Answers["pick"].Confidence);
        Assert.Equal(0.1, result.Answers["pick"].Probabilities!["read"]);
        Assert.Equal(0.01, result.Answers["effort"].Score);
        Assert.Equal(0.99, result.Answers["effort"].Confidence);
        Assert.Equal("hard", result.Answers["effort"].Legend!["2"]);
        Assert.True(result.RawAnswers.TryGetProperty("pick", out _));
    }

    /// <summary>A failed status keeps its code; a body that does not answer every question has none.</summary>
    [Theory]
    [InlineData(401, """{ "error": "nope" }""")]
    [InlineData(429, """{ "error": "nope" }""")]
    [InlineData(529, """{ "error": "nope" }""")]
    [InlineData(500, """{ "error": "nope" }""")]
    [InlineData(null, "not json")]
    [InlineData(null, "[]")]
    [InlineData(null, """{ "answers": {} }""")]
    [InlineData(null, """{ "model": "jev-1", "answers": { "relevant": { "type": "noul", "noul": 0.2 } } }""")]
    [InlineData(null, """{ "model": "jev-1", "answers": { "relevant": { "type": "noul", "noul": 0.2 }, "pick": { "type": "choice", "choice": "delete", "confidence": 0.9 }, "effort": { "type": "score", "score": 1, "confidence": 0.9 } } }""")]
    [InlineData(null, """{ "model": "jev-1", "answers": { "relevant": { "type": "choice", "noul": 0.2 }, "pick": { "type": "choice", "choice": "edit" }, "effort": { "type": "score", "score": 1 } } }""")]
    public async Task AskAsync_FailedStatusOrMalformedAnswers_ThrowsJevExceptionAfterOneRequest_WithoutTheKey(int? status, string json)
    {
        var handler = FakeJevHandler.Json(json, (HttpStatusCode)(status ?? 200));

        var ex = await Assert.ThrowsAsync<JevException>(() =>
            Client(handler).AskAsync("s", ThreeQuestions, CancellationToken.None));

        Assert.Equal(status, ex.StatusCode);
        Assert.Equal(1, handler.RequestCount);
        Assert.DoesNotContain(Key, ex.Message);
    }
}

/// <summary><see cref="JevLimits.Enforce"/>: request shapes Jev rejects, and the last-resort cut of an oversized state.</summary>
public class JevLimitsTests
{
    private const string TruncationMarker = "…[truncated]";

    private static ChoiceQuestion Choice(int options) =>
        new("c", "Pick the best option.", Enumerable.Range(0, options).ToDictionary(i => $"o{i}", i => $"option {i}"));

    private static ScoreQuestion Score(int levels) =>
        new("s", "Rate it.", Enumerable.Range(0, levels).Select(i => $"l{i}").ToList());

    [Theory]
    [InlineData("valid", true)]
    [InlineData("Does this account for the change?", true)]
    [InlineData("Is this a summary of the file?", true)]
    [InlineData("no-options", false)]
    [InlineData("256-options", false)]
    [InlineData("1-level", false)]
    [InlineData("11-levels", false)]
    [InlineData("duplicate-ids", false)]
    [InlineData("empty-id", false)]
    [InlineData("no-questions", false)]
    [InlineData("How many files match?", false)]
    [InlineData("CALCULATE the cost.", false)]
    [InlineData("how\tmany are there", false)]
    public void Enforce_PassesAValidRequestUnchanged_AndRejectsShapesJevRefuses(string shape, bool valid)
    {
        JevQuestion[] questions = shape switch
        {
            "valid" => [Choice(255), Score(2)],
            "no-options" => [Choice(0)],
            "256-options" => [Choice(256)],
            "1-level" => [Score(1)],
            "11-levels" => [Score(11)],
            "duplicate-ids" => [new NoulQuestion("a", "Is it risky?"), new NoulQuestion("a", "Is it safe?")],
            "empty-id" => [new NoulQuestion("", "Is it risky?")],
            "no-questions" => [],
            _ => [new NoulQuestion("q", shape)]
        };
        var request = new JevRequest("s", questions);

        if (valid) Assert.Same(request, JevLimits.Enforce(request));
        else Assert.Throws<JevInvalidRequestException>(() => JevLimits.Enforce(request));
    }

    [Fact]
    public void Enforce_OversizedState_TruncatesWithinBudgetAtCharBoundary()
    {
        // Multi-byte characters make sure truncation never splits a UTF-8 sequence or a surrogate pair.
        string state = string.Concat(Enumerable.Repeat("ab€😀", 20_000));
        var question = Choice(10);

        var enforced = JevLimits.Enforce(new JevRequest(state, [question]));

        Assert.EndsWith(TruncationMarker, enforced.State);
        int total = Encoding.UTF8.GetByteCount(enforced.State) + JevLimits.QuestionBytes(question);
        Assert.InRange(total, JevLimits.MaxStateAndQuestionBytes - 8, JevLimits.MaxStateAndQuestionBytes);
        string prefix = enforced.State[..^TruncationMarker.Length];
        Assert.StartsWith(prefix, state, StringComparison.Ordinal);
        Assert.False(char.IsHighSurrogate(prefix[^1]));
        Assert.Equal(enforced.State, JevLimits.Enforce(new JevRequest(state, [question])).State);
    }
}
