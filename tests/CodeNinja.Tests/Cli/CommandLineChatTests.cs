using System.Runtime.CompilerServices;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Session;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The session chat across processes through <see cref="ProgramHarness"/>: a <c>-p</c> run posts with <c>ChatPost</c>,
/// and <c>codeninja --resume &lt;id&gt;</c> in a REPL gets the full history back from <c>ChatRead</c>.
/// </summary>
[Collection("SequentialCli")]
public sealed class CommandLineChatTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cn-cli-chat-" + Guid.NewGuid().ToString("N"));
    private readonly string _projectRoot;
    private readonly string _stateHome;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");

    public CommandLineChatTests()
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
    public async Task Resume_FromTheCommandLine_RestoresTheChat_SoChatReadReturnsTheHistory()
    {
        var client = new ScriptedClient(
            new FunctionCallContent("post-1", "ChatPost", new Dictionary<string, object?> { ["text"] = "remember me" }),
            "posted",
            new FunctionCallContent("read-1", "ChatRead", new Dictionary<string, object?>()),
            "read");

        var first = await ProgramHarness.RunAsync(["-p", "post it"], clientFactory: _ => client, stateHome: _stateHome);
        Assert.True(first.ExitCode == 0, first.Stderr);
        string sessionFolder = SessionPaths.GetSessionFolder(_projectRoot, _stateHome);
        string id = SessionFiles.IdOf(SessionFiles.Single(sessionFolder));
        Assert.True(File.Exists(SessionChat.PathFor(SessionChat.FolderFor(_projectRoot), id)));

        var second = await ProgramHarness.RunAsync(["--resume", id], typedLines: ["read it"], clientFactory: _ => client, stateHome: _stateHome);

        Assert.True(second.ExitCode == 0, second.Stderr);
        string read = client.ToolResult("read-1");
        Assert.StartsWith("Agents: main (you, running)\n{\"id\":1,", read);
        Assert.Contains("\"sender\":\"main\",\"mentions\":[],\"text\":\"remember me\"", read);
    }

    /// <summary>
    /// Answers each request with the next scripted step: a text, or one tool call. Every request's tool results are kept.
    /// </summary>
    private sealed class ScriptedClient(params object[] steps) : IChatClient
    {
        private readonly Queue<object> _steps = new(steps);
        private readonly Dictionary<string, string> _results = new(StringComparer.Ordinal);

        public string ToolResult(string callId)
        {
            lock (_results) return _results[callId];
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            lock (_results)
            {
                foreach (var result in messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>())
                    _results[result.CallId] = result.Result?.ToString() ?? "";
            }

            await Task.Yield();
            object step;
            lock (_steps) step = _steps.Count > 0 ? _steps.Dequeue() : "ok";
            yield return step is FunctionCallContent call
                ? new ChatResponseUpdate(ChatRole.Assistant, [call]) { MessageId = "m-" + call.CallId }
                : new ChatResponseUpdate(ChatRole.Assistant, (string)step) { MessageId = "m-" + step };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
