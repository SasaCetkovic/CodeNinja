using System.Net;
using System.Text;
using System.Text.Json;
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

    private static JevClient Client(FakeJevHandler handler, string model = "jev-latest") =>
        new(new HttpClient(handler), Key, model);

    [Fact]
    public async Task AskAsync_ThreeQuestions_SendsOneBatchedPostWithBearerKeyAndModel()
    {
        var handler = FakeJevHandler.Json(ThreeAnswers);

        var result = await Client(handler).AskAsync("the state", ThreeQuestions, CancellationToken.None);

        Assert.Equal(1, handler.RequestCount);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(JevClient.DefaultEndpoint, request.RequestUri);
        Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
        Assert.Equal(Key, request.Headers.Authorization?.Parameter);

        using var body = JsonDocument.Parse(handler.Bodies[0]);
        var root = body.RootElement;
        Assert.Equal("jev-latest", root.GetProperty("model").GetString());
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

    [Fact]
    public async Task AskAsync_NoulWithoutCriteria_OmitsCriteria()
    {
        var handler = FakeJevHandler.Json("""{ "model": "jev-1", "answers": { "q": { "type": "noul", "noul": 0.6 } } }""");

        await Client(handler).AskAsync("s", [new NoulQuestion("q", "Is it risky?")], CancellationToken.None);

        using var body = JsonDocument.Parse(handler.Bodies[0]);
        Assert.False(body.RootElement.GetProperty("questions").GetProperty("q").TryGetProperty("criteria", out _));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(422)]
    [InlineData(429)]
    [InlineData(529)]
    [InlineData(500)]
    public async Task AskAsync_NonSuccessStatus_ThrowsJevExceptionWithStatusAfterOneRequest(int status)
    {
        var handler = FakeJevHandler.Json("""{ "error": "nope" }""", (HttpStatusCode)status);

        var ex = await Assert.ThrowsAsync<JevException>(() =>
            Client(handler).AskAsync("s", ThreeQuestions, CancellationToken.None));

        Assert.Equal(status, ex.StatusCode);
        Assert.Equal(1, handler.RequestCount);
        Assert.DoesNotContain(Key, ex.Message);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{ "answers": {} }""")]
    [InlineData("""{ "model": "jev-1", "answers": { "relevant": { "type": "noul", "noul": 0.2 } } }""")]
    [InlineData("""{ "model": "jev-1", "answers": { "relevant": { "type": "noul", "noul": 0.2 }, "pick": { "type": "choice", "choice": "delete", "confidence": 0.9 }, "effort": { "type": "score", "score": 1, "confidence": 0.9 } } }""")]
    [InlineData("""{ "model": "jev-1", "answers": { "relevant": { "type": "choice", "noul": 0.2 }, "pick": { "type": "choice", "choice": "edit" }, "effort": { "type": "score", "score": 1 } } }""")]
    public async Task AskAsync_MalformedOrMissingAnswers_ThrowsJevExceptionWithoutStatus(string json)
    {
        var handler = FakeJevHandler.Json(json);

        var ex = await Assert.ThrowsAsync<JevException>(() =>
            Client(handler).AskAsync("s", ThreeQuestions, CancellationToken.None));

        Assert.Null(ex.StatusCode);
    }

    [Fact]
    public async Task AskAsync_CustomEndpointAndModel_AreUsed()
    {
        var handler = FakeJevHandler.Json("""{ "model": "jev-preview-x", "answers": { "q": { "type": "noul", "noul": 0.6 } } }""");
        var endpoint = new Uri("http://localhost:9/v1/systemone");
        var client = new JevClient(new HttpClient(handler), Key, "jev-preview", endpoint);

        var result = await client.AskAsync("s", [new NoulQuestion("q", "Is it risky?")], CancellationToken.None);

        Assert.Equal(endpoint, handler.Requests[0].RequestUri);
        using var body = JsonDocument.Parse(handler.Bodies[0]);
        Assert.Equal("jev-preview", body.RootElement.GetProperty("model").GetString());
        Assert.Equal("jev-preview-x", result.Model);
    }

    [Fact]
    public void Constructor_BlankKey_Throws()
    {
        Assert.ThrowsAny<ArgumentException>(() => new JevClient(new HttpClient(), " ", "jev-latest"));
    }
}

public class JevLimitsTests
{
    private static ChoiceQuestion Choice(int options) =>
        new("c", "Pick the best option.", Enumerable.Range(0, options).ToDictionary(i => $"o{i}", i => $"option {i}"));

    [Fact]
    public void Enforce_ValidRequest_ReturnsSameRequest()
    {
        var request = new JevRequest("state", [Choice(255), new ScoreQuestion("s", "Rate it.", ["low", "high"])]);
        Assert.Same(request, JevLimits.Enforce(request));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(256)]
    public void Enforce_ChoiceOptionCountOutOfRange_Throws(int options)
    {
        Assert.Throws<JevInvalidRequestException>(() => JevLimits.Enforce(new JevRequest("s", [Choice(options)])));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(11)]
    public void Enforce_ScoreLevelCountOutOfRange_Throws(int levels)
    {
        var question = new ScoreQuestion("s", "Rate it.", Enumerable.Range(0, levels).Select(i => $"l{i}").ToList());
        Assert.Throws<JevInvalidRequestException>(() => JevLimits.Enforce(new JevRequest("s", [question])));
    }

    [Fact]
    public void Enforce_DuplicateOrEmptyIds_Throw()
    {
        Assert.Throws<JevInvalidRequestException>(() => JevLimits.Enforce(new JevRequest("s",
            [new NoulQuestion("a", "Is it risky?"), new NoulQuestion("a", "Is it safe?")])));
        Assert.Throws<JevInvalidRequestException>(() => JevLimits.Enforce(new JevRequest("s",
            [new NoulQuestion("", "Is it risky?")])));
        Assert.Throws<JevInvalidRequestException>(() => JevLimits.Enforce(new JevRequest("s", [])));
    }

    [Theory]
    [InlineData("How many files match?")]
    [InlineData("Count the hits.")]
    [InlineData("CALCULATE the cost.")]
    [InlineData("Compute a ranking.")]
    [InlineData("What is the sum of sizes?")]
    [InlineData("Give the total.")]
    [InlineData("Is the average high?")]
    [InlineData("how\tmany are there")]
    public void Enforce_CountOrComputeInstructions_Throw(string instructions)
    {
        Assert.Throws<JevInvalidRequestException>(() =>
            JevLimits.Enforce(new JevRequest("s", [new NoulQuestion("q", instructions)])));
    }

    [Theory]
    [InlineData("Does this account for the change?")]
    [InlineData("Is the encounter relevant?")]
    [InlineData("Is this a summary of the file?")]
    public void Enforce_GuardWordsInsideOtherWords_Pass(string instructions)
    {
        var request = new JevRequest("s", [new NoulQuestion("q", instructions)]);
        Assert.Same(request, JevLimits.Enforce(request));
    }

    [Fact]
    public void Enforce_OversizedState_TruncatesWithinBudgetAtCharBoundary()
    {
        // Multi-byte characters make sure truncation never splits a UTF-8 sequence or a surrogate pair.
        string state = string.Concat(Enumerable.Repeat("ab€😀", 20_000));
        var question = Choice(10);

        var enforced = JevLimits.Enforce(new JevRequest(state, [question]));

        Assert.EndsWith(JevLimits.TruncationMarker, enforced.State);
        int total = Encoding.UTF8.GetByteCount(enforced.State) + JevLimits.QuestionBytes(question);
        Assert.InRange(total, JevLimits.MaxStateAndQuestionBytes - 8, JevLimits.MaxStateAndQuestionBytes);
        string prefix = enforced.State[..^JevLimits.TruncationMarker.Length];
        Assert.StartsWith(prefix, state, StringComparison.Ordinal);
        Assert.False(char.IsHighSurrogate(prefix[^1]));
        Assert.Equal(enforced.State, JevLimits.Enforce(new JevRequest(state, [question])).State);
    }
}
