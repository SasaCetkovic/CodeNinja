using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The REPL's tool pipeline over recorded Chat Completions streams: an invalid call that outlives its repairs is answered
/// through the choke point, and an edit-mode turn's Write, Edit and Bash calls change the disk and commit their results in
/// order before the final answer.
/// </summary>
public sealed class ReplRepairPipelineTests : IDisposable
{
    private readonly string _projectRoot = Directory.CreateTempSubdirectory("cn-repair-project-").FullName;
    private readonly string _sessionFolder = Path.Combine(Path.GetTempPath(), "cn-repair-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Directory.Delete(_projectRoot, recursive: true);
        if (Directory.Exists(_sessionFolder)) Directory.Delete(_sessionFolder, recursive: true);
    }

    /// <summary>
    /// Answers request <c>i</c> with the SSE chunks of <c>responses[i]</c> and records every request body.
    /// </summary>
    private sealed class ScriptedHandler(params string[][] responses) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            var chunks = responses[Bodies.Count - 1];
            var sse = string.Concat(chunks.Select(c => $"data: {c}\n\n")) + "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private static string Content(string text) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text } } } }, TestJson.Options);

    private static string Reasoning(string text) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { reasoning_content = text } } } }, TestJson.Options);

    private static string FooCall(string id) =>
        "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"" + id +
        "\",\"type\":\"function\",\"function\":{\"name\":\"Foo\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}]}";

    private static string ToolCall(string id, string name, object arguments) =>
        JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    delta = new
                    {
                        tool_calls = new[]
                        {
                            new { index = 0, id, type = "function", function = new { name, arguments = JsonSerializer.Serialize(arguments, TestJson.Options) } }
                        }
                    },
                    finish_reason = "tool_calls"
                }
            }
        }, TestJson.Options);

    private static IEnumerable<string> Keys(JsonElement element) =>
        element.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal);

    private static Settings CreateSettings(int? maxRepairs = null) => new(
        DefaultProfile: "p",
        Profiles: new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
        {
            ["p"] = new Profile(ModelId: "m", Provider: new ProviderSettings("https://p.example.com", "k"), PromptVariant: "glm")
        },
        Providers: maxRepairs == null ? null : new ProvidersSettings(maxRepairs),
        Tools: new ToolSettings(MaxIterations: 5),
        Jev: new JevSettings(ApiKey: ""));

    private Task<Repl> CreateReplAsync(ScriptedHandler handler, Settings settings, AgentMode mode = AgentMode.Ask) =>
        TestRepl.CreateAsync(_projectRoot, settings, settings.Profiles!["p"],
            new ConsoleTerminal(new StringReader("what is here?\n/exit\n"), new StringWriter(), new StringWriter()),
            new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p), SessionFolder = _sessionFolder, InitialMode = mode });

    /// <summary>The messages the session file records.</summary>
    private IReadOnlyList<ChatMessage> Transcript() => SessionFiles.Transcript(SessionFiles.Single(_sessionFolder));

    private static List<FunctionResultContent> Results(IReadOnlyList<ChatMessage> transcript) =>
        transcript.Where(m => m.Role == ChatRole.Tool).SelectMany(m => m.Contents.OfType<FunctionResultContent>()).ToList();

    [Fact]
    public async Task RepairsExhausted_InvalidToolCallAnsweredThroughChokePoint()
    {
        // Distinct constants: the replayed entry must carry exactly the surviving attempt's reasoning, with nothing from
        // the discarded attempt joined on.
        const string discardedReasoning = "Foo looks like the right tool.";
        const string reasoningText = "Foo should answer this.";
        var handler = new ScriptedHandler(
            [Reasoning(discardedReasoning), FooCall("call_a")],
            [Reasoning(reasoningText), ToolCall("call_b", "Foo", new { path = "README.md" })],
            [Content("ok")]);
        await using (var repl = await CreateReplAsync(handler, CreateSettings(maxRepairs: 1)))
        {
            await repl.RunAsync();
        }

        Assert.Equal(3, handler.Bodies.Count);
        Assert.DoesNotContain(discardedReasoning, handler.Bodies[2]);

        using var third = JsonDocument.Parse(handler.Bodies[2]);
        var messages = third.RootElement.GetProperty("messages").EnumerateArray().ToList();

        var tool = Assert.Single(messages, m => m.GetProperty("role").GetString() == "tool");
        Assert.StartsWith("error: unknown tool 'Foo'", tool.GetProperty("content").GetString());
        Assert.Equal(["content", "role", "tool_call_id"], Keys(tool));
        Assert.Equal("call_b", tool.GetProperty("tool_call_id").GetString());

        // Only the surviving attempt's assistant message is replayed; the discarded one (call_a) is not.
        var assistant = Assert.Single(messages, m => m.GetProperty("role").GetString() == "assistant");
        Assert.DoesNotContain("call_a", assistant.GetRawText());

        // The tool result directly follows the assistant entry that carries its call.
        Assert.Equal(messages.FindIndex(m => m.GetProperty("role").GetString() == "assistant") + 1,
            messages.FindIndex(m => m.GetProperty("role").GetString() == "tool"));

        // The replayed assistant entry keeps the shape the DW-4 live probe saw accepted on five targets across two
        // providers (four Fireworks models and Moonshot's api.moonshot.ai); see docs/model-profiles.md (Provider
        // findings). A deliberate change to this shape needs a fresh live probe before this test is updated.
        Assert.Equal(["content", "reasoning_content", "role", "tool_calls"], Keys(assistant));
        Assert.Equal(JsonValueKind.Null, assistant.GetProperty("content").ValueKind);
        Assert.Equal(reasoningText, assistant.GetProperty("reasoning_content").GetString());

        var call = Assert.Single(assistant.GetProperty("tool_calls").EnumerateArray());
        Assert.Equal(["function", "id", "type"], Keys(call));
        Assert.Equal("call_b", call.GetProperty("id").GetString());
        Assert.Equal("function", call.GetProperty("type").GetString());

        var function = call.GetProperty("function");
        Assert.Equal(["arguments", "name"], Keys(function));
        Assert.Equal("InvalidToolCall", function.GetProperty("name").GetString());

        // Parsed, not compared as text: the serializer writes each quote inside raw as \u0022, as the DW-4 captures show.
        var argumentsElement = function.GetProperty("arguments");
        Assert.Equal(JsonValueKind.String, argumentsElement.ValueKind);
        using var arguments = JsonDocument.Parse(argumentsElement.GetString()!);
        Assert.Equal(JsonValueKind.Object, arguments.RootElement.ValueKind);
        Assert.Equal(["name", "raw"], Keys(arguments.RootElement));
        Assert.Equal("Foo", arguments.RootElement.GetProperty("name").GetString());
        Assert.Equal("{\"path\":\"README.md\"}", arguments.RootElement.GetProperty("raw").GetString());

        // The replayed InvalidToolCall is never offered to the model as a tool.
        var toolNames = third.RootElement.GetProperty("tools").EnumerateArray()
            .Select(t => t.GetProperty("function").GetProperty("name").GetString()).ToList();
        Assert.Contains("Read", toolNames);
        Assert.DoesNotContain("InvalidToolCall", toolNames);

        var transcript = Transcript();
        var committed = Assert.Single(Results(transcript));
        Assert.StartsWith("error:", committed.Result?.ToString());
        Assert.Equal("ok", transcript[^1].Text);

        // The session log: one retry line for the discarded attempt (its reasoning and call_a), beside the three
        // provider lines.
        var lines = File.ReadAllLines(Assert.Single(Directory.GetFiles(_sessionFolder, "*.log.jsonl")))
            .Select(l => JsonDocument.Parse(l).RootElement).ToList();
        var retry = Assert.Single(lines, l => l.GetProperty("kind").GetString() == "retry");
        Assert.Equal(1, retry.GetProperty("attempt").GetInt32());
        Assert.Equal(discardedReasoning, retry.GetProperty("reasoning").GetString());
        Assert.Equal("call_a", Assert.Single(retry.GetProperty("calls").EnumerateArray()).GetProperty("callId").GetString());
        Assert.Equal(3, lines.Count(l => l.GetProperty("kind").GetString() == "provider"));
    }

    [Fact]
    public async Task EditTurn_WriteEditAndBash_ChangeTheDisk_AndCommitTheirResultsInOrderBeforeTheAnswer()
    {
        string a = Path.Combine(_projectRoot, "sub", "a.txt");
        string b = Path.Combine(_projectRoot, "b.txt");
        File.WriteAllText(b, "old value\n");
        var handler = new ScriptedHandler(
            [ToolCall("call_w", "Write", new { file_path = a, content = "new value\n" })],
            [ToolCall("call_e", "Edit", new { file_path = b, old_string = "old", new_string = "new" })],
            [ToolCall("call_b", "Bash", new { command = "grep -q new sub/a.txt && grep -q new b.txt && echo PASS" })],
            [Content("all checks pass")]);
        await using (var repl = await CreateReplAsync(handler, CreateSettings(), AgentMode.Edit))
        {
            await repl.RunAsync();
        }

        Assert.Equal("new value\n", File.ReadAllText(a));
        Assert.Equal("new value\n", File.ReadAllText(b));

        var transcript = Transcript();
        var results = Results(transcript);
        Assert.Equal(["call_w", "call_e", "call_b"], results.Select(r => r.CallId));
        Assert.DoesNotContain(results, r => r.Result?.ToString()?.StartsWith("error", StringComparison.Ordinal) == true);
        Assert.StartsWith("PASS\n", results[2].Result?.ToString());

        int bashIndex = transcript.ToList().FindIndex(m => m.Contents.OfType<FunctionResultContent>().Any(r => r.CallId == "call_b"));
        Assert.True(bashIndex >= 0 && bashIndex < transcript.Count - 1);
        Assert.Equal(ChatRole.Assistant, transcript[^1].Role);
        Assert.Equal("all checks pass", transcript[^1].Text);
    }
}
