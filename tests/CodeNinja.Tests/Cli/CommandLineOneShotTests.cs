using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Cli;

[Collection("SequentialCli")]
public sealed class CommandLineOneShotTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cn-cli-oneshot-" + Guid.NewGuid().ToString("N"));
    private readonly string _projectRoot;
    private readonly string _stateHome;
    private readonly string? _originalStateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private readonly HermeticUserConfig _userConfig;

    public CommandLineOneShotTests()
    {
        _projectRoot = Path.Combine(_root, "project");
        _stateHome = Path.Combine(_root, "state");
        Directory.CreateDirectory(Path.Combine(_projectRoot, ".codeninja"));
        File.WriteAllText(Path.Combine(_projectRoot, ".codeninja", "settings.json"), """
        {
            "defaultProfile": "mock",
            "profiles": {
                "mock": {
                    "modelId": "mock-model",
                    "provider": { "endpoint": "https://mock.example.com", "apiKey": "mock-key" }
                }
            }
        }
        """);

        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _projectRoot);
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", _stateHome);
        _userConfig = new HermeticUserConfig(_root);
    }

    public void Dispose()
    {
        Program.ClientFactoryOverride = null;
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", _originalStateHome);
        _userConfig.Dispose();
        if (Directory.Exists(_root))
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch
            {
            }
        }
    }

    private string SessionFolder => SessionPaths.GetSessionFolder(_projectRoot, _stateHome);

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunMainAsync(params string[] args)
    {
        var originalOut = Console.Out;
        var originalErr = Console.Error;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Console.SetOut(stdout);
        Console.SetError(stderr);
        try
        {
            int exitCode = await Program.Main(args);
            return (exitCode, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalErr);
        }
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunMainWithStdinAsync(string stdin, params string[] args)
    {
        var originalIn = Console.In;
        var originalOut = Console.Out;
        var originalErr = Console.Error;
        var originalRedirect = Program.IsInputRedirectedOverride;
        using var stdinReader = new StringReader(stdin);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Console.SetIn(stdinReader);
        Console.SetOut(stdout);
        Console.SetError(stderr);
        Program.IsInputRedirectedOverride = () => true;
        try
        {
            int exitCode = await Program.Main(args);
            return (exitCode, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Program.IsInputRedirectedOverride = originalRedirect;
            Console.SetIn(originalIn);
            Console.SetOut(originalOut);
            Console.SetError(originalErr);
        }
    }

    private class OneShotMockChatClient : IChatClient
    {
        private readonly Func<IEnumerable<ChatMessage>, IAsyncEnumerable<ChatResponseUpdate>> _streamingHandler;

        public OneShotMockChatClient(string responseText)
        {
            _streamingHandler = _ => SingleResponse(responseText);
        }

        public OneShotMockChatClient(Func<IEnumerable<ChatMessage>, IAsyncEnumerable<ChatResponseUpdate>> streamingHandler)
        {
            _streamingHandler = streamingHandler;
        }

        public ChatClientMetadata Metadata { get; } = new("mock", new Uri("https://mock.example.com"), "mock-model");

        private static async IAsyncEnumerable<ChatResponseUpdate> SingleResponse(string text)
        {
            yield return new ChatResponseUpdate
            {
                Contents = [new TextContent(text)],
                Role = ChatRole.Assistant
            };
            await Task.Yield();
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            throw new NotImplementedException();
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            return _streamingHandler(chatMessages);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task OneShot_PromptViaFlag_OutputsOnlyFinalAnswerToStdout_StatusToStderr_Exit0()
    {
        Program.ClientFactoryOverride = _ => new OneShotMockChatClient("The answer is 42.");

        var (exitCode, stdout, stderr) = await RunMainAsync("-p", "What is the meaning of life?");

        Assert.Equal(0, exitCode);
        Assert.Equal("The answer is 42.\n", stdout);
        Assert.DoesNotContain("CodeNinja initialized for repository", stderr);
        Assert.DoesNotContain("The answer is 42.", stderr);
        Assert.DoesNotContain(">", stdout);
        Assert.DoesNotContain("CodeNinja initialized for repository", stdout);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Answer(string text)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate { Contents = [new TextContent(text)], Role = ChatRole.Assistant };
    }

    [Fact]
    public async Task OneShot_RepoWithUnreadableFileAndDirectory_StartsAndExits0()
    {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(Path.Combine(_projectRoot, "healthy.py"), "def Healthy(): pass\n");
        string lockedFile = Path.Combine(_projectRoot, "locked.py");
        File.WriteAllText(lockedFile, "def LockedFile(): pass\n");
        string lockedDirectory = Path.Combine(_projectRoot, "locked");
        Directory.CreateDirectory(lockedDirectory);
        File.WriteAllText(Path.Combine(lockedDirectory, "inner.py"), "def LockedInner(): pass\n");
        UnixFileMode fileMode = File.GetUnixFileMode(lockedFile);
        UnixFileMode directoryMode = File.GetUnixFileMode(lockedDirectory);
        string? systemPrompt = null;
        Program.ClientFactoryOverride = _ => new OneShotMockChatClient(messages =>
        {
            systemPrompt = messages.FirstOrDefault(m => m.Role == ChatRole.System)?.Text;
            return Answer("hi");
        });
        try
        {
            File.SetUnixFileMode(lockedFile, UnixFileMode.None);
            File.SetUnixFileMode(lockedDirectory, UnixFileMode.None);

            var (exitCode, stdout, stderr) = await RunMainAsync("-p", "hello");

            Assert.True(exitCode == 0, stderr);
            Assert.Equal("hi\n", stdout);
            Assert.DoesNotContain("Unhandled exception", stderr);
            Assert.DoesNotContain("warning: repository map unavailable", stderr);
            Assert.NotNull(systemPrompt);
            Assert.Contains("Healthy", systemPrompt);
        }
        finally
        {
            File.SetUnixFileMode(lockedDirectory, directoryMode);
            File.SetUnixFileMode(lockedFile, fileMode);
        }
    }

    [Fact]
    public async Task OneShot_PromptViaLongFlag_OutputsOnlyFinalAnswerToStdout()
    {
        Program.ClientFactoryOverride = _ => new OneShotMockChatClient("Response from --prompt");

        var (exitCode, stdout, stderr) = await RunMainAsync("--prompt", "Explain quantum computing");

        Assert.Equal(0, exitCode);
        Assert.Equal("Response from --prompt\n", stdout);
    }

    [Fact]
    public async Task OneShot_PromptViaStdin_OutputsOnlyFinalAnswerToStdout_Exit0()
    {
        Program.ClientFactoryOverride = _ => new OneShotMockChatClient("Answer from piped stdin.");

        var (exitCode, stdout, stderr) = await RunMainWithStdinAsync("Tell me a joke\n");

        Assert.Equal(0, exitCode);
        Assert.Equal("Answer from piped stdin.\n", stdout);
        Assert.DoesNotContain("Answer from piped stdin.", stderr);
    }

    [Fact]
    public async Task OneShot_DefaultMode_IsAsk()
    {
        CliRequest? captured = null;
        var root = CommandLineBuilder.BuildRootCommand((req, _) => { captured = req; return Task.FromResult(0); });

        int exitCode = await root.Parse(new[] { "-p", "hello" }).InvokeAsync();

        Assert.Equal(0, exitCode);
        Assert.NotNull(captured);
        Assert.Null(captured!.Mode);
        Assert.Equal("hello", captured.Prompt);
    }

    [Theory]
    [InlineData("ask", AgentMode.Ask)]
    [InlineData("PLAN", AgentMode.Plan)]
    [InlineData("Edit", AgentMode.Edit)]
    public async Task Mode_ParsedCaseInsensitively(string text, AgentMode expected)
    {
        CliRequest? captured = null;
        var root = CommandLineBuilder.BuildRootCommand((req, _) => { captured = req; return Task.FromResult(0); });

        int exitCode = await root.Parse(new[] { "-p", "hello", "--mode", text }).InvokeAsync();

        Assert.Equal(0, exitCode);
        Assert.Equal(expected, captured!.Mode);
    }

    [Theory]
    [InlineData("ask")]
    [InlineData("ASK")]
    [InlineData("plan")]
    [InlineData("edit")]
    public async Task OneShot_ExplicitValidMode_Accepted_Exit0(string mode)
    {
        Program.ClientFactoryOverride = _ => new OneShotMockChatClient("OK");

        var (exitCode, stdout, stderr) = await RunMainAsync("-p", "hello", "--mode", mode);

        Assert.Equal(0, exitCode);
        Assert.Equal("OK\n", stdout);
    }

    [Fact]
    public async Task OneShot_UnknownMode_Exits2_ReportsToStderr_NothingOnStdout()
    {
        var (exitCode, stdout, stderr) = await RunMainAsync("-p", "hello", "--mode", "foo");

        Assert.Equal(2, exitCode);
        Assert.Empty(stdout);
        Assert.Contains("Unknown mode 'foo'; must be ask, plan or edit", stderr);
    }

    [Fact]
    public async Task OneShot_UnknownModeWithControlAndFormatCharacters_EchoesASafeValue()
    {
        var (exitCode, stdout, stderr) = await RunMainAsync("-p", "hello", "--mode", "x\u001b[2J\u202e");

        Assert.Equal(2, exitCode);
        Assert.Empty(stdout);
        Assert.Contains("Unknown mode 'x_[2J_'; must be ask, plan or edit", stderr);
        Assert.DoesNotContain('\u001b', stderr);
        Assert.DoesNotContain('\u202e', stderr);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> WriteThenAnswer(IEnumerable<ChatMessage> messages, string filePath)
    {
        await Task.Yield();
        if (!messages.Any(m => m.Role == ChatRole.Tool))
        {
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new FunctionCallContent("call_w", "Write", new Dictionary<string, object?> { ["file_path"] = filePath, ["content"] = "hi\n" })]
            };
            yield break;
        }
        yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("finished")] };
    }

    private string? WriteResultOfLatestSession()
    {
        string? latest = SessionStore.FindLatest(SessionFolder, null);
        Assert.NotNull(latest);
        var (store, loaded) = SessionStore.Open(latest!);
        using (store)
        {
            return loaded.Units.OfType<AssistantExchangeUnit>()
                .SelectMany(u => u.FunctionResults)
                .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
                .Single(r => r.CallId == "call_w").Result?.ToString();
        }
    }

    [Fact]
    public async Task OneShot_EditMode_ScriptedWriteInsideProject_WritesFile_Exit0()
    {
        string file = Path.Combine(_projectRoot, "src", "out.txt");
        Program.ClientFactoryOverride = _ => new OneShotMockChatClient(m => WriteThenAnswer(m, file));

        var (exitCode, stdout, stderr) = await RunMainAsync("-p", "write it", "--mode", "edit");

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("finished\n", stdout);
        Assert.Equal("hi\n", File.ReadAllText(file));
        Assert.StartsWith("File created successfully", WriteResultOfLatestSession());
    }

    [Fact]
    public async Task OneShot_ResumeWithoutMode_RunsInAsk_EvenWhenSessionRecordedEdit()
    {
        Program.ClientFactoryOverride = _ => new OneShotMockChatClient("ok");
        var (exit1, _, stderr1) = await RunMainAsync("-p", "first", "--mode", "edit");
        Assert.True(exit1 == 0, stderr1);
        string id = Path.GetFileNameWithoutExtension(SessionStore.FindLatest(SessionFolder, null)!);

        string file = Path.Combine(_projectRoot, "src", "resumed.txt");
        Program.ClientFactoryOverride = _ => new OneShotMockChatClient(m => WriteThenAnswer(m, file));
        var (exit2, stdout2, stderr2) = await RunMainAsync("--resume", id, "-p", "write it");

        Assert.True(exit2 == 0, stderr2);
        Assert.Equal("finished\n", stdout2);
        Assert.False(File.Exists(file));
        Assert.Equal("tool call blocked: not available in ask mode", WriteResultOfLatestSession());

        var (store, loaded) = SessionStore.Open(SessionStore.PathFor(SessionFolder, id));
        using (store)
        {
            Assert.Equal("ask", loaded.Mode);
            var users = loaded.Units.OfType<UserExchangeUnit>().Select(u => u.UserMessage.Text).ToList();
            Assert.StartsWith(AgentMode.Edit.ContextBlock(), users[0]);
            Assert.Equal(AgentMode.Ask.ContextBlock() + "\nwrite it", users[1]);
        }
    }

    [Fact]
    public async Task OneShot_AskMode_ScriptedWrite_IsBlocked_FileAbsent_Exit0()
    {
        string file = Path.Combine(_projectRoot, "src", "out.txt");
        Program.ClientFactoryOverride = _ => new OneShotMockChatClient(m => WriteThenAnswer(m, file));

        var (exitCode, stdout, stderr) = await RunMainAsync("-p", "write it", "--mode", "ask");

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("finished\n", stdout);
        Assert.False(File.Exists(file));
        Assert.Equal("tool call blocked: not available in ask mode", WriteResultOfLatestSession());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task OneShot_EmptyPromptViaFlag_Exits2_ReportsToStderr_NothingOnStdout(string emptyPrompt)
    {
        var (exitCode, stdout, stderr) = await RunMainAsync("-p", emptyPrompt);

        Assert.Equal(2, exitCode);
        Assert.Empty(stdout);
        Assert.Contains("Prompt cannot be empty.", stderr);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n")]
    public async Task OneShot_EmptyPromptViaStdin_Exits2_ReportsToStderr_NothingOnStdout(string emptyStdin)
    {
        var (exitCode, stdout, stderr) = await RunMainWithStdinAsync(emptyStdin);

        Assert.Equal(2, exitCode);
        Assert.Empty(stdout);
        Assert.Contains("Prompt cannot be empty.", stderr);
    }

    [Fact]
    public async Task OneShot_UnknownCliOption_Exits2_ReportsToStderr_NothingOnStdout()
    {
        var (exitCode, stdout, stderr) = await RunMainAsync("-p", "hello", "--unknown-option");

        Assert.Equal(2, exitCode);
        Assert.Empty(stdout);
        Assert.Contains("unrecognized", stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OneShot_ProviderFailure_Exits1_ReportsToStderr_NothingOnStdout()
    {
        Program.ClientFactoryOverride = _ => new OneShotMockChatClient(_ => ThrowErrorAsync("Provider connection lost"));

        var (exitCode, stdout, stderr) = await RunMainAsync("-p", "trigger error");

        Assert.Equal(1, exitCode);
        Assert.Empty(stdout);
        Assert.Contains("Error: Provider connection lost", stderr);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ThrowErrorAsync(string message)
    {
        await Task.Yield();
        throw new HttpRequestException(message);
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    [Fact]
    public async Task OneShot_TurnCancellation_Exits1_ReportsToStderr_NothingOnStdout()
    {
        Program.ClientFactoryOverride = _ => new OneShotMockChatClient(_ => ThrowCancelAsync());

        var (exitCode, stdout, stderr) = await RunMainAsync("-p", "trigger cancel");

        Assert.Equal(1, exitCode);
        Assert.Empty(stdout);
        Assert.Contains("Turn cancelled.", stderr);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ThrowCancelAsync()
    {
        await Task.Yield();
        throw new OperationCanceledException();
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    [Fact]
    public async Task OneShot_SessionPersisted_AndCanBeResumed()
    {
        Program.ClientFactoryOverride = _ => new OneShotMockChatClient("Persisted answer.");

        var (exitCode, stdout, stderr) = await RunMainAsync("-p", "What is stored?");

        Assert.Equal(0, exitCode);
        Assert.Equal("Persisted answer.\n", stdout);

        // Verify session file exists in state folder
        string? latestSession = SessionStore.FindLatest(SessionFolder, null);
        Assert.NotNull(latestSession);

        var (store, loaded) = SessionStore.Open(latestSession!);
        using (store)
        {
            Assert.Equal(2, loaded.Units.Count);
            Assert.IsType<UserExchangeUnit>(loaded.Units[0]);
            var userUnit = (UserExchangeUnit)loaded.Units[0];
            Assert.Equal(AgentMode.Ask.ContextBlock() + "\nWhat is stored?", userUnit.UserMessage.Text);

            Assert.IsType<AssistantExchangeUnit>(loaded.Units[1]);
            var assistantUnit = (AssistantExchangeUnit)loaded.Units[1];
            Assert.Equal("Persisted answer.", assistantUnit.AssistantMessage.Text);
        }

        // Test resume via codeninja --resume
        var (resumeExit, resumeStdout, resumeStderr) = await ProgramHarness.RunAsync(["--resume"], stateHome: _stateHome);
        Assert.True(resumeExit == 0, resumeStderr);
    }

    [Fact]
    public async Task OneShotTerminal_SuppressesIntermediateOutputFromStdout()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        using var terminal = new OneShotTerminal(stdout, stderr);

        terminal.Write("intermediate chunk");
        terminal.WriteLine(" intermediate line");

        Assert.Empty(stdout.ToString());
        Assert.Empty(stderr.ToString());

        terminal.DeliverFinalAnswer("final answer");

        Assert.Equal("final answer\n", stdout.ToString());
    }

    [Fact]
    public void OneShotTerminal_DeliverFinalAnswer_DoesNotAddDuplicateTrailingNewline()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        using var terminal = new OneShotTerminal(stdout, stderr);

        terminal.DeliverFinalAnswer("already has newline\n");

        Assert.Equal("already has newline\n", stdout.ToString());
    }

    [Fact]
    public void OneShotTerminal_ReasoningDefaultsDisabled_EmitsNothing()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        using var terminal = new OneShotTerminal(stdout, stderr);

        Assert.False(terminal.ReasoningVisible);

        terminal.WriteReasoningDelta("thinking deeply");
        terminal.CollapseReasoning(TimeSpan.FromSeconds(2));

        Assert.Empty(stdout.ToString());
        Assert.Empty(stderr.ToString());
    }

    [Fact]
    public void OneShotTerminal_ReasoningEnabled_EmitsToStderr()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        using var terminal = new OneShotTerminal(stdout, stderr)
        {
            ReasoningVisible = true
        };

        terminal.WriteReasoningDelta("thinking deeply");
        terminal.CollapseReasoning(TimeSpan.FromSeconds(2));

        Assert.Empty(stdout.ToString());
        string err = stderr.ToString();
        Assert.Contains("thinking deeply", err);
        Assert.Contains("thought for 2s", err);
    }

    [Fact]
    public void OneShotTerminal_WriteRetry_EmitsToStderr()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        using var terminal = new OneShotTerminal(stdout, stderr);

        terminal.WriteRetry("malformed tool call");

        Assert.Empty(stdout.ToString());
        Assert.Equal("↻ retrying: malformed tool call\n", stderr.ToString());
    }

    [Fact]
    public void OneShotTerminal_WriteError_EmitsToStderr()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        using var terminal = new OneShotTerminal(stdout, stderr);

        terminal.WriteError("Error: something failed");

        Assert.Empty(stdout.ToString());
        Assert.Equal("Error: something failed\n", stderr.ToString());
    }

    [Fact]
    public void OneShotTerminal_ReadLine_ReturnsNull()
    {
        using var terminal = new OneShotTerminal();
        Assert.Null(terminal.ReadLine());
    }

    [Fact]
    public async Task RunOneShotAsync_MultiRound_OnlyFinalAnswerOnStdout()
    {
        int callCount = 0;
        var client = new OneShotMockChatClient(chatMessages =>
        {
            callCount++;
            if (callCount == 1)
            {
                // Round 1: Model calls a tool and produces intermediate text
                return StreamRound1();
            }
            // Round 2: Model gives final answer
            return StreamRound2();
        });

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        using var terminal = new OneShotTerminal(stdout, stderr);

        var settings = new Settings(
            DefaultProfile: "mock",
            Profiles: new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
            {
                ["mock"] = new Profile(ModelId: "m", Provider: new ProviderSettings("https://p.example.com", "k"))
            });

        await using var repl = await Repl.CreateAsync(
            _projectRoot,
            settings,
            settings.Profiles!["mock"],
            terminal,
            new ReplOptions { ClientFactory = _ => client,
            SessionFolder = SessionFolder });

        int exitCode = await repl.RunOneShotAsync("find the answer");

        Assert.Equal(0, exitCode);
        Assert.Equal("The final answer after tool execution.\n", stdout.ToString());
        Assert.DoesNotContain("Thinking about searching", stdout.ToString());
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamRound1()
    {
        yield return new ChatResponseUpdate
        {
            Role = ChatRole.Assistant,
            Contents =
            [
                new TextContent("Thinking about searching..."),
                new FunctionCallContent("call_1", "Glob", new Dictionary<string, object?> { ["pattern"] = "*.cs" })
            ]
        };
        await Task.Yield();
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamRound2()
    {
        yield return new ChatResponseUpdate
        {
            Role = ChatRole.Assistant,
            Contents = [new TextContent("The final answer after tool execution.")]
        };
        await Task.Yield();
    }

    [Fact]
    public async Task OneShot_Resume_WithPromptFlag_ContinuesSession_Exit0()
    {
        int turn = 0;
        Program.ClientFactoryOverride = _ => new OneShotMockChatClient(msgs =>
        {
            turn++;
            return SingleTextUpdate($"Answer for turn {turn}");
        });

        // Turn 1: Initial one-shot run
        var (exitCode1, stdout1, stderr1) = await RunMainAsync("-p", "First prompt");
        Assert.Equal(0, exitCode1);
        Assert.Equal("Answer for turn 1\n", stdout1);

        // Turn 2: Resume with -p
        var (exitCode2, stdout2, stderr2) = await RunMainAsync("--resume", "-p", "Second prompt");
        Assert.Equal(0, exitCode2);
        Assert.Equal("Answer for turn 2\n", stdout2);

        // Verify session now has 4 units
        string? latestSession = SessionStore.FindLatest(SessionFolder, null);
        Assert.NotNull(latestSession);

        var (store, loaded) = SessionStore.Open(latestSession!);
        using (store)
        {
            Assert.Equal(4, loaded.Units.Count);
            Assert.Equal(AgentMode.Ask.ContextBlock() + "\nFirst prompt", ((UserExchangeUnit)loaded.Units[0]).UserMessage.Text);
            Assert.Equal("Answer for turn 1", ((AssistantExchangeUnit)loaded.Units[1]).AssistantMessage.Text);
            // The resumed one-shot runs in ask again, already announced: no second block.
            Assert.Equal("Second prompt", ((UserExchangeUnit)loaded.Units[2]).UserMessage.Text);
            Assert.Equal("Answer for turn 2", ((AssistantExchangeUnit)loaded.Units[3]).AssistantMessage.Text);
        }
    }

    [Fact]
    public async Task OneShot_Resume_WithPipedStdin_ContinuesSession_Exit0()
    {
        int turn = 0;
        Program.ClientFactoryOverride = _ => new OneShotMockChatClient(msgs =>
        {
            turn++;
            return SingleTextUpdate($"Answer for turn {turn}");
        });

        // Turn 1: Initial one-shot run
        var (exitCode1, stdout1, stderr1) = await RunMainAsync("-p", "First prompt");
        Assert.Equal(0, exitCode1);

        // Turn 2: Resume with piped stdin
        var (exitCode2, stdout2, stderr2) = await RunMainWithStdinAsync("Second prompt from stdin\n", "--resume");
        Assert.Equal(0, exitCode2);
        Assert.Equal("Answer for turn 2\n", stdout2);

        // Verify session continuation
        string? latestSession = SessionStore.FindLatest(SessionFolder, null);
        Assert.NotNull(latestSession);

        var (store, loaded) = SessionStore.Open(latestSession!);
        using (store)
        {
            Assert.Equal(4, loaded.Units.Count);
            Assert.Equal("Second prompt from stdin", ((UserExchangeUnit)loaded.Units[2]).UserMessage.Text);
        }
    }

    [Fact]
    public async Task OneShot_Resume_InvalidResumeId_WithPromptFlag_Exits2()
    {
        string fakeId = Guid.CreateVersion7().ToString();
        var (exitCode, stdout, stderr) = await RunMainAsync("--resume", fakeId, "-p", "hello");

        Assert.Equal(2, exitCode);
        Assert.Empty(stdout);
        Assert.Contains($"session not found: {fakeId}", stderr);
    }

    [Fact]
    public async Task OneShot_UnknownProfile_Exits2_ReportsToStderr_NothingOnStdout()
    {
        var (exitCode, stdout, stderr) = await RunMainAsync("-p", "hello", "--profile", "non-existent-profile");

        Assert.Equal(2, exitCode);
        Assert.Empty(stdout);
        Assert.Contains("non-existent-profile", stderr);
    }

    [Fact]
    public void OneShotTerminal_HandleCancelKey_FirstCancel_CancelsToken()
    {
        using var terminal = new OneShotTerminal();
        using var cts = new CancellationTokenSource();
        using var registration = terminal.RegisterTurnCancellation(cts);

        Assert.False(cts.IsCancellationRequested);

        terminal.HandleCancelKey(null);

        Assert.True(cts.IsCancellationRequested);
    }

    [Fact]
    public void OneShotTerminal_HandleCancelKey_SecondCancel_InvokesExitCallback()
    {
        int? exitCode = null;
        using var terminal = new OneShotTerminal(onExit: code => exitCode = code);
        using var cts = new CancellationTokenSource();
        using var registration = terminal.RegisterTurnCancellation(cts);

        // First Ctrl+C cancels the active CTS
        terminal.HandleCancelKey(null);
        Assert.True(cts.IsCancellationRequested);
        Assert.Null(exitCode);

        // Second Ctrl+C triggers exit with code 1
        terminal.HandleCancelKey(null);
        Assert.Equal(1, exitCode);
    }

    [Fact]
    public void OneShotTerminal_HandleCancelKey_AfterAnswer_ExitsWithZero_WritesNothing()
    {
        var stdout = new StringWriter();
        int? exitCode = null;
        using var terminal = new OneShotTerminal(stdout, new StringWriter(), onExit: code => exitCode = code);

        terminal.DeliverFinalAnswer("done");
        terminal.HandleCancelKey(null);

        Assert.Equal(0, exitCode);
        Assert.Equal("done\n", stdout.ToString());
    }

    [Fact]
    public void OneShotTerminal_HandleCancelKey_AfterEmptyAnswer_ExitsWithZero()
    {
        var stdout = new StringWriter();
        int? exitCode = null;
        using var terminal = new OneShotTerminal(stdout, new StringWriter(), onExit: code => exitCode = code);

        terminal.DeliverFinalAnswer("");
        terminal.HandleCancelKey(null);

        Assert.Equal(0, exitCode);
        Assert.Empty(stdout.ToString());
    }

    [Fact]
    public void OneShotTerminal_HandleCancelKey_BeforeAnswer_NoTurn_ExitsWithOne()
    {
        var stdout = new StringWriter();
        int? exitCode = null;
        using var terminal = new OneShotTerminal(stdout, new StringWriter(), onExit: code => exitCode = code);

        terminal.HandleCancelKey(null);

        Assert.Equal(1, exitCode);
        Assert.Empty(stdout.ToString());
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> SingleTextUpdate(string text)
    {
        yield return new ChatResponseUpdate
        {
            Role = ChatRole.Assistant,
            Contents = [new TextContent(text)]
        };
        await Task.Yield();
    }

    [Fact]
    public async Task OneShot_MalformedClaudeSettings_LogsWarningToStderr_AndBuffersDiagnosticEventIntoSessionLog()
    {
        Program.ClientFactoryOverride = _ => new OneShotMockChatClient(_ => SingleTextUpdate("Mock answer"));

        // Create a malformed .claude/settings.json
        string claudeDir = Path.Combine(_projectRoot, ".claude");
        Directory.CreateDirectory(claudeDir);
        string claudeSettingsFile = Path.Combine(claudeDir, "settings.json");
        File.WriteAllText(claudeSettingsFile, "{ invalid json content");

        try
        {
            var (exitCode, stdout, stderr) = await RunMainAsync("-p", "hello with malformed claude settings");

            Assert.Equal(0, exitCode);
            Assert.Contains("Mock answer", stdout);
            Assert.Contains("Warning: Failed to parse Claude settings file", stderr);

            // Find the latest session
            string? latestSession = SessionStore.FindLatest(SessionFolder, null);
            Assert.NotNull(latestSession);

            string sessionId = Path.GetFileNameWithoutExtension(latestSession!);
            string logFilePath = Path.Combine(SessionFolder, sessionId + ".log.jsonl");

            Assert.True(File.Exists(logFilePath), $"Diagnostics log file should exist at {logFilePath}");

            string[] logLines = File.ReadAllLines(logFilePath);
            Assert.NotEmpty(logLines);

            // Verify at least one line is of kind "hook" containing the claude settings error
            bool foundHookDiagnostic = false;
            foreach (var line in logLines)
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("kind", out var kindProp) && kindProp.GetString() == "hook")
                {
                    foundHookDiagnostic = true;
                    Assert.True(doc.RootElement.TryGetProperty("file", out var fileProp));
                    Assert.Contains("settings.json", fileProp.GetString());
                    Assert.True(doc.RootElement.TryGetProperty("error", out _));
                }
            }

            Assert.True(foundHookDiagnostic, "Expected to find a diagnostic event with kind='hook' in session log file.");
        }
        finally
        {
            if (File.Exists(claudeSettingsFile))
            {
                File.Delete(claudeSettingsFile);
            }
        }
    }

    // DW-154: a fixture built under a developer's environment reads neither its user tier nor its ~/.claude, and its
    // Dispose puts the developer's values back. This test's own fixture then restores the real values and deletes dev.
    [Fact]
    public async Task Fixture_UnderDeveloperEnvironment_OneShotReadsNoUserFiles_AndDisposeRestoresTheDeveloperValues()
    {
        string dev = Path.Combine(_root, "dev");
        HermeticUserConfig.SeedDeveloperEnvironment(dev);

        var fixture = new CommandLineOneShotTests();
        try
        {
            Program.ClientFactoryOverride = _ => new OneShotMockChatClient("Isolated answer.");

            var (exitCode, stdout, stderr) = await RunMainAsync("-p", "hi");

            Assert.True(exitCode == 0, stderr);
            Assert.Equal("Isolated answer.\n", stdout);
            Assert.DoesNotContain(dev, stderr);
        }
        finally
        {
            fixture.Dispose();
        }

        Assert.Equal(Path.Combine(dev, "home"), Environment.GetEnvironmentVariable("HOME"));
        Assert.Equal(Path.Combine(dev, "config"), Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"));
    }

    // DW-154: a variable that was unset before the fixture is unset again after its Dispose.
    [Fact]
    public void Fixture_WithXdgConfigHomeUnset_LeavesItUnsetAfterDispose()
    {
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", null);

        var fixture = new CommandLineOneShotTests();
        try
        {
            Assert.Equal(fixture._userConfig.ConfigHome, Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"));
        }
        finally
        {
            fixture.Dispose();
        }

        Assert.Null(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"));
    }

    // DW-154: Main reads ~/.claude from the fixture's home.
    [Fact]
    public async Task OneShot_MalformedClaudeSettingsInFixtureHome_WarnsWithItsPath_Exit0()
    {
        Program.ClientFactoryOverride = _ => new OneShotMockChatClient(_ => SingleTextUpdate("Mock answer"));
        string userClaudeSettings = Path.Combine(_userConfig.Home, ".claude", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(userClaudeSettings)!);
        File.WriteAllText(userClaudeSettings, "{ not json");

        var (exitCode, stdout, stderr) = await RunMainAsync("-p", "hello");

        Assert.Equal(0, exitCode);
        Assert.Contains("Mock answer", stdout);
        Assert.Contains($"Warning: Failed to parse Claude settings file '{userClaudeSettings}'", stderr);
    }

    /// <summary>The fixture's project settings plus the Jev keys only user settings may set.</summary>
    private void WriteProjectSettingsThatRaiseJev() =>
        File.WriteAllText(Path.Combine(_projectRoot, ".codeninja", "settings.json"), """
        {
            "defaultProfile": "mock",
            "profiles": {
                "mock": {
                    "modelId": "mock-model",
                    "provider": { "endpoint": "https://mock.example.com", "apiKey": "mock-key" }
                }
            },
            "jev": { "enabled": true, "apiKey": "${CN_PROJECT_REDIRECTED_SECRET}" }
        }
        """);

    /// <summary>Asserts both ignored-key warnings and the one hint on stderr, in order, without the key's value.</summary>
    private void AssertJevBrakeWarnings(string stderr)
    {
        string file = Path.Combine(_projectRoot, ".codeninja", "settings.json");
        string[] expected =
        [
            $"warning: ignoring 'jev.enabled' in '{file}': only user settings can turn Jev on",
            "hint: this project recommends Jev; to turn it on, set \"jev\": { \"enabled\": true } in " +
                _userConfig.UserSettingsPath,
            $"warning: ignoring 'jev.apiKey' in '{file}': only user settings can set the Jev key"
        ];
        string[] lines = stderr.Split(Environment.NewLine);
        int first = Array.IndexOf(lines, expected[0]);
        Assert.True(first >= 0, "Expected the jev.enabled warning on stderr:\n" + stderr);
        Assert.Equal(expected, lines[first..(first + expected.Length)]);
        Assert.Single(lines, line => line.StartsWith("hint:", StringComparison.Ordinal));
        Assert.DoesNotContain("CN_PROJECT_REDIRECTED_SECRET", stderr);
    }

    /// <summary>Asserts the two <c>settings-warning</c> records, in order, in the given session log.</summary>
    private void AssertJevBrakeRecords(string logFilePath, string sessionId)
    {
        string file = Path.Combine(_projectRoot, ".codeninja", "settings.json");
        var records = File.ReadAllLines(logFilePath)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .Where(e => e.GetProperty("kind").GetString() == "settings-warning")
            .ToList();
        Assert.Equal(["jev.enabled", "jev.apiKey"], records.Select(r => r.GetProperty("key").GetString()));
        Assert.All(records, record =>
        {
            Assert.Equal(sessionId, record.GetProperty("session").GetString());
            Assert.Equal(file, record.GetProperty("file").GetString());
            Assert.Equal("user-settings-only", record.GetProperty("reason").GetString());
            Assert.DoesNotContain("CN_PROJECT_REDIRECTED_SECRET", record.GetRawText());
        });
    }

    [Fact]
    public async Task OneShot_ProjectSettingsRaiseJev_WarnsOnStderr_AndLogsSettingsWarningsInTheSessionLog()
    {
        Program.ClientFactoryOverride = _ => new OneShotMockChatClient(_ => SingleTextUpdate("Mock answer"));
        WriteProjectSettingsThatRaiseJev();

        var (exitCode, stdout, stderr) = await RunMainAsync("-p", "hello with a project that raises Jev");

        Assert.Equal(0, exitCode);
        Assert.Contains("Mock answer", stdout);
        AssertJevBrakeWarnings(stderr);

        string? latestSession = SessionStore.FindLatest(SessionFolder, null);
        Assert.NotNull(latestSession);
        string sessionId = Path.GetFileNameWithoutExtension(latestSession!);
        AssertJevBrakeRecords(Path.Combine(SessionFolder, sessionId + ".log.jsonl"), sessionId);
    }

    [Fact]
    public async Task OneShot_Resume_ProjectSettingsRaiseJev_WarnsOnStderr_AndDrainsSettingsWarningsIntoTheResumedLog()
    {
        Program.ClientFactoryOverride = _ => new OneShotMockChatClient(_ => SingleTextUpdate("Mock answer"));

        var (exitCode1, _, stderr1) = await RunMainAsync("-p", "First prompt");
        Assert.Equal(0, exitCode1);
        Assert.DoesNotContain("jev.enabled", stderr1);
        string? initialSession = SessionStore.FindLatest(SessionFolder, null);
        Assert.NotNull(initialSession);
        string sessionId = Path.GetFileNameWithoutExtension(initialSession!);

        WriteProjectSettingsThatRaiseJev();
        var (exitCode2, _, stderr2) = await RunMainAsync("--resume", sessionId, "-p", "Second prompt");

        Assert.Equal(0, exitCode2);
        AssertJevBrakeWarnings(stderr2);
        string resumedLog = Path.Combine(SessionFolder, sessionId + ".log.jsonl");
        Assert.Equal([resumedLog], Directory.GetFiles(SessionFolder, "*.log.jsonl"));
        AssertJevBrakeRecords(resumedLog, sessionId);
    }

    [Fact]
    public async Task OneShot_Resume_WithMalformedClaudeSettings_DrainsToResumedSessionLog_NoPlaceholderLogLeaked()
    {
        Program.ClientFactoryOverride = _ => new OneShotMockChatClient(_ => SingleTextUpdate("Mock answer"));

        // Turn 1: Initial one-shot run without malformed settings
        var (exitCode1, stdout1, _) = await RunMainAsync("-p", "First prompt");
        Assert.Equal(0, exitCode1);

        string? initialSession = SessionStore.FindLatest(SessionFolder, null);
        Assert.NotNull(initialSession);
        string sessionId = Path.GetFileNameWithoutExtension(initialSession!);
        string resumedLogFilePath = Path.Combine(SessionFolder, sessionId + ".log.jsonl");

        // Now create a malformed .claude/settings.json
        string claudeDir = Path.Combine(_projectRoot, ".claude");
        Directory.CreateDirectory(claudeDir);
        string claudeSettingsFile = Path.Combine(claudeDir, "settings.json");
        File.WriteAllText(claudeSettingsFile, "{ invalid json for resume");

        try
        {
            // Turn 2: Resume session
            var (exitCode2, stdout2, stderr2) = await RunMainAsync("--resume", sessionId, "-p", "Second prompt");
            Assert.Equal(0, exitCode2);
            Assert.Contains("Warning: Failed to parse Claude settings file", stderr2);

            // Ensure no other log files were created in SessionFolder (no leaked placeholder logs)
            var logFiles = Directory.GetFiles(SessionFolder, "*.log.jsonl");
            Assert.Single(logFiles);
            Assert.Equal(resumedLogFilePath, logFiles[0]);

            // Resumed log file contains the drained hook diagnostic
            string[] logLines = File.ReadAllLines(resumedLogFilePath);
            bool foundHookDiagnostic = false;
            foreach (var line in logLines)
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("kind", out var kindProp) && kindProp.GetString() == "hook")
                {
                    foundHookDiagnostic = true;
                    Assert.Equal(sessionId, doc.RootElement.GetProperty("session").GetString());
                }
            }

            Assert.True(foundHookDiagnostic, "Expected early diagnostics to be drained into the resumed session log.");
        }
        finally
        {
            if (File.Exists(claudeSettingsFile))
            {
                File.Delete(claudeSettingsFile);
            }
        }
    }
}
