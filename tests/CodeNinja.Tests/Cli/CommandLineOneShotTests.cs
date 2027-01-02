using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Cli;

// Only change the fixture entry itself; a denied directory listing must not affect its children.
internal sealed class UnreadableFixturePath : IDisposable
{
    private readonly string _path;
    private readonly UnixFileMode _mode;
    private readonly byte[]? _acl;
    private readonly bool _directory;

    public UnreadableFixturePath(string path)
    {
        _path = path;
        if (OperatingSystem.IsWindows())
        {
            _directory = Directory.Exists(path);
            FileSystemSecurity access = _directory
                ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access)
                : new FileInfo(path).GetAccessControl(AccessControlSections.Access);
            _acl = access.GetSecurityDescriptorBinaryForm();
            using var user = WindowsIdentity.GetCurrent();
            var right = _directory ? FileSystemRights.ListDirectory : FileSystemRights.ReadData;
            access.AddAccessRule(new FileSystemAccessRule(user.User!, right, AccessControlType.Deny));
            if (_directory) new DirectoryInfo(path).SetAccessControl((DirectorySecurity)access);
            else new FileInfo(path).SetAccessControl((FileSecurity)access);
        }
        else
        {
            _mode = File.GetUnixFileMode(path);
            File.SetUnixFileMode(path, UnixFileMode.None);
        }
    }

    public void Dispose()
    {
        if (OperatingSystem.IsWindows())
        {
            FileSystemSecurity access = _directory ? new DirectorySecurity() : new FileSecurity();
            access.SetSecurityDescriptorBinaryForm(_acl!, AccessControlSections.Access);
            if (_directory) new DirectoryInfo(_path).SetAccessControl((DirectorySecurity)access);
            else new FileInfo(_path).SetAccessControl((FileSecurity)access);
        }
        else File.SetUnixFileMode(_path, _mode);
    }
}

/// <summary>
/// One-shot runs (<c>-p</c>, <c>--prompt</c>, piped stdin) through <see cref="Program.Main"/>: only the final answer
/// reaches stdout, the mode gate, usage and run failures, session persistence and <c>--resume</c>, Ctrl+C, and a
/// malformed <c>.claude/settings.json</c>. Every run goes through <see cref="ProgramHarness"/>.
/// </summary>
[Collection("SequentialCli")]
public sealed class CommandLineOneShotTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cn-cli-oneshot-" + Guid.NewGuid().ToString("N"));
    private readonly string _projectRoot;
    private readonly string _stateHome;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");

    public CommandLineOneShotTests()
    {
        _projectRoot = Path.Combine(_root, "project");
        _stateHome = Path.Combine(_root, "state");
        Directory.CreateDirectory(Path.Combine(_projectRoot, ".codeninja"));
        File.WriteAllText(Path.Combine(_projectRoot, ".codeninja", "settings.json"), """
        {
            "defaultProfile": "mock",
            "providers": {
                "mock": {"endpoint": "https://mock.example.com", "apiKey": "mock-key"}
            },
            "profiles": [
                {"name": "mock", "type": "main", "provider": "mock", "model": "mock-model"}
            ]
        }
        """);

        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _projectRoot);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        Directory.Delete(_root, recursive: true);
    }

    private string SessionFolder => SessionPaths.GetSessionFolder(_projectRoot, _stateHome);

    /// <summary>
    /// Runs Main through the harness with the model answering through <paramref name="handler"/>, and with
    /// <paramref name="stdin"/> piped in when it is given.
    /// </summary>
    private Task<ProgramHarness.Result> RunAsync(string[] args,
        Func<IEnumerable<ChatMessage>, IAsyncEnumerable<ChatResponseUpdate>>? handler = null, string? stdin = null) =>
        ProgramHarness.RunAsync(args, clientFactory: _ => new MockChatClient(handler), stateHome: _stateHome, pipedStdin: stdin);

    /// <summary>Answers every request through the handler; without one, a request fails the run.</summary>
    private sealed class MockChatClient(Func<IEnumerable<ChatMessage>, IAsyncEnumerable<ChatResponseUpdate>>? handler) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotImplementedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            (handler ?? throw new InvalidOperationException("not called"))(messages);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Answer(string text)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate { Contents = [new TextContent(text)], Role = ChatRole.Assistant };
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Throw(Exception exception)
    {
        await Task.Yield();
        throw exception;
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    /// <summary>A first response with text and a Glob call, then the final answer once the call's result is in.</summary>
    private static async IAsyncEnumerable<ChatResponseUpdate> SearchThenAnswer(IEnumerable<ChatMessage> messages)
    {
        await Task.Yield();
        if (!messages.Any(m => m.Role == ChatRole.Tool))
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
            yield break;
        }
        yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("The final answer.")] };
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

    /// <summary>The result the latest session recorded for the <c>call_w</c> Write.</summary>
    private string? WriteResultOfLatestSession() =>
        SessionFiles.Transcript(SessionFiles.Latest(SessionFolder))
            .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Single(r => r.CallId == "call_w").Result?.ToString();

    [Theory]
    [InlineData("-p")]
    [InlineData("--prompt")]
    [InlineData("stdin")]
    public async Task SystemPrompt_ReplacesTheWholePrefixNotTheUserTask(string source)
    {
        const string system = "  @not-a-file\r\nα `Bash` --mode edit  \n";
        File.WriteAllText(Path.Combine(_projectRoot, "AGENTS.md"), "not sent");
        ChatMessage[] sent = [];
        string[] task = source == "stdin" ? [] : [source, "user task"];
        var run = await RunAsync(["--system-prompt", system, .. task], messages =>
        {
            sent = messages.ToArray();
            return Answer("ok");
        }, stdin: source == "stdin" ? "user task\n" : null);

        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Equal(system, Assert.Single(sent, m => m.Role == ChatRole.System).Text);
        var user = Assert.Single(sent, m => m.Role == ChatRole.User).Text;
        Assert.StartsWith(AgentMode.Ask.ContextBlock(Shells.ToolName(null)), user);
        Assert.EndsWith("user task", user);
        Assert.DoesNotContain("@not-a-file", user + run.Stdout + run.Stderr);
    }

    [Theory]
    [InlineData("", "-p", "task")]
    [InlineData(" \n", "-p", "task", "--worktree", "untouched")]
    [InlineData("private-value\0", "-p", "task", "--output-format", "jsonl")]
    [InlineData("private-value")]
    [InlineData("private-value", "--list-profiles")]
    [InlineData("private-value", "profiles", "list")]
    [InlineData("private-value", "isolated", "--proxy-port", "1234", "--model", "m", "-p", "task")]
    public async Task SystemPrompt_UsageErrorsBeforeTrustOrStartup(string system, params string[] args)
    {
        var userRoot = Path.Combine(_root, "user");
        var run = await ProgramHarness.RunAsync(["--system-prompt", system, .. args], userRoot: userRoot, trustProject: false, trustAnswer: "trust");
        Assert.Equal(2, run.ExitCode);
        Assert.Empty(run.Stdout);
        Assert.Contains("--system-prompt", run.Stderr);
        Assert.DoesNotContain("private-value", run.Stderr);
        Assert.False(File.Exists(Path.Combine(userRoot, "config", "codeninja", "settings.json")));
    }

    [Fact]
    public async Task SystemPrompt_UnsupportedSubcommandDoesNotEchoTheLiteral()
    {
        var run = await ProgramHarness.RunAsync(["acp", "--system-prompt", "private-value"]);
        Assert.Equal(2, run.ExitCode);
        Assert.Empty(run.Stdout);
        Assert.Contains("--system-prompt", run.Stderr);
        Assert.DoesNotContain("private-value", run.Stderr);
    }

    [Fact]
    public async Task SystemPrompt_SkipsUnusableVariantButNotEmptyStdin()
    {
        var path = Path.Combine(_projectRoot, ".codeninja", "settings.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"model\":", "\"promptVariant\":\"missing-variant\",\"model\":"));
        var normal = await RunAsync(["-p", "task"]);
        Assert.Equal(2, normal.ExitCode);
        Assert.Contains("missing-variant", normal.Stderr);
        var empty = await RunAsync(["--system-prompt", "literal"], stdin: " \n");
        Assert.Equal(2, empty.ExitCode);
        Assert.Contains("Prompt cannot be empty", empty.Stderr);
        var run = await RunAsync(["--system-prompt=--restricted", "-p", "task"], messages => Answer(messages.First().Text));
        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Equal("--restricted\n", run.Stdout);
    }

    [Fact]
    public async Task SystemPrompt_ResumeUsesThisInvocationsOverrideAndOnlyPersistsEffectiveHashes()
    {
        const string initial = "first-private-override";
        const string changed = "changed-private-override";
        var instructions = Path.Combine(_projectRoot, "AGENTS.md");
        File.WriteAllText(instructions, "first instructions");
        var first = await RunAsync(["-p", "first", "--mode", "edit", "--system-prompt", initial], _ => Answer("retained answer"));
        Assert.True(first.ExitCode == 0, first.Stderr);
        var path = SessionFiles.Single(SessionFolder);
        var header = PrefixHashes.FromJson(SessionFiles.Lines(path)[0].GetProperty("prefix"));
        Assert.Equal(PrefixHashes.Compute([], new PrefixParts(initial, "")) with { Tools = header.Tools }, header);
        File.WriteAllText(instructions, "updated instructions");
        var file = Path.Combine(_projectRoot, "denied");
        foreach (var system in new[] { initial, changed, null })
        {
            string[] option = system is null ? [] : ["--system-prompt", system];
            ChatMessage[] sent = [];
            var run = await RunAsync(["--resume", SessionFiles.IdOf(path), "-p", "next", .. option], messages =>
            {
                sent = messages.ToArray();
                return system is null ? WriteThenAnswer(sent, file) : Answer("done");
            });
            Assert.True(run.ExitCode == 0, run.Stderr);
            Assert.Contains(sent, message => message.Role == ChatRole.Assistant && message.Text == "retained answer");
            var prefix = Assert.Single(sent, message => message.Role == ChatRole.System).Text;
            if (system is null) Assert.Contains("updated instructions", prefix);
            else Assert.Equal(system, prefix);
            Assert.Equal(system != initial, run.Stderr.Contains("prefix changed", StringComparison.Ordinal));
            Assert.DoesNotContain("private-override", run.Stderr + run.Stdout);
        }
        var events = SessionFiles.Events(path, "prefix");
        Assert.Equal(2, events.Count);
        Assert.Equal(["variant"], header.ChangedParts(PrefixHashes.FromJson(events[0].GetProperty("prefix"))));
        Assert.False(File.Exists(file));
        Assert.StartsWith("tool call blocked", WriteResultOfLatestSession());
        Assert.All(Directory.EnumerateFiles(SessionFolder, "*", SearchOption.AllDirectories), entry => Assert.DoesNotContain("private-override", File.ReadAllText(entry)));
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Delegate(string context, string model)
    {
        await Task.Yield();
        var args = new Dictionary<string, object?> { ["description"] = "inspect", ["prompt"] = "child task", ["context"] = context, ["model"] = model };
        yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new FunctionCallContent("spawn", "Agent", args)] };
    }

    [Theory]
    [InlineData("fork")]
    [InlineData("fresh")]
    public async Task SystemPrompt_OnlyNativeForksInheritTheLiteral(string context)
    {
        File.WriteAllText(Path.Combine(_projectRoot, "AGENTS.md"), "worker instructions");
        var requests = new List<ChatMessage[]>();
        var run = await RunAsync(["--system-prompt", "root literal", "-p", "delegate"], messages =>
        {
            requests.Add(messages.ToArray());
            return requests.Count == 1 ? Delegate(context, "mock") : Answer("done");
        });

        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Equal(3, requests.Count);
        Assert.Equal("root literal", requests[0].First().Text);
        Assert.Equal("root literal", requests[2].First().Text);
        var child = Assert.Single(requests[1], m => m.Role == ChatRole.System).Text;
        if (context == "fork") Assert.Equal("root literal", child);
        else
        {
            Assert.Contains("worker instructions", child);
            Assert.Contains("fresh sub-agent", child);
            Assert.DoesNotContain("root literal", child);
        }
    }

    [Theory]
    [InlineData("chat-completions", "messages")]
    [InlineData("responses", "instructions")]
    [InlineData("anthropic", "system")]
    public async Task SystemPrompt_ConflictingExtraBlocksStartResumeAndForkBeforeProviderCall(string protocol, string field)
    {
        File.WriteAllText(Path.Combine(_projectRoot, ".codeninja", "settings.json"), $$$"""
            {"defaultProfile":"safe","providers":{"mock":{"endpoint":"https://mock.example.com","apiKey":"fake","protocol":"{{{protocol}}}"}},
             "profiles":[{"name":"safe","type":"main","provider":"mock","model":"m"},
                         {"name":"conflict","type":"main","provider":"mock","model":"m","extras":{"{{{field}}}":"private-extra"}}]}
            """);
        const string system = "private-literal";
        var requests = new List<ChatMessage[]>();
        var run = await RunAsync(["--system-prompt", system, "-p", "delegate"], messages =>
        {
            requests.Add(messages.ToArray());
            return requests.Count == 1 ? Delegate("fork", "conflict") : Answer("done");
        });
        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Equal(2, requests.Count);
        var result = Assert.Single(requests[1].SelectMany(m => m.Contents.OfType<FunctionResultContent>())).Result!.ToString();
        Assert.Contains($"extras.{field}", result);
        Assert.DoesNotContain("private-", result);

        var path = SessionFiles.Single(SessionFolder);
        var before = File.ReadAllText(path);
        foreach (var resume in new string[][] { [], ["--resume", SessionFiles.IdOf(path)] })
        {
            var rejected = await RunAsync([.. resume, "--profile", "conflict", "--system-prompt", system, "--output-format", "jsonl", "-p", "task"], messages =>
            {
                requests.Add(messages.ToArray());
                return Answer("unexpected");
            });
            Assert.Equal(2, rejected.ExitCode);
            Assert.Empty(rejected.Stdout);
            Assert.Contains($"extras.{field}", rejected.Stderr);
            Assert.DoesNotContain("private-", rejected.Stderr);
            Assert.Equal(before, File.ReadAllText(path));
            Assert.Equal(2, requests.Count);
        }
    }

    // The run's text and its tool line stay off stdout, whichever way the prompt arrives.
    [Theory]
    [InlineData("-p")]
    [InlineData("--prompt")]
    [InlineData("stdin")]
    public async Task OneShot_ToolUsingRun_PrintsOnlyTheFinalAnswerToStdout_Exit0(string source)
    {
        var (exitCode, stdout, stderr) = source == "stdin"
            ? await RunAsync([], SearchThenAnswer, stdin: "find the answer\n")
            : await RunAsync([source, "find the answer"], SearchThenAnswer);

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("The final answer.\n", stdout);
        Assert.DoesNotContain("The final answer.", stderr);
        Assert.DoesNotContain("Thinking about searching", stdout);
    }

    [Fact]
    public async Task OneShot_JsonlAcceptsAPipedPromptWithoutThePromptFlag()
    {
        var run = await RunAsync(["--output-format", "jsonl"], _ => Answer("ok"), stdin: "hello\n");

        Assert.True(run.ExitCode == 0, run.Stderr);
        using var last = JsonDocument.Parse(run.Stdout.TrimEnd().Split('\n')[^1]);
        Assert.Equal("result", last.RootElement.GetProperty("type").GetString());
        Assert.Equal("ok", last.RootElement.GetProperty("text").GetString());
    }

    [Session.PlatformFact(Session.Needs.Unprivileged)]
    public async Task OneShot_RepoWithUnreadableFileAndDirectory_StartsAndExits0()
    {
        File.WriteAllText(Path.Combine(_projectRoot, "healthy.py"), "def Healthy(): pass\n");
        string lockedFile = Path.Combine(_projectRoot, "locked.py");
        File.WriteAllText(lockedFile, "def LockedFile(): pass\n");
        string lockedDirectory = Path.Combine(_projectRoot, "locked");
        Directory.CreateDirectory(lockedDirectory);
        File.WriteAllText(Path.Combine(lockedDirectory, "inner.py"), "def LockedInner(): pass\n");
        using var file = new UnreadableFixturePath(lockedFile);
        using var directory = new UnreadableFixturePath(lockedDirectory);
        Assert.Throws<UnauthorizedAccessException>(() => File.ReadAllText(lockedFile));
        Assert.Throws<UnauthorizedAccessException>(() => Directory.GetFiles(lockedDirectory));

        string? systemPrompt = null;
        var (exitCode, stdout, stderr) = await RunAsync(["-p", "hello"], messages =>
        {
            systemPrompt = messages.FirstOrDefault(m => m.Role == ChatRole.System)?.Text;
            return Answer("hi");
        });

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("hi\n", stdout);
        Assert.DoesNotContain("Unhandled exception", stderr);
        Assert.DoesNotContain("repository map", stderr);
        Assert.NotNull(systemPrompt);
        Assert.Contains("healthy.py", systemPrompt);
    }

    [Theory]
    [InlineData(true, "--mode", "edit")]
    [InlineData(false, "--mode", "ask")]
    [InlineData(false)]
    public async Task OneShot_EditModeWritesTheFile_AskTheDefaultBlocksTheWrite_Exit0(bool written, params string[] mode)
    {
        string file = Path.Combine(_projectRoot, "src", "out.txt");

        var (exitCode, stdout, stderr) = await RunAsync(["-p", "write it", .. mode], m => WriteThenAnswer(m, file));

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("finished\n", stdout);
        Assert.Equal(written, File.Exists(file));
        if (written) Assert.Equal("hi\n", File.ReadAllText(file));
        Assert.Equal(!written, WriteResultOfLatestSession()!.StartsWith("tool call blocked", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OneShot_ResumeWithoutMode_RunsInAsk_EvenWhenSessionRecordedEdit()
    {
        var first = await RunAsync(["-p", "first", "--mode", "edit"], _ => Answer("ok"));
        Assert.True(first.ExitCode == 0, first.Stderr);
        string path = SessionFiles.Single(SessionFolder);

        string file = Path.Combine(_projectRoot, "src", "resumed.txt");
        var (exitCode, stdout, stderr) = await RunAsync(["--resume", SessionFiles.IdOf(path), "-p", "write it"],
            m => WriteThenAnswer(m, file));

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("finished\n", stdout);
        Assert.False(File.Exists(file));
        Assert.StartsWith("tool call blocked", WriteResultOfLatestSession());
        Assert.Equal(["edit", "ask"], SessionFiles.Events(path, "mode").Select(e => e.GetProperty("mode").GetString()));
    }

    [Theory]
    [InlineData("--profile", "")]
    [InlineData("--profile", "   ")]
    [InlineData("--resume", "")]
    [InlineData("--resume", "   ")]
    public async Task OneShot_ExplicitBlankProfileOrSessionId_DoesNotUseDefaultProfileOrLatestSession(string option, string value)
    {
        var first = await RunAsync(["-p", "first"], _ => Answer("ok"));
        Assert.True(first.ExitCode == 0, first.Stderr);
        var path = SessionFiles.Single(SessionFolder);
        var before = File.ReadAllText(path);

        var result = await RunAsync([option, value, "-p", "second"], _ => Answer("unexpected"));

        Assert.Equal(2, result.ExitCode);
        Assert.Empty(result.Stdout);
        Assert.Contains(option, result.Stderr);
        Assert.Equal(path, SessionFiles.Single(SessionFolder));
        Assert.Equal(before, File.ReadAllText(path));
    }

    // Each fails before any request: an empty prompt (flag or stdin), an unknown option, mode or profile, an unknown
    // resume id. `stdin` is piped in when set.
    [Theory]
    [InlineData(null, "-p", "")]
    [InlineData(null, "-p", "   ")]
    [InlineData("")]
    [InlineData("   \n")]
    [InlineData(null, "-p", "hello", "--unknown-option")]
    [InlineData(null, "-p", "hello", "--mode", "foo")]
    [InlineData(null, "-p", "hello", "--profile", "non-existent-profile")]
    [InlineData(null, "--resume", "0199a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b", "-p", "hello")]
    public async Task OneShot_UsageErrors_Exit2_NothingOnStdout(string? stdin, params string[] args)
    {
        var (exitCode, stdout, stderr) = await RunAsync(args, stdin: stdin);

        Assert.Equal(2, exitCode);
        Assert.Empty(stdout);
        Assert.NotEqual("", stderr);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneShot_ProviderFailureOrCanceledTurn_Exits1_NothingOnStdout(bool canceled)
    {
        Exception failure = canceled ? new OperationCanceledException() : new HttpRequestException("Provider connection lost");

        var (exitCode, stdout, stderr) = await RunAsync(["-p", "x"], _ => Throw(failure));

        Assert.Equal(1, exitCode);
        Assert.Empty(stdout);
        Assert.NotEqual("", stderr);
    }

    // The resumed one-shot runs in ask again, which the session already announced: its prompt is recorded as typed.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneShot_PersistsTheSession_AndResumeWithAPromptOrStdinAppendsTheNextTurn(bool viaStdin)
    {
        int turn = 0;
        Func<IEnumerable<ChatMessage>, IAsyncEnumerable<ChatResponseUpdate>> answer = _ => Answer($"Answer for turn {++turn}");

        var first = await RunAsync(["-p", "First prompt"], answer);

        Assert.True(first.ExitCode == 0, first.Stderr);
        Assert.Equal("Answer for turn 1\n", first.Stdout);
        string path = SessionFiles.Single(SessionFolder);
        var transcript = SessionFiles.Transcript(path);
        Assert.Equal([ChatRole.User, ChatRole.Assistant], transcript.Select(m => m.Role));
        Assert.EndsWith("\nFirst prompt", transcript[0].Text);
        Assert.Equal("Answer for turn 1", transcript[1].Text);

        var second = viaStdin
            ? await RunAsync(["--resume"], answer, stdin: "Second prompt\n")
            : await RunAsync(["--resume", "-p", "Second prompt"], answer);

        Assert.True(second.ExitCode == 0, second.Stderr);
        Assert.Equal("Answer for turn 2\n", second.Stdout);
        Assert.Equal(path, SessionFiles.Single(SessionFolder));
        transcript = SessionFiles.Transcript(path);
        Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.User, ChatRole.Assistant], transcript.Select(m => m.Role));
        Assert.Equal("Second prompt", transcript[2].Text);
        Assert.Equal("Answer for turn 2", transcript[3].Text);
    }

    // Ctrl+C in a one-shot run: the first cancels the turn and the second, or one with no turn running, exits 1; once the
    // answer is on stdout, it exits 0 and writes nothing more.
    [Fact]
    public void OneShotTerminal_CtrlC_FirstCancelsTheTurn_SecondExits1_AfterTheAnswerExits0WritingNothing()
    {
        int? exitCode = null;
        using (var terminal = new OneShotTerminal(new StringWriter(), new StringWriter(), onExit: code => exitCode = code))
        using (var cts = new CancellationTokenSource())
        using (terminal.RegisterTurnCancellation(cts))
        {
            terminal.HandleCancelKey(null);
            Assert.True(cts.IsCancellationRequested);
            Assert.Null(exitCode);

            terminal.HandleCancelKey(null);
            Assert.Equal(1, exitCode);
        }

        foreach (string? answer in new[] { null, "done", "" })
        {
            exitCode = null;
            var stdout = new StringWriter();
            using var terminal = new OneShotTerminal(stdout, new StringWriter(), onExit: code => exitCode = code);
            if (answer != null) terminal.DeliverFinalAnswer(answer);
            string written = stdout.ToString();

            terminal.HandleCancelKey(null);

            Assert.Equal(answer == null ? 1 : 0, exitCode);
            Assert.Equal(written, stdout.ToString());
        }
    }

    // The early diagnostic is drained into the log of the session the run uses, a resumed one too, and no other log is
    // left behind.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneShot_MalformedClaudeSettings_WarnsOnStderr_AndLogsToTheSessionLog_Exit0(bool resume)
    {
        string? resumedId = null;
        if (resume)
        {
            Assert.Equal(0, (await RunAsync(["-p", "First prompt"], _ => Answer("Mock answer"))).ExitCode);
            resumedId = SessionFiles.IdOf(SessionFiles.Single(SessionFolder));
        }
        string claudeSettings = Path.Combine(_projectRoot, ".claude", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(claudeSettings)!);
        File.WriteAllText(claudeSettings, "{ invalid json content");

        var (exitCode, stdout, stderr) = await RunAsync(
            resumedId is null ? ["-p", "hello"] : ["--resume", resumedId, "-p", "Second prompt"], _ => Answer("Mock answer"));

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("Mock answer\n", stdout);
        Assert.Contains(claudeSettings, stderr);
        string sessionId = SessionFiles.IdOf(SessionFiles.Single(SessionFolder));
        Assert.Equal(resumedId ?? sessionId, sessionId);
        string log = Assert.Single(Directory.GetFiles(SessionFolder, "*.log.jsonl"));
        Assert.Equal(Path.Combine(SessionFolder, sessionId + ".log.jsonl"), log);
        Assert.Contains(File.ReadAllLines(log).Select(line => JsonDocument.Parse(line).RootElement.Clone()), record =>
            record.GetProperty("kind").GetString() == "hook"
            && record.GetProperty("session").GetString() == sessionId
            && record.GetProperty("file").GetString()!.EndsWith("settings.json", StringComparison.Ordinal)
            && record.TryGetProperty("error", out _));
    }
}
