using System.Text.Json;
using CodeNinja.Tests.Lsp;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// AD-18 through <see cref="Program.Main"/>: the REPL owns the session's language servers, and ending the run shuts them
/// down. The project settings point <c>lsp.servers.go</c> at the fake server, and a scripted model calls <c>LSP</c>.
/// </summary>
[Collection("SequentialCli")]
public sealed class ReplLspLifecycleTests : IDisposable
{
    private readonly FakeLspServer _fake = new();
    private readonly string _stateHome = Directory.CreateTempSubdirectory("cn-lsp-state-").FullName;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");

    public ReplLspLifecycleTests()
    {
        _fake.Write("greet.go", "package main\n\nfunc Greet(name string) string {\n\treturn name\n}\n");
        _fake.SetOptions(new() { ["results"] = new Dictionary<string, object?> { ["textDocument/hover"] = new { contents = "from the fake" } } });
        var server = _fake.ServerSettings;
        _fake.Write(".codeninja/settings.json", JsonSerializer.Serialize(new
        {
            defaultProfile = "mock",
            providers = new { mock = new { endpoint = "https://mock.example.com", apiKey = "mock-key" } },
            profiles = new[] { new { name = "mock", type = "main", provider = "mock", model = "mock-model" } },
            lsp = new { servers = new { go = new { command = server.Command, args = server.Args } } }
        }, TestJson.Options));
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _fake.Root);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        _fake.Dispose();
        Directory.Delete(_stateHome, recursive: true);
    }

    [Fact]
    public async Task AOneShotRun_StartsTheConfiguredServer_AndShutsItDownWhenTheSessionEnds()
    {
        string? toolResult = null;

        var result = await ProgramHarness.RunAsync(["-p", "hover over Greet"],
            clientFactory: _ => new HoverThenAnswer(_fake.PathOf("greet.go"), text => toolResult = text), stateHome: _stateHome);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("from the fake", toolResult);
        Assert.Contains("LSP hover greet.go:3", result.Stderr);
        int pid = Assert.Single(_fake.Events("start")).GetProperty("pid").GetInt32();
        var methods = _fake.Messages.Where(m => m.TryGetProperty("method", out _)).Select(m => m.GetProperty("method").GetString()).ToList();
        Assert.Equal(["shutdown", "exit"], methods[^2..]);
        Assert.False(FakeLspServer.ProcessRunning(pid));
    }

    /// <summary>Calls <c>LSP hover</c> on the first request, then answers with text once the tool result is in.</summary>
    private sealed class HoverThenAnswer(string path, Action<string?> toolResult) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotImplementedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var result = messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().FirstOrDefault();
            if (result is null)
            {
                yield return new ChatResponseUpdate
                {
                    Role = ChatRole.Assistant,
                    Contents =
                    [
                        new FunctionCallContent("call_1", "LSP", new Dictionary<string, object?>
                        {
                            ["operation"] = "hover", ["file_path"] = path, ["line"] = 3, ["symbol"] = "Greet"
                        })
                    ]
                };
                yield break;
            }

            toolResult(result.Result?.ToString());
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("done")] };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
