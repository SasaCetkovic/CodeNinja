using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using CodeNinja.Decisions;
using CodeNinja.Exceptions;
using CodeNinja.Jev;
using CodeNinja.Tests.Providers.ChatGpt;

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

/// <summary>
/// The Jev engine over a fake transport: the batched request (with an object state when the state is one), its answers
/// (a structured legend value kept as raw JSON) and its failures (with the status and any <c>Retry-After</c>).
/// </summary>
public class JevClientTests
{
    private const string Key = "test-jev-key-123";

    private static readonly DecisionQuestion[] ThreeQuestions =
    [
        new NoulQuestion("relevant", "Does any hit answer the query?", "a hit answers it", "no hit answers it"),
        new ChoiceQuestion("pick", "Which tool fits the task?", new Dictionary<string, string?>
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

    [Theory]
    [InlineData("\"noul\": 0.25", "\"noul\": -0.2")]
    [InlineData("\"noul\": 0.25", "\"noul\": 1.2")]
    [InlineData("\"confidence\": 0.9,", "\"confidence\": 1.2,")]
    [InlineData("\"confidence\": 0.99", "\"confidence\": -0.1")]
    [InlineData("\"read\": 0.1", "\"read\": 1e500")]
    [InlineData("\"read\": 0.1", "\"read\": -0.1")]
    [InlineData("\"2\": 0.0", "\"2\": 1.1")]
    [InlineData("\"score\": 0.01", "\"score\": 2.1")]
    public async Task AskAsync_InvalidProbabilityOrScore_RejectsTheEntireBatch(string before, string after)
    {
        var handler = FakeJevHandler.Json(ThreeAnswers.Replace(before, after, StringComparison.Ordinal));

        var ex = await Assert.ThrowsAsync<DecisionEngineException>(() => Client(handler).AskAsync("s", ThreeQuestions, CancellationToken.None));

        Assert.Null(ex.StatusCode);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task AskAsync_AcceptsProbabilityBoundariesAndTheHighestScoreLevel()
    {
        var handler = FakeJevHandler.Json("""
            {"model":"jev-1","answers":{
              "relevant":{"type":"noul","noul":0},
              "pick":{"type":"choice","choice":"edit","confidence":1,"probabilities":{"edit":1,"read":0}},
              "effort":{"type":"score","score":2,"confidence":0}}}
            """);

        var result = await Client(handler).AskAsync("s", ThreeQuestions, CancellationToken.None);

        Assert.Equal(0, result.Answers["relevant"].Noul);
        Assert.Equal(1, result.Answers["pick"].Confidence);
        Assert.Equal(0, result.Answers["effort"].Confidence);
        Assert.Equal(2, result.Answers["effort"].Score);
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

        var ex = await Assert.ThrowsAsync<DecisionEngineException>(() =>
            Client(handler).AskAsync("s", ThreeQuestions, CancellationToken.None));

        Assert.Equal(status, ex.StatusCode);
        Assert.Null(ex.RetryAfter);
        Assert.Equal(1, handler.RequestCount);
        Assert.DoesNotContain(Key, ex.Message);
    }

    /// <summary>
    /// A structured <see cref="System.Text.Json.Nodes.JsonObject" /> state goes as a JSON object; a string state goes as a JSON string.
    /// </summary>
    [Fact]
    public async Task AskAsync_SendsStructuredStateAsObject_AndTextStateAsString()
    {
        var handler = FakeJevHandler.Json(ThreeAnswers);
        var structured = new System.Text.Json.Nodes.JsonObject
        {
            ["query"] = "Alpha",
            ["hits"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["id"] = "h1", ["at"] = "a.cs:1" })
        };

        await Client(handler).AskAsync(structured, ThreeQuestions, CancellationToken.None);
        await Client(handler).AskAsync("the state", ThreeQuestions, CancellationToken.None);

        using var objBody = JsonDocument.Parse(handler.Bodies[0]);
        var wireObj = objBody.RootElement.GetProperty("state");
        Assert.Equal(JsonValueKind.Object, wireObj.ValueKind);
        Assert.Equal("""{"query":"Alpha","hits":[{"id":"h1","at":"a.cs:1"}]}""", wireObj.GetRawText());

        using var strBody = JsonDocument.Parse(handler.Bodies[1]);
        var wireStr = strBody.RootElement.GetProperty("state");
        Assert.Equal(JsonValueKind.String, wireStr.ValueKind);
        Assert.Equal("the state", wireStr.GetString());
    }

    /// <summary>
    /// Direct <see cref="JevClient.AskAsync" /> calls enforce the 32-level structured-state boundary without round-tripping
    /// valid objects or re-parsing explicit text states: objects up to 32 levels stay JSON objects, objects at 33+ levels
    /// (including nested arrays and depth > 64) serialize to JSON strings, and explicit JSON-like strings stay strings.
    /// </summary>
    [Theory]
    [InlineData(32, false, true)]
    [InlineData(33, false, false)]
    [InlineData(33, true, false)]
    [InlineData(65, false, false)]
    public async Task AskAsync_DirectCall_Enforces32LevelStructuredStateBoundary(int depth, bool leafIsArray, bool staysObject)
    {
        var handler = FakeJevHandler.Json(ThreeAnswers);
        System.Text.Json.Nodes.JsonNode current = leafIsArray
            ? new System.Text.Json.Nodes.JsonArray(1)
            : new System.Text.Json.Nodes.JsonObject { ["leaf"] = "ok" };
        for (int i = 1; i < depth; i++)
        {
            current = new System.Text.Json.Nodes.JsonObject { ["a"] = current };
        }

        var rootObject = (System.Text.Json.Nodes.JsonObject)current;
        await Client(handler).AskAsync(rootObject, ThreeQuestions, CancellationToken.None);

        using var body = JsonDocument.Parse(handler.Bodies[0]);
        var wireState = body.RootElement.GetProperty("state");
        if (staysObject)
        {
            Assert.Equal(JsonValueKind.Object, wireState.ValueKind);
        }
        else
        {
            Assert.Equal(JsonValueKind.String, wireState.ValueKind);
            string serialized = wireState.GetString()!;
            Assert.StartsWith("""{"a":""", serialized, StringComparison.Ordinal);
            Assert.Contains(leafIsArray ? "[1]" : """{"leaf":"ok"}""", serialized, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AskAsync_ExplicitTextStateLookingLikeJsonObject_StaysJsonString()
    {
        var handler = FakeJevHandler.Json(ThreeAnswers);
        const string jsonLikeText = """{"query":"Alpha","hits":[]}""";

        await Client(handler).AskAsync(jsonLikeText, ThreeQuestions, CancellationToken.None);

        using var body = JsonDocument.Parse(handler.Bodies[0]);
        var wireState = body.RootElement.GetProperty("state");
        Assert.Equal(JsonValueKind.String, wireState.ValueKind);
        Assert.Equal(jsonLikeText, wireState.GetString());
    }

    [Fact]
    public async Task AskAsync_AChoiceWithoutDescriptions_SendsNullCriteria()
    {
        var handler = FakeJevHandler.Json("""{ "model": "jev-1", "answers": { "pick": { "type": "choice", "choice": "b", "confidence": 1 } } }""");

        var result = await Client(handler).AskAsync("{}",
            [new ChoiceQuestion("pick", "Pick one.", new Dictionary<string, string?> { ["a"] = null, ["b"] = "the second" })],
            CancellationToken.None);

        Assert.Equal("b", result.Answers["pick"].Choice);
        Assert.Contains("\"criteria\":{\"a\":null,\"b\":\"the second\"}", handler.Bodies[0]);
    }

    /// <summary>A legend value that is not a string (criteria may be objects or arrays) is kept as its raw JSON text.</summary>
    [Fact]
    public async Task AskAsync_AStructuredLegendValue_IsKeptAsRawJson()
    {
        var handler = FakeJevHandler.Json("""
            { "model": "jev-1", "answers": { "effort": { "type": "score", "score": 1, "confidence": 0.9,
              "legend": { "0": "low", "1": { "description": "mid", "examples": ["a"] }, "2": ["high", "higher"], "3": 3 } } } }
            """);

        var result = await Client(handler).AskAsync("s", [new ScoreQuestion("effort", "How hard is it?", ["low", "mid", "high", "top"])],
            CancellationToken.None);

        var legend = result.Answers["effort"].Legend!;
        Assert.Equal("low", legend["0"]);
        Assert.Equal("""{ "description": "mid", "examples": ["a"] }""", legend["1"]);
        Assert.Equal("""["high", "higher"]""", legend["2"]);
        Assert.Equal("3", legend["3"]);
    }

    /// <summary>A failed status carries its <c>Retry-After</c>: the delay, or the date minus now (never negative).</summary>
    [Theory]
    [InlineData(429, "delta", 120.0)]
    [InlineData(529, "date", 90.0)]
    [InlineData(429, "past-date", 0.0)]
    [InlineData(503, "delta", 5.0)]
    [InlineData(429, null, null)]
    public async Task AskAsync_FailedStatus_CarriesItsRetryAfter(int status, string? header, double? seconds)
    {
        var clock = new FakeClock();
        var handler = new FakeJevHandler((_, _, _) =>
        {
            var response = FakeJevHandler.Response("""{ "error": "slow down" }""", (HttpStatusCode)status);
            response.Headers.RetryAfter = header switch
            {
                "delta" => new RetryConditionHeaderValue(TimeSpan.FromSeconds(status == 503 ? 5 : 120)),
                "date" => new RetryConditionHeaderValue(clock.GetUtcNow().AddSeconds(90)),
                "past-date" => new RetryConditionHeaderValue(clock.GetUtcNow().AddSeconds(-90)),
                _ => null
            };
            return Task.FromResult(response);
        });
        var client = new JevClient(new HttpClient(handler), Key, "jev-latest", time: clock);

        var ex = await Assert.ThrowsAsync<DecisionEngineException>(() => client.AskAsync("s", ThreeQuestions, CancellationToken.None));

        Assert.Equal(status, ex.StatusCode);
        Assert.Equal(seconds is { } s ? TimeSpan.FromSeconds(s) : null, ex.RetryAfter);
    }
}
