using System.Net;
using System.Text;
using CodeNinja.Config;
using CodeNinja.Providers;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Providers;

/// <summary>
///     What the protocol clients share since B1: one request body per request, built once and kept across retries (A18),
///     and the origin stamp and message id every update of an attempt carries.
/// </summary>
public sealed class ProtocolClientSharedTests
{
    private const string Chunk = """{"choices":[{"delta":{"content":"hello"},"finish_reason":"stop"}]}""";

    [Theory]
    [InlineData("responses", "reasoning", "{\"effort\":\"low\"}", "low")]
    [InlineData("responses", "reasoning", "{\"summary\":\"auto\"}", null)]
    [InlineData("anthropic", "output_config", "{\"effort\":\"max\"}", "max")]
    public void EffortOverride_UsesOnlyTheNestedLevelWhenAnExtraReplacesTheWholeField(string protocol, string field, string json, string? expected)
    {
        var profile = new Profile(Model: "m", Endpoint: "https://example.com/v1", Protocol: protocol, Effort: "high", Extras: new() { [field] = System.Text.Json.JsonElement.Parse(json) });
        using var http = new HttpClient();
        using ProtocolChatClient client = protocol == "responses" ? new ResponsesClient(http, profile) : new AnthropicMessagesClient(http, profile);

        Assert.Equal(field, client.EffortOverride?.Key);
        Assert.Equal(expected, client.EffortOverride?.Level);
    }

    [Fact]
    public async Task ChatCompletions_Retry_SendsOneBody_BuiltOnce_AsUtf8Json()
    {
        var bodies = new List<string>();
        var contentTypes = new List<string?>();
        using var client = Client(async (request, ct) =>
        {
            bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            contentTypes.Add(request.Content.Headers.ContentType?.ToString());

            return bodies.Count == 1 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Sse(Chunk);
        });
        var messages = new CountingMessages([new ChatMessage(ChatRole.User, "héllo <b>")]);

        await foreach (var _ in client.GetStreamingResponseAsync(messages))
        {
        }

        Assert.Equal(1, messages.Enumerations);
        Assert.Equal(2, bodies.Count);
        Assert.Equal(bodies[0], bodies[1]);
        Assert.Contains("h\\u00E9llo \\u003Cb\\u003E", bodies[0]);
        Assert.All(contentTypes, type => Assert.Equal("application/json; charset=utf-8", type));
    }

    [Fact]
    public async Task EveryUpdateOfAStream_CarriesTheOriginStamp_AndTheAttemptsOneMessageId()
    {
        using var client = Client((_, _) => Task.FromResult(Sse(
            """{"choices":[{"delta":{"reasoning_content":"think"}}]}""",
            """{"choices":[{"delta":{"content":"hi"}}]}""",
            """{"choices":[{"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":3}}""")));

        var first = await Collect(client);
        var second = await Collect(client);

        Assert.True(first.Count >= 3);
        Assert.All(first.Concat(second), u => Assert.Equal("deepseek|m|chat-completions", u.AdditionalProperties!["cn.origin"]));
        Assert.False(string.IsNullOrEmpty(first[0].MessageId));
        Assert.Single(first.Select(u => u.MessageId).Distinct());
        Assert.Single(second.Select(u => u.MessageId).Distinct());
        Assert.NotEqual(first[0].MessageId, second[0].MessageId);
    }

    private static ChatCompletionsClient Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
    {
        return new ChatCompletionsClient(new HttpClient(new Handler(send)),
            new Profile(Model: "m", Endpoint: "https://api.deepseek.com/v1"), initialBackoff: TimeSpan.Zero,
            disposeHttpClient: true);
    }

    private static async Task<List<ChatResponseUpdate>> Collect(IChatClient client)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "go")])) updates.Add(update);

        return updates;
    }

    private static HttpResponseMessage Sse(params string[] chunks)
    {
        var body = new StringBuilder();
        foreach (var chunk in chunks) body.Append("data: ").Append(chunk).Append("\n\n");
        body.Append("data: [DONE]\n\n");

        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body.ToString()));
        content.Headers.ContentType = new("text/event-stream");

        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return send(request, cancellationToken);
        }
    }

    /// <summary>Messages that count how often the client enumerates them.</summary>
    private sealed class CountingMessages(IReadOnlyList<ChatMessage> messages) : IEnumerable<ChatMessage>
    {
        public int Enumerations { get; private set; }

        public IEnumerator<ChatMessage> GetEnumerator()
        {
            Enumerations++;

            return messages.GetEnumerator();
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
