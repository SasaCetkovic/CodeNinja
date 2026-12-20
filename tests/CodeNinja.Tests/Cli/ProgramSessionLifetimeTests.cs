using System.Runtime.CompilerServices;
using System.Text.Json;
using CodeNinja.CodeIntel;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Exceptions;
using CodeNinja.Tests.Mcp;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// How an interactive session ends, through <see cref="ProgramHarness"/>: the application's shutdown token reaches the
/// session, and Ctrl+D during the startup load, Ctrl+C on an empty line and a Ctrl+C during a turn each end exactly what
/// they should. Each project configures one stdio MCP server, so a test can see the REPL disposed its own connections.
/// </summary>
[Collection("SequentialCli")]
public sealed class ProgramSessionLifetimeTests : IDisposable
{
    private static readonly ConsoleKeyInfo Enter = new('\r', ConsoleKey.Enter, false, false, false);
    private static readonly ConsoleKeyInfo CtrlC = new('\u0003', ConsoleKey.C, false, false, true);

    private readonly string _root = Directory.CreateTempSubdirectory("cn-session-lifetime-").FullName;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private readonly StdioMcpFixture _mcp = new();

    private string Project => Path.Combine(_root, "project");
    private string StateHome => Path.Combine(_root, "state");
    private string SessionFolder => SessionPaths.GetSessionFolder(Project, StateHome);

    public ProgramSessionLifetimeTests()
    {
        Directory.CreateDirectory(Path.Combine(Project, ".codeninja"));
        File.WriteAllText(Path.Combine(Project, ".codeninja", "settings.json"), """
        {
            "defaultProfile": "t",
            "providers": {
                "t": {"endpoint": "https://t.example.com", "apiKey": "k"}
            },
            "profiles": [
                {"name": "t", "type": "main", "provider": "t", "model": "tm"}
            ]
        }
        """);
        File.WriteAllText(Path.Combine(Project, ".mcp.json"), JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["fixture"] = new { command = _mcp.Settings.Command, args = _mcp.Settings.Args }
            }
        }, TestJson.Options));
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Project);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        _mcp.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    /// <summary>Keys for the line editor: a string is typed character by character; after the last key, stdin closes.</summary>
    private static Func<ConsoleKeyInfo> Keys(params object[] keys)
    {
        var queue = new Queue<ConsoleKeyInfo>(keys.SelectMany(k => k switch
        {
            string text => text.Select(c => new ConsoleKeyInfo(c, 0, false, false, false)),
            ConsoleKeyInfo key => [key],
            _ => throw new ArgumentException("key")
        }));
        return () => queue.Count > 0 ? queue.Dequeue() : throw new InvalidOperationException("stdin closed");
    }

    /// <summary>Asserts the session file exists and nothing holds its lock any more.</summary>
    private void AssertSessionFileReleased()
    {
        string file = Assert.Single(Directory.GetFiles(SessionFolder, "*.jsonl"),
            path => !path.EndsWith(".log.jsonl", StringComparison.Ordinal));
        using var exclusive = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public async Task ProductionEntry_TheSessionActionsTokens_AreCanceledByTheTimeMainReturns()
    {
        // Given no token, the harness passes none: Main's shutdown token is its own, as in production.
        var probes = new RecordingProcessRunner();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken loadToken = default;
        var result = await ProgramHarness.RunAsync([], clientFactory: _ => new AnsweringClient(), stateHome: StateHome,
            repoMapFactory: (_, _, cancellationToken) =>
            {
                loadToken = cancellationToken;
                started.TrySetResult();
                return Task.FromResult(RepoMapSnapshot.Empty);
            },
            // The session's token is the startup load's: end the session once the load has it.
            terminalInput: _ => new EndOfInputOnceStarted(started.Task),
            configureServices: services => services.AddTransient(_ => new EnvironmentChecker(probes)));

        Assert.True(result.ExitCode == 0, result.Stderr);
        // The session action's own token, which its prerequisite probes ran under, is canceled before it returns.
        Assert.NotEmpty(probes.Tokens);
        Assert.All(probes.Tokens, token =>
            Assert.True(token.IsCancellationRequested, "a probe's token was still live after Main returned"));
        // The REPL's lifetime token, which the startup load ran under, is canceled by its disposal.
        Assert.True(loadToken.IsCancellationRequested, "the REPL's lifetime token was still live after Main returned");
        await McpConnectionsTests.WaitForAsync(() => !_mcp.Running);
    }

    /// <summary>The real startup probes, recording the token each one was given.</summary>
    private sealed class RecordingProcessRunner : IProcessRunner
    {
        private readonly DefaultProcessRunner _inner = new();

        public List<CancellationToken> Tokens { get; } = [];

        public Task<ProcessResult> RunAsync(string fileName, string arguments, string? workingDirectory,
            CancellationToken cancellationToken)
        {
            Tokens.Add(cancellationToken);
            return _inner.RunAsync(fileName, arguments, workingDirectory, cancellationToken);
        }
    }

    [Fact]
    public async Task CtrlD_WhileTheStartupLoadRuns_ExitsZeroWithoutWaitingForIt_CancelsIt_AndDisposesTheRepl()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken loadToken = default;
        var run = ProgramHarness.RunAsync([], clientFactory: _ => new AnsweringClient(), stateHome: StateHome,
            repoMapFactory: async (_, _, cancellationToken) =>
            {
                loadToken = cancellationToken;
                started.TrySetResult();
                // A build that only cancellation ends: the run would hang if the exit waited for it.
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return RepoMapSnapshot.Empty;
            },
            // Ctrl+D (end of input) at the first prompt, once the load is known to be running.
            terminalInput: _ => new EndOfInputOnceStarted(started.Task));

        var result = await run.WaitAsync(TimeSpan.FromSeconds(60));

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.True(loadToken.IsCancellationRequested);
        Assert.Equal(string.Empty, result.Stderr);
        Assert.DoesNotContain("Resume with:", result.Stdout);
        Assert.Empty(Directory.Exists(SessionFolder)
            ? Directory.GetFiles(SessionFolder, "*.jsonl").Where(path => !path.EndsWith(".log.jsonl", StringComparison.Ordinal))
            : []);
        await McpConnectionsTests.WaitForAsync(() => !_mcp.Running);
    }

    [Fact]
    public async Task CtrlCOnAnEmptyLine_ExitsOne_ThroughTheReplsDisposal()
    {
        var result = await ProgramHarness.RunAsync([], clientFactory: _ => new AnsweringClient(), stateHome: StateHome,
            readKey: Keys("hello", Enter, CtrlC));

        Assert.Equal(1, result.ExitCode);
        Assert.DoesNotContain("Unhandled exception", result.Stderr);
        Assert.DoesNotContain("terminal requested process exit", result.Stderr);
        Assert.DoesNotContain(nameof(SessionInterruptedException), result.Stderr);
        Assert.Contains("answer", result.Stdout);
        AssertSessionFileReleased();
        string sessionId = SessionFiles.IdOf(SessionFiles.Single(SessionFolder));
        Assert.Contains($"Session {sessionId}. Resume with: codeninja --resume {sessionId}", result.Stdout);
        await McpConnectionsTests.WaitForAsync(() => !_mcp.Running);
    }

    [Fact]
    public async Task OneCtrlCDuringATurn_CancelsOnlyThatTurn_AndTheSessionReadsTheNextPrompt()
    {
        ConsoleTerminal? terminal = null;
        var client = new AnsweringClient { OnRequest = (number, cancellationToken) =>
        {
            if (number != 1) return Task.CompletedTask;
            // The user's one Ctrl+C while the first answer streams; the request then waits until the turn is canceled.
            terminal!.HandleCancelKey();
            return Task.Delay(Timeout.Infinite, cancellationToken);
        } };

        var result = await ProgramHarness.RunAsync([], ["first", "second", "/exit"], _ => client, stateHome: StateHome,
            terminalCreated: created => terminal = created);

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Contains("Turn canceled.", result.Stderr);
        Assert.Equal(2, client.Requests);
        Assert.Contains("answer 2", result.Stdout);
        AssertSessionFileReleased();
    }

    /// <summary>Typed input whose first read waits until <paramref name="started" /> completes, then ends the input.</summary>
    private sealed class EndOfInputOnceStarted(Task started) : TextReader
    {
        public override string? ReadLine()
        {
            Assert.True(SpinWait.SpinUntil(() => started.IsCompleted, TimeSpan.FromSeconds(30)), "the startup load never started");
            return null;
        }
    }

    /// <summary>Answers each request with <c>answer &lt;n&gt;</c>, after <see cref="OnRequest" /> when set.</summary>
    private sealed class AnsweringClient : IChatClient
    {
        private int _requests;

        public Func<int, CancellationToken, Task>? OnRequest { get; init; }

        public int Requests => _requests;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            int number = Interlocked.Increment(ref _requests);
            if (OnRequest is { } onRequest) await onRequest(number, cancellationToken);
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, $"answer {number}");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
