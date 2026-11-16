using System.Runtime.CompilerServices;
using System.Text.Json;
using CodeNinja.Config;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// A sub-agent's question in a one-shot <c>--output-format jsonl</c> run through <see cref="ProgramHarness"/>, with one
/// scripted client for the root, the child and the fork: the fork request is main's (its tools and system message, with
/// no tool choice), its events sit inside the child's <c>RequestInput</c> call, and the session log records it.
/// </summary>
[Collection("SequentialCli")]
public sealed class CommandLineQuestionTests : IDisposable
{
    private const string Question = "Which port should the dev server use?";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cn-cli-question-" + Guid.NewGuid().ToString("N"));
    private readonly string _projectRoot;
    private readonly string _stateHome;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");

    public CommandLineQuestionTests()
    {
        _projectRoot = Path.Combine(_root, "project");
        _stateHome = Path.Combine(_root, "state");
        Directory.CreateDirectory(Path.Combine(_projectRoot, ".codeninja"));
        File.WriteAllText(Path.Combine(_projectRoot, ".codeninja", "settings.json"), JsonSerializer.Serialize(new
        {
            defaultProfile = "t",
            providers = new { t = new { endpoint = "https://t.example.com", apiKey = "k" } },
            profiles = new[] { new { name = "t", type = "main", provider = "t", model = "tm" } },
            // Hermetic: no Jev requests even when TYPESAFE_API_KEY is set.
            jev = new { apiKey = "" }
        }, TestJson.Options));
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _projectRoot);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task AChildsQuestion_IsAnsweredByMainsFork_InsideTheChildsCall_AndLogged()
    {
        var client = new ScriptedClient();

        var run = await ProgramHarness.RunAsync(["-p", "go", "--output-format", "jsonl"], clientFactory: _ => client, stateHome: _stateHome);

        Assert.True(run.ExitCode == 0, run.Stderr);

        // The fork request is main's: no tool choice, main's tools in main's order with their schemas, main's system message.
        var fork = Assert.Single(client.Requests, r => r.Options?.ToolMode is NoneChatToolMode);
        var rootFirst = client.Requests.First(r => r.Options?.ToolMode is not NoneChatToolMode && !IsChild(r.Messages));
        Assert.Equal(ChatToolMode.None, fork.Options!.ToolMode);
        static string[] Tools(ChatOptions? options) =>
            options!.Tools!.OfType<AIFunctionDeclaration>().Select(t => t.Name + " " + t.JsonSchema.GetRawText()).ToArray();
        Assert.Equal(Tools(rootFirst.Options), Tools(fork.Options));
        Assert.Contains(Tools(fork.Options), t => t.StartsWith("RequestInput ", StringComparison.Ordinal));
        Assert.Equal(ChatRole.System, fork.Messages[0].Role);
        Assert.Equal(rootFirst.Messages[0].Text, fork.Messages[0].Text);
        // Every message but the last is main's last request's (the spawning one here): its stable prefix and history.
        static string[] Wire(IEnumerable<ChatMessage> messages) => messages.Select(m => m.Role + ": " + m.Text).ToArray();
        Assert.Equal(Wire(rootFirst.Messages), Wire(fork.Messages.Take(fork.Messages.Count - 1)));
        Assert.Equal(ChatRole.User, fork.Messages[^1].Role);
        Assert.Contains(Question, fork.Messages[^1].Text);

        var events = run.Stdout[..^1].Split('\n').Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();
        string sessionId = events[0].GetProperty("sessionId").GetString()!;
        string childId = sessionId + ".1";
        int call = Array.FindIndex(events, e => Type(e) == "toolCall" && Field(e, "name") == "RequestInput");
        Assert.True(call > 0, run.Stdout);
        Assert.Equal(childId, Field(events[call], "agentId"));
        string callId = Field(events[call], "id")!;

        Assert.Equal(["toolCall", "questionAsked", "usage", "questionResolved", "toolResult"], events[call..(call + 5)].Select(Type));
        Assert.All(events[call..(call + 5)], e => Assert.Equal(childId, Field(e, "agentId")));
        Assert.Equal(callId, Field(events[call + 1], "callId"));
        Assert.Equal(Question, Field(events[call + 1], "question"));
        Assert.Equal("fork", Field(events[call + 3], "source"));
        Assert.Equal("use port 8080", Field(events[call + 3], "answer"));
        Assert.Equal(callId, Field(events[call + 4], "id"));
        Assert.Equal("Answered on main's behalf: use port 8080", Field(events[call + 4], "result"));
        Assert.Equal("result", Type(events[^1]));
        Assert.Equal("root final", Field(events[^1], "text"));
        Assert.Equal("child final", client.ToolResult("spawn"));

        string log = Path.Combine(SessionPaths.GetSessionFolder(_projectRoot, _stateHome), sessionId + ".log.jsonl");
        var record = Assert.Single(SessionFiles.Lines(log), l => l.GetProperty("kind").GetString() == "question");
        Assert.Equal("agent-1", Field(record, "agent"));
        Assert.Equal(callId, Field(record, "callId"));
        Assert.Equal("answer", Field(record, "verdict"));
        Assert.Equal("fork", Field(record, "source"));
    }

    private static string Type(JsonElement e) => e.GetProperty("type").GetString()!;

    private static string? Field(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>A child's request: its system message holds the default sub-agent prompt.</summary>
    private static bool IsChild(IReadOnlyList<ChatMessage> messages) =>
        messages[0].Text.Contains("You are a fresh sub-agent", StringComparison.Ordinal);

    private sealed record Request(IReadOnlyList<ChatMessage> Messages, ChatOptions? Options);

    /// <summary>
    /// The root delegates and then answers; the child asks and then answers; the fork answers. Every request and every
    /// tool result is kept.
    /// </summary>
    private sealed class ScriptedClient : IChatClient
    {
        private readonly List<Request> _requests = [];
        private readonly Dictionary<string, string> _results = new(StringComparer.Ordinal);

        public Request[] Requests
        {
            get
            {
                lock (_requests) return _requests.ToArray();
            }
        }

        public string ToolResult(string callId)
        {
            lock (_results) return _results[callId];
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var list = messages.ToList();
            lock (_requests) _requests.Add(new Request(list, options));
            lock (_results)
            {
                foreach (var result in list.SelectMany(m => m.Contents).OfType<FunctionResultContent>())
                    _results[result.CallId] = result.Result?.ToString() ?? "";
            }

            await Task.Yield();
            bool answered = list.Any(m => m.Role == ChatRole.Tool);
            object step = options?.ToolMode is NoneChatToolMode
                ? "ANSWER: use port 8080"
                : (IsChild(list), answered) switch
                {
                    (false, false) => new FunctionCallContent("spawn", "Agent",
                        new Dictionary<string, object?> { ["description"] = "configure server", ["prompt"] = "set up the dev server" }),
                    (true, false) => new FunctionCallContent("ask", "RequestInput", new Dictionary<string, object?> { ["question"] = Question }),
                    (true, true) => "child final",
                    _ => "root final"
                };
            yield return step is FunctionCallContent call
                ? new ChatResponseUpdate(ChatRole.Assistant, [call]) { MessageId = "m-" + call.CallId }
                : new ChatResponseUpdate(ChatRole.Assistant, (string)step) { MessageId = "m-" + Guid.NewGuid().ToString("N") };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
