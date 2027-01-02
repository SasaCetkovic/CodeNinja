using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Session;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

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

    [Theory]
    [InlineData("chat-completions", "/chat/completions")]
    [InlineData("responses", "/responses")]
    [InlineData("anthropic", "/v1/messages")]
    public async Task ResourcePath_IsAppendedOnceBeforeTheQueryAndFragment(string protocol, string resource)
    {
        const string prefix = "https://gw.example/team%2Ftenant";
        const string suffix = "?api-version=1&route=foo%2Fbar/&route=other/#here/";
        foreach (var endpoint in new[] { prefix, prefix + "/", prefix + resource, prefix + resource + "/" })
        {
            var handler = ResponsesHandler.Streams(Answer(protocol));
            using var http = new HttpClient(handler);
            using var client = Client(http, new Profile(Model: "m", Endpoint: endpoint + suffix, Protocol: protocol));
            await client.GetResponseAsync([new ChatMessage(ChatRole.User, "go")]);

            Assert.Equal(prefix + resource + suffix, Assert.Single(handler.Requests).Uri.AbsoluteUri);
        }
    }

    [Theory]
    [InlineData("chat-completions", "messages")]
    [InlineData("responses", "instructions")]
    [InlineData("anthropic", "system")]
    public async Task SystemPrompt_LiteralWireContentAndBodyExtraPrecedence(string protocol, string field)
    {
        const string literal = "  --α \r\n\"literal\" $HOME\t\n";
        var parts = new PrefixParts("variant", "instructions", "map", "catalog", "type", "root") { SystemPromptOverride = literal };
        var profile = new Profile(Model: "m", Endpoint: "https://gw.example", Protocol: protocol,
            Extras: new() { [field] = JsonElement.Parse("null"), ["other"] = JsonElement.Parse("42") });
        Assert.Null(ProtocolClientSupport.SystemPromptConflict(profile));
        Assert.Null(ProtocolClientSupport.SystemPromptConflict(profile with { Extras = new() { [field] = default, [field.ToUpperInvariant()] = JsonElement.Parse("1") } }));
        var handler = ResponsesHandler.Streams(Answer(protocol), Answer(protocol));
        using var http = new HttpClient(handler);
        using var client = Client(http, profile);
        await client.GetResponseAsync([PromptAssembler.BuildStablePrefix(parts), new ChatMessage(ChatRole.User, "task")]);
        var body = Assert.Single(handler.Requests).Json();
        Assert.Equal(42, body.GetProperty("other").GetInt32());
        var wire = body.GetProperty(field);
        if (field == "messages")
        {
            Assert.Equal("system", wire[0].GetProperty("role").GetString());
            wire = wire[0].GetProperty("content");
        }
        Assert.Equal(literal, wire.GetString());

        var replacement = JsonElement.Parse(field == "messages" ? """[{"role":"user","content":"replacement"}]""" : "\"replacement\"");
        var replacing = profile with { Extras = new() { [field] = replacement } };
        Assert.Equal($"--system-prompt conflicts with extras.{field}.", ProtocolClientSupport.SystemPromptConflict(replacing));
        using var normal = Client(http, replacing);
        await normal.GetResponseAsync([new ChatMessage(ChatRole.System, "default"), new ChatMessage(ChatRole.User, "task")]);
        Assert.True(JsonElement.DeepEquals(replacement, handler.Requests[1].Json().GetProperty(field)));
    }

    [Fact]
    public void CustomOrigin_NormalizesOnlyThePath_NotTheQuery()
    {
        var profile = new Profile(Model: "m", Endpoint: "https://gw.example/team/?value=a");
        var origin = ProtocolClientSupport.OriginFor(profile);

        Assert.Equal(origin, ProtocolClientSupport.OriginFor(profile with { Endpoint = "https://gw.example/team?value=a" }));
        Assert.NotEqual(origin, ProtocolClientSupport.OriginFor(profile with { Endpoint = "https://gw.example/team/?value=a/" }));
    }

    [Fact]
    public void LiteralModelName_CannotImpersonateAnOverrideFingerprint()
    {
        var profile = new Profile(Model: "nominal", Extras: new() { ["model"] = JsonElement.Parse("\"other\"") });
        var digest = ProtocolClientSupport.OriginFor(profile).Split('|')[1];
        var literal = ProtocolClientSupport.OriginFor(profile with { Model = digest, Extras = null }).Split('|')[1];

        Assert.False(ProtocolClientSupport.SameModel(literal, digest));
    }

    [Theory]
    [InlineData("chat-completions")]
    [InlineData("responses")]
    [InlineData("anthropic")]
    public async Task ModelExtra_StampsOpaqueWireOrigin_WithoutChangingRequestedModelInUsage(string protocol)
    {
        var profile = new Profile(Model: "nominal", Endpoint: "https://gw.example", Protocol: protocol, Extras: new() { ["model"] = JsonElement.Parse("\"expanded-model\"") });
        var handler = ResponsesHandler.Streams(Answer(protocol), Answer(protocol));
        using var http = new HttpClient(handler);
        using var client = Client(http, profile);
        var calls = new List<ProviderCallRecord>();
        using var diagnostics = new ProviderDiagnosticsChatClient(client, NullLogger<ProviderDiagnosticsChatClient>.Instance, calls.Add);
        var options = new ChatOptions { ModelId = "requested" };
        ChatMessage[] messages = [new(ChatRole.User, "go")];
        var origin = ProtocolClientSupport.OriginFor(profile);
        Assert.DoesNotContain("expanded-model", origin);
        Assert.Contains("|cn-model-v1:", origin);

        await foreach (var update in diagnostics.GetStreamingResponseAsync(messages, options))
        {
            Assert.Equal("requested", update.ModelId);
            Assert.Equal(origin, update.AdditionalProperties!["cn.origin"]);
        }

        Assert.Equal("requested", Assert.Single(calls).Model);
        var collected = await client.GetResponseAsync(messages, options);
        Assert.Equal("requested", collected.ModelId);
        Assert.Equal(origin, collected.AdditionalProperties!["cn.origin"]);
        Assert.Equal(origin, Assert.Single(collected.Messages).AdditionalProperties!["cn.origin"]);
        Assert.All(handler.Requests, r => Assert.Equal("expanded-model", r.Json().GetProperty("model").GetString()));
    }

    private static ProtocolChatClient Client(HttpClient http, Profile profile) => profile.Protocol switch
    {
        Profile.ResponsesProtocol => new ResponsesClient(http, profile),
        Profile.AnthropicProtocol => new AnthropicMessagesClient(http, profile),
        _ => new ChatCompletionsClient(http, profile)
    };

    private static string Answer(string protocol) => protocol switch
    {
        Profile.ResponsesProtocol => ResponsesFixtures.Read("answer"),
        Profile.AnthropicProtocol => AnthropicFixtures.Events(AnthropicFixtures.Start, AnthropicFixtures.MessageDelta("end_turn"), AnthropicFixtures.Stop),
        _ => $"data: {Chunk}\n\ndata: [DONE]\n\n"
    };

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
