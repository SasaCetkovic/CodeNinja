using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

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
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text } } } });

    private static string Reasoning(string text) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { reasoning_content = text } } } });

    private static string FooCall(string id) =>
        "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"" + id +
        "\",\"type\":\"function\",\"function\":{\"name\":\"Foo\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}]}";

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

    private Task<Repl> CreateReplAsync(ScriptedHandler handler, Settings settings, StringWriter stdout, string? projectRoot = null, AgentMode mode = AgentMode.Ask) =>
        Repl.CreateAsync(projectRoot ?? _projectRoot, settings, settings.Profiles!["p"],
            new ConsoleTerminal(new StringReader("what is here?\n/exit\n"), stdout, new StringWriter()),
            new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p), SessionFolder = _sessionFolder, InitialMode = mode });

    [Fact]
    public async Task UnknownTool_RetriedThenAnswered_PrintsRetryAndLogsDiagnostic()
    {
        var handler = new ScriptedHandler(
            [Content("partial"), FooCall("call_a")],
            [Content("done")]);
        var stdout = new StringWriter();
        var repl = await CreateReplAsync(handler, CreateSettings(), stdout);

        await repl.RunAsync();

        Assert.Equal(2, handler.Bodies.Count);

        string output = stdout.ToString();
        int partial = output.IndexOf("partial", StringComparison.Ordinal);
        int retry = output.IndexOf("↻ retrying: unknown tool 'Foo'", StringComparison.Ordinal);
        int done = output.IndexOf("done", StringComparison.Ordinal);
        Assert.True(partial >= 0 && retry > partial && done > retry, output);

        var transcript = repl.Session.Transcript;
        Assert.Equal([ChatRole.User, ChatRole.Assistant], transcript.Select(m => m.Role));
        Assert.Equal("done", transcript[1].Text);

        string logPath = Path.Combine(_sessionFolder, repl.Session.SessionId + ".log.jsonl");
        // Filter by kind: without a hermetic home the real user skills may add a skill.hint jev event; each attempt
        // also logs its own provider event.
        var lines = File.ReadAllLines(logPath);
        Assert.Equal(2, lines.Count(l => l.Contains("\"kind\":\"provider\"", StringComparison.Ordinal)));
        string line = Assert.Single(lines, l => !l.Contains("\"kind\":\"jev\"", StringComparison.Ordinal)
            && !l.Contains("\"kind\":\"provider\"", StringComparison.Ordinal));
        Assert.Contains("\"kind\":\"retry\"", line);
        Assert.Contains("partial", line);
        Assert.Contains("Foo", line);
        using var doc = JsonDocument.Parse(line);
        Assert.Equal(repl.Session.SessionId, doc.RootElement.GetProperty("session").GetString());
        Assert.True(doc.RootElement.TryGetProperty("ts", out _));
    }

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
        var repl = await CreateReplAsync(handler, CreateSettings(maxRepairs: 1), new StringWriter());

        await repl.RunAsync();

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

        var toolNames = third.RootElement.GetProperty("tools").EnumerateArray()
            .Select(t => t.GetProperty("function").GetProperty("name").GetString()).ToList();
        Assert.Equal(["Agent", "Bash", "Delete", "Edit", "Glob", "Grep", "Read", "Search", "Skill", "Symbols", "Write"], toolNames);

        var committed = repl.Session.Transcript
            .Where(m => m.Role == ChatRole.Tool)
            .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Single();
        Assert.StartsWith("error:", committed.Result as string);
        Assert.Equal("ok", repl.Session.Transcript[^1].Text);
    }

    [Fact]
    public async Task ToolsParameter_ListsOnlyBuiltInTools()
    {
        var handler = new ScriptedHandler([Content("ok")]);
        var repl = await CreateReplAsync(handler, CreateSettings(), new StringWriter());

        await repl.RunAsync();

        using var doc = JsonDocument.Parse(Assert.Single(handler.Bodies));
        var toolNames = doc.RootElement.GetProperty("tools").EnumerateArray()
            .Select(t => t.GetProperty("function").GetProperty("name").GetString());
        Assert.Equal(["Agent", "Bash", "Delete", "Edit", "Glob", "Grep", "Read", "Search", "Skill", "Symbols", "Write"], toolNames);
        Assert.Equal(["Agent", "Bash", "Delete", "Edit", "Glob", "Grep", "Read", "Search", "Skill", "Symbols", "Write"], repl.Tools.Select(t => t.Name));
    }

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
                            new { index = 0, id, type = "function", function = new { name, arguments = JsonSerializer.Serialize(arguments) } }
                        }
                    },
                    finish_reason = "tool_calls"
                }
            }
        });

    [Fact]
    public async Task WriteThenEdit_ThroughReplFiccAndChokePoint_ChangesFileOnDisk()
    {
        string dir = Path.Combine(Path.GetTempPath(), "cn-e2e-" + Guid.NewGuid().ToString("N"));
        string file = Path.Combine(dir, "sub", "hello.txt");
        try
        {
            var handler = new ScriptedHandler(
                [ToolCall("call_w", "Write", new { file_path = file, content = "hello world\n" })],
                [ToolCall("call_e", "Edit", new { file_path = file, old_string = "world", new_string = "there" })],
                [Content("done")]);
            Directory.CreateDirectory(dir);
            var repl = await CreateReplAsync(handler, CreateSettings(), new StringWriter(), dir, AgentMode.Edit);

            await repl.RunAsync();

            Assert.Equal("hello there\n", File.ReadAllText(file));
            var results = repl.Session.Transcript
                .Where(m => m.Role == ChatRole.Tool)
                .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
                .ToList();
            Assert.Equal(["call_w", "call_e"], results.Select(r => r.CallId));
            Assert.Equal($"File created successfully at: {file}", results[0].Result as string);
            Assert.Equal($"The file {file} has been updated (1 replacement).", results[1].Result as string);
            Assert.Equal("done", repl.Session.Transcript[^1].Text);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task EditTwoFilesThenBashCheck_ThroughReplFiccAndChokePoint_RecordsResultBeforeAnswer()
    {
        string root = Path.Combine(Path.GetTempPath(), "cn-e2e-bash-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string a = Path.Combine(root, "a.txt");
        string b = Path.Combine(root, "b.txt");
        File.WriteAllText(b, "old value\n");
        try
        {
            var handler = new ScriptedHandler(
                [ToolCall("call_w", "Write", new { file_path = a, content = "new value\n" })],
                [ToolCall("call_e", "Edit", new { file_path = b, old_string = "old", new_string = "new" })],
                [ToolCall("call_b", "Bash", new { command = "grep -q new a.txt && grep -q new b.txt && echo PASS" })],
                [Content("all checks pass")]);
            var repl = await CreateReplAsync(handler, CreateSettings(), new StringWriter(), root, AgentMode.Edit);

            await repl.RunAsync();

            Assert.Equal("new value\n", File.ReadAllText(a));
            Assert.Equal("new value\n", File.ReadAllText(b));

            var transcript = repl.Session.Transcript;
            var results = transcript
                .Where(m => m.Role == ChatRole.Tool)
                .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
                .ToList();
            Assert.Equal(["call_w", "call_e", "call_b"], results.Select(r => r.CallId));
            Assert.Equal("PASS\nexit code: 0", results[2].Result as string);

            int bashIndex = transcript.ToList().FindIndex(m => m.Contents.OfType<FunctionResultContent>().Any(r => r.CallId == "call_b"));
            Assert.True(bashIndex >= 0 && bashIndex < transcript.Count - 1);
            Assert.Equal(ChatRole.Assistant, transcript[^1].Role);
            Assert.Equal("all checks pass", transcript[^1].Text);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
