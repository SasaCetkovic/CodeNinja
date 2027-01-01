using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using static CodeNinja.Tests.Cli.HerdrReporterTests;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The Herdr reports of the interactive REPL on <see cref="TestRepl"/>, inside a Herdr pane as the <c>HERDR_*</c>
/// variables describe it, with a fake <c>herdr</c>: <c>working</c> while it works, <c>idle</c> at its prompt,
/// <c>blocked</c> with the question at the plan offer, the session to resume once its file exists and <c>codeninja</c>
/// is on PATH (with <c>-w</c> in a worktree, the new id after a switch), the release at the end, one <c>herdr</c> record
/// for the first failure, a terminal that is the same with Herdr or without it, and nothing at all in a one-shot run, with
/// <c>herdr.enabled</c> false or outside Herdr.
/// </summary>
public sealed class ReplHerdrTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly string _root = Directory.CreateTempSubdirectory("cn-herdr-").FullName;
    private readonly StringWriter _stdout = new();
    private readonly StringWriter _stderr = new();

    private string Project => Path.Combine(_root, "project");
    private string Sessions => Path.Combine(_root, "sessions");

    public ReplHerdrTests()
    {
        Directory.CreateDirectory(Project);
        Directory.CreateDirectory(Path.Combine(_root, "home"));
        Directory.CreateDirectory(Path.Combine(_root, "config"));
    }

    public void Dispose() => Directory.Delete(_root, true);

    private static Settings Settings(bool? herdr = null, bool? metadata = null) => new(
        DefaultProfile: "parent", Profiles: [
            new("parent", Model: "parent-model", Endpoint: "https://example.com/v1", ApiKey: "key", PromptVariant: "glm",
                ContextWindow: metadata == true ? 1_000 : null)
        ],
        Jev: new JevSettings(ApiKey: ""),
        Herdr: herdr is null && metadata is null ? null : new HerdrSettings(herdr, metadata));

    /// <summary>Answers each request with the next round; <see cref="OnRequestAsync"/> runs first, with the request's number from 1.</summary>
    private sealed class Handler(params string[] rounds) : HttpMessageHandler
    {
        private readonly ConcurrentQueue<string> _rounds = new(rounds);
        private int _requests;

        public Func<int, CancellationToken, Task>? OnRequestAsync { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int number = Interlocked.Increment(ref _requests);
            if (OnRequestAsync is { } onRequest) await onRequest(number, cancellationToken);
            string response = _rounds.TryDequeue(out var round) ? round : Text("answer");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + response + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }

    /// <summary>A request the test holds open: <see cref="Entered"/> completes when it arrives, and it answers once released.</summary>
    private sealed class Gate
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        public async Task HoldAsync(CancellationToken cancellationToken)
        {
            _entered.TrySetResult();
            await _released.Task.WaitAsync(cancellationToken);
        }

        public void Release() => _released.TrySetResult();
    }

    private static string? LastState(FakeHerdr herdr) => herdr.Reports.LastOrDefault() is { } last ? FakeHerdr.Value(last, "--state") : null;

    private static string Text(string content) => FakeChatSse.Text(content);

    private static string Call(string name, object arguments, string id) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { tool_calls = new[] { new
        {
            index = 0, id, type = "function", function = new { name, arguments = JsonSerializer.Serialize(arguments, TestJson.Options) }
        } } } } } }, TestJson.Options);

    private Task<Repl> CreateAsync(
        Handler handler,
        ITerminal terminal,
        FakeHerdr? herdr,
        Settings? settings = null,
        Func<string, string?>? environment = null,
        bool codeninjaOnPath = true,
        string? worktree = null,
        AgentMode mode = AgentMode.Ask,
        ITmuxRunner? tmux = null)
    {
        settings ??= Settings();
        return TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("parent"), terminal, new ReplOptions
        {
            ClientFactory = profile => new ChatCompletionsClient(new HttpClient(handler), profile),
            SessionFolder = Sessions, ProfileName = "parent", InitialMode = mode,
            UserHomeOverride = Path.Combine(_root, "home"), XdgConfigHomeOverride = Path.Combine(_root, "config"),
            ResolveExecutable = name => (name == "codeninja" && codeninjaOnPath) || (name == "tmux" && tmux is not null)
                ? Path.Combine(_root, name) : null,
            HerdrEnvironment = environment ?? InsideHerdr,
            HerdrRunner = herdr,
            TmuxRunner = tmux,
            TmuxEnvironment = name => tmux is null ? null : name switch { "TMUX" => "/tmp/tmux-1/default,1,0", "TMUX_PANE" => "%0", _ => null },
            WorktreeName = worktree
        });
    }

    private sealed class FakeChatPane : ITmuxRunner
    {
        public TaskCompletionSource<string> Inbox { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<TmuxResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            var args = arguments.ToArray();
            if (args[0] == "split-window" && Array.IndexOf(args, "tmux-chat") is var command and >= 0)
            {
                Inbox.TrySetResult(args[command + 2]);
                return Task.FromResult(TmuxResult.Success("%1 100\n"));
            }

            return Task.FromResult(TmuxResult.Success());
        }
    }

    private string RootId() => SessionFiles.IdOf(SessionFiles.Latest(Sessions));

    private static JsonElement[] LogLines(string path, string kind) => !File.Exists(path)
        ? []
        : SessionFiles.Lines(path)
            .Where(line => line.GetProperty("kind").GetString() == kind).ToArray();

    /// <summary>What follows <c>--</c>: the command that resumes the session; empty when the report names none.</summary>
    private static string[] Resume(string[] report) =>
        Array.IndexOf(report, "--") is var dash and >= 0 ? report[(dash + 1)..] : [];

    [Fact]
    public async Task ATurnThePlanOfferAndTheEnd_ReportWorkingIdleBlockedWithTheQuestion_ThenReleaseThePane()
    {
        var herdr = new FakeHerdr();
        string plan = Path.Combine(Project, ".agents", "plans", "plan.md");
        var handler = new Handler(Call("Write", new { file_path = plan, content = "# Plan\n" }, "write-plan"), Text("planned"));
        using var input = new GatedInput();
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync(handler, terminal, herdr, mode: AgentMode.Plan))
        {
            var running = Task.Run(() => repl.RunAsync());
            await Until(() => herdr.Reports.LastOrDefault() is { } last && FakeHerdr.Value(last, "--state") == "idle");

            input.Give("plan it");
            await Until(() => herdr.Reports.LastOrDefault() is { } last && FakeHerdr.Value(last, "--state") == "blocked");
            var blocked = herdr.Reports[^1];
            Assert.Contains("Implement in edit mode?", _stdout.ToString());

            input.Give("n");
            await Until(() => herdr.Reports.Length > Array.IndexOf(herdr.Reports, blocked) + 1 &&
                              FakeHerdr.Value(herdr.Reports[^1], "--state") == "idle");
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
            Assert.Equal("Implement in edit mode?", FakeHerdr.Value(blocked, "--message"));
        }

        var commands = herdr.Commands;
        Assert.All(commands[..^1], c => Assert.Equal(["pane", "report-agent", "w1:p7", "--source", "codeninja", "--agent", "codeninja", "--state"], c[..8]));
        Assert.Equal(["pane", "release-agent", "w1:p7", "--source", "codeninja", "--agent", "codeninja", "--seq"], commands[^1][..^1]);
        var seqs = commands.Select(c => long.Parse(FakeHerdr.Value(c, "--seq")!)).ToArray();
        Assert.Equal(seqs.Order(), seqs);
        Assert.Equal(seqs.Length, seqs.Distinct().Count());
        Assert.All(commands.Where(c => FakeHerdr.Value(c, "--state") is "idle" or "working"), c => Assert.Null(FakeHerdr.Value(c, "--message")));
    }

    [Fact]
    public async Task WhileATurnRuns_AndWhileTheTurnAPlanOfferAcceptedRuns_HerdrShowsWorking()
    {
        var herdr = new FakeHerdr();
        var prompt = new Gate();
        var implementation = new Gate();
        string plan = Path.Combine(Project, ".agents", "plans", "plan.md");
        // Request 1: the prompt's turn, held, which writes the plan; 2: its answer; 3: the plan's edit turn, held.
        var handler = new Handler(Call("Write", new { file_path = plan, content = "# Plan\n" }, "write-plan"), Text("planned"), Text("implemented"))
        {
            OnRequestAsync = (number, token) => number switch
            {
                1 => prompt.HoldAsync(token),
                3 => implementation.HoldAsync(token),
                _ => Task.CompletedTask
            }
        };
        using var input = new GatedInput();
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync(handler, terminal, herdr, mode: AgentMode.Plan))
        {
            var running = Task.Run(() => repl.RunAsync());
            await Until(() => LastState(herdr) == "idle");

            input.Give("plan it");
            await prompt.Entered.WaitAsync(Wait);
            await Until(() => LastState(herdr) == "working");
            prompt.Release();
            await Until(() => LastState(herdr) == "blocked");

            input.Give("y");
            await implementation.Entered.WaitAsync(Wait);
            await Until(() => LastState(herdr) == "working");
            Assert.Null(FakeHerdr.Value(herdr.Reports[^1], "--message"));
            implementation.Release();
            await Until(() => LastState(herdr) == "idle");
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Contains("implemented", _stdout.ToString());
    }

    [Fact]
    public async Task TheHandoffOffer_ReportsBlocked_WithItsQuestion()
    {
        var herdr = new FakeHerdr();
        // The turn's answer, then the handoff's notes.
        var handler = new Handler(Text("hello"), Text("### Decisions\nnone"));
        using var input = new GatedInput();
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync(handler, terminal, herdr))
        {
            var running = Task.Run(() => repl.RunAsync());
            input.Give("hi");
            input.Give("/handoff");
            await Until(() => LastState(herdr) == "blocked");
            Assert.Contains("Start a fresh session from it?", _stdout.ToString());
            Assert.Equal("Start a fresh session from it?", FakeHerdr.Value(herdr.Reports[^1], "--message"));

            input.Give("n");
            await Until(() => LastState(herdr) == "idle");
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }
    }

    [Fact]
    public async Task FailedReports_AfterASessionSwitch_LogOneHerdrRecordInTheNewSessionsLogToo()
    {
        var herdr = new FakeHerdr { Fail = "cannot connect to /tmp/herdr.sock" };
        using var input = new GatedInput();
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync(new Handler(), terminal, herdr))
        {
            var running = Task.Run(() => repl.RunAsync());
            input.Give("hello");
            await Until(() => SessionFiles.All(Sessions).Count == 1 && LastState(herdr) == "idle" &&
                              LogLines(Path.Combine(Sessions, RootId() + ".log.jsonl"), "herdr").Length == 1);
            input.Give("/clear");
            input.Give("again");
            await Until(() => SessionFiles.All(Sessions).Count == 2 && LastState(herdr) == "idle" &&
                              LogLines(Path.Combine(Sessions, SessionFiles.IdOf(SessionFiles.All(Sessions)[0]) + ".log.jsonl"), "herdr").Length == 1);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        // Newest first: the session /clear started, then the first one.
        var sessions = SessionFiles.All(Sessions);
        foreach (var session in sessions)
        {
            var line = Assert.Single(LogLines(Path.Combine(Sessions, SessionFiles.IdOf(session) + ".log.jsonl"), "herdr"));
            Assert.Equal("cannot connect to /tmp/herdr.sock", line.GetProperty("error").GetString());
        }
    }

    [Fact]
    public async Task OnceTheSessionFileExists_AndCodeNinjaIsOnPath_EachReportNamesTheSessionToResume()
    {
        var herdr = new FakeHerdr();
        using var input = new GatedInput();
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync(new Handler(), terminal, herdr))
        {
            var running = Task.Run(() => repl.RunAsync());
            await Until(() => herdr.Reports.Any(r => FakeHerdr.Value(r, "--state") == "idle"));

            // No session file yet: nothing to resume.
            Assert.All(herdr.Reports, r => Assert.Null(FakeHerdr.Value(r, "--agent-session-id")));
            input.Give("hello");
            await Until(() => herdr.Reports.LastOrDefault() is { } last && FakeHerdr.Value(last, "--agent-session-id") is not null &&
                              FakeHerdr.Value(last, "--state") == "idle");
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        string id = RootId();
        var report = herdr.Reports[^1];
        Assert.Equal(id, FakeHerdr.Value(report, "--agent-session-id"));
        Assert.Equal(["codeninja", "--resume", id], Resume(report));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClearReplacesTheWorktreeResumeCommandUntilTheNextFirstPromptIsSaved(bool metadata)
    {
        var herdr = new FakeHerdr();
        var first = new Gate();
        var fresh = new Gate();
        var handler = new Handler { OnRequestAsync = (number, token) => (number == 1 ? first : fresh).HoldAsync(token) };
        using var input = new GatedInput();
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using var repl = await CreateAsync(handler, terminal, herdr, Settings(metadata: metadata), worktree: "feature-x");
        var running = Task.Run(() => repl.RunAsync());
        await Until(() => LastState(herdr) == "idle");
        Assert.Empty(Resume(herdr.Reports[^1]));

        bool Reported(string state, string? id)
        {
            var last = herdr.Reports[^1];
            return FakeHerdr.Value(last, "--state") == state && FakeHerdr.Value(last, "--agent-session-id") == id;
        }

        async Task CheckFirstTurnAsync(string prompt, Gate turn, string? previous = null)
        {
            input.Give(prompt);
            await turn.Entered.WaitAsync(Wait);
            var id = SessionFiles.IdOf(Assert.Single(SessionFiles.All(Sessions), path => path != previous));
            try
            {
                await Until(() => Reported("working", id));
                Assert.Equal(["codeninja", "-w", "feature-x", "--resume", id], Resume(herdr.Reports[^1]));
            }
            finally
            {
                turn.Release();
            }

            await Until(() => Reported("idle", id));
        }

        await CheckFirstTurnAsync("hello", first);
        var previous = SessionFiles.Single(Sessions);
        input.Give("/clear");
        await Until(() => Reported("idle", null));
        Assert.Equal(["codeninja", "-w", "feature-x"], Resume(herdr.Reports[^1]));
        Assert.Equal(previous, SessionFiles.Single(Sessions));
        Assert.DoesNotContain(herdr.Commands, c => c[1] == "release-agent");

        await CheckFirstTurnAsync("fresh", fresh, previous);
        input.Give(null);
        Assert.Equal(0, await running.WaitAsync(Wait));
    }

    [Fact]
    public async Task WithoutCodeNinjaOnPath_NoReportNamesASession()
    {
        var herdr = new FakeHerdr();
        using var input = new GatedInput();
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync(new Handler(), terminal, herdr, codeninjaOnPath: false))
        {
            var running = Task.Run(() => repl.RunAsync());
            input.Give("hello");
            await Until(() => SessionFiles.All(Sessions).Count == 1 && LastState(herdr) == "idle");
            input.Give("again");
            await Until(() => herdr.Reports.Length >= 2 && LastState(herdr) == "idle");
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.NotEmpty(herdr.Reports);
        Assert.All(herdr.Reports, r => Assert.Empty(Resume(r)));
    }

    [Fact]
    public async Task AfterASessionSwitch_TheReportsNameTheNewSession()
    {
        // A recorded session, then a fresh REPL that resumes it.
        await using (var first = await CreateAsync(new Handler(), new OneShotTerminal(_stdout, _stderr), herdr: null))
        {
            Assert.Equal(0, await first.RunOneShotAsync("hello"));
        }

        string recorded = RootId();
        var herdr = new FakeHerdr();
        using var input = new GatedInput();
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync(new Handler(), terminal, herdr))
        {
            var running = Task.Run(() => repl.RunAsync());
            await Until(() => herdr.Reports.Any(r => FakeHerdr.Value(r, "--state") == "idle"));
            input.Give("/resume " + recorded);
            await Until(() => herdr.Reports.LastOrDefault() is { } last && FakeHerdr.Value(last, "--agent-session-id") == recorded &&
                              FakeHerdr.Value(last, "--state") == "idle");
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Equal(["codeninja", "--resume", recorded], Resume(herdr.Reports[^1]));
    }

    [Fact]
    public async Task FailedReports_LogOneHerdrRecord_AndTheSessionRunsOn()
    {
        var herdr = new FakeHerdr { Fail = "cannot connect to /tmp/herdr.sock" };
        using var input = new GatedInput();
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync(new Handler(), terminal, herdr))
        {
            var running = Task.Run(() => repl.RunAsync());
            await Until(() => LastState(herdr) == "idle");
            input.Give("hello");
            await Until(() => SessionFiles.All(Sessions).Count == 1 && LastState(herdr) == "idle" &&
                              LogLines(Path.Combine(Sessions, RootId() + ".log.jsonl"), "herdr").Length == 1);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        var line = Assert.Single(LogLines(Path.Combine(Sessions, RootId() + ".log.jsonl"), "herdr"));
        Assert.Equal("report-agent", line.GetProperty("command").GetString());
        Assert.Equal("cannot connect to /tmp/herdr.sock", line.GetProperty("error").GetString());
        Assert.Contains("answer", _stdout.ToString());
        Assert.DoesNotContain("herdr", _stdout.ToString() + _stderr.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TheTerminal_IsTheSameWithHerdrAndWithout()
    {
        string Run(string folder) => Path.Combine(_root, folder);
        var outputs = new List<(string Stdout, string Stderr)>();
        foreach (var (folder, herdr) in new[] { ("without", (FakeHerdr?)null), ("with", new FakeHerdr()) })
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            using var input = new GatedInput();
            using var terminal = new ConsoleTerminal(input, stdout, stderr, onExit: _ => { }, width: 200);
            var settings = Settings();
            await using (var repl = await TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("parent"), terminal, new ReplOptions
                         {
                             ClientFactory = profile => new ChatCompletionsClient(new HttpClient(new Handler()), profile),
                             SessionFolder = Run(folder), ProfileName = "parent",
                             UserHomeOverride = Path.Combine(_root, "home"), XdgConfigHomeOverride = Path.Combine(_root, "config"),
                             ResolveExecutable = name => name == "codeninja" ? Path.Combine(_root, "codeninja") : null,
                             HerdrEnvironment = herdr is null ? _ => null : InsideHerdr,
                             HerdrRunner = herdr
                         }))
            {
                var running = Task.Run(() => repl.RunAsync());
                input.Give("hello");
                if (herdr is not null)
                {
                    await Until(() => SessionFiles.All(Run(folder)).Count == 1 && LastState(herdr) == "idle");
                }
                input.Give("/plan");
                input.Give("again");
                input.Give(null);
                Assert.Equal(0, await running.WaitAsync(Wait));
            }

            string id = SessionFiles.IdOf(SessionFiles.Single(Run(folder)));
            outputs.Add((stdout.ToString().Replace(id, "<id>"), stderr.ToString().Replace(id, "<id>")));
            if (herdr is not null) Assert.NotEmpty(herdr.Reports);
        }

        Assert.Equal(outputs[0], outputs[1]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task MetadataNotEnabled_LeavesOnlyLifecycleAndResumeReports(bool? metadata)
    {
        var herdr = new FakeHerdr();
        using var input = new GatedInput();
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync(new Handler(), terminal, herdr, Settings(metadata: metadata)))
        {
            var running = Task.Run(() => repl.RunAsync());
            input.Give("hello");
            await Until(() => herdr.Reports.LastOrDefault() is { } last && FakeHerdr.Value(last, "--agent-session-id") is not null &&
                              FakeHerdr.Value(last, "--state") == "idle");
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Empty(herdr.Metadata);
        Assert.Equal(RootId(), FakeHerdr.Value(herdr.Reports[^1], "--agent-session-id"));
        Assert.Equal("release-agent", herdr.Commands[^1][1]);
    }

    [Fact]
    public async Task OptInMetadataShowsCumulativeUsageAndCurrentActivity_AndClearsUponSessionSwitchAndExit()
    {
        const string privatePrompt = "private user prompt";
        const string privateReply = "private assistant reply";
        const string privateToolArg = "private content to write";
        static string Tokens(int input, int output) => $$$"""{"choices":[{"delta":{"content":"{{{privateReply}}}"}}],"usage":{"prompt_tokens":{{{input}}},"completion_tokens":{{{output}}}}}""";
        var herdr = new FakeHerdr();
        var turn = new Gate();
        var handler = new Handler(
            Tokens(100, 8),
            Call("Write", new { file_path = Path.Combine(Project, ".agents", "plans", "plan.md"), content = privateToolArg }, "write-plan"),
            Tokens(250, 12))
        {
            OnRequestAsync = (number, token) => number == 2 ? turn.HoldAsync(token) : Task.CompletedTask
        };
        using var input = new GatedInput();
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync(handler, terminal, herdr, Settings(metadata: true), mode: AgentMode.Plan))
        {
            var running = Task.Run(() => repl.RunAsync());
            await Until(() => LastMetadataMatches(herdr, "codeninja_activity=Ready"));
            Assert.Equal("parent", FakeHerdr.Value(herdr.Metadata[^1], "--display-agent"));
            Assert.Contains("codeninja_input_tokens", FakeHerdr.Values(herdr.Metadata[^1], "--clear-token"));
            Assert.Contains("codeninja_input_tokens_label", FakeHerdr.Values(herdr.Metadata[^1], "--clear-token"));

            input.Give(privatePrompt);
            await Until(() => LastMetadataMatches(herdr, "codeninja_activity=Ready", "codeninja_input_tokens=100", "codeninja_output_tokens=8", "codeninja_context=10%"));
            Assert.Contains("idle=Ready · ctx 10%", FakeHerdr.Values(herdr.Metadata[^1], "--state-label"));

            input.Give("plan it");
            await turn.Entered.WaitAsync(Wait);
            await Until(() => LastMetadataMatches(herdr, "codeninja_activity=Working", "codeninja_input_tokens=100"));
            turn.Release();
            await Until(() => LastMetadataMatches(herdr, "codeninja_activity=Waiting for input", "codeninja_context=25%"));
            Assert.Equal("Implement in edit mode?", FakeHerdr.Value(herdr.Reports[^1], "--message"));
            input.Give("n");
            await Until(() => LastMetadataMatches(herdr, "codeninja_activity=Ready", "codeninja_input_tokens=350*", "codeninja_output_tokens=20*", "codeninja_context=25%"));
            int beforeClear = herdr.Metadata.Length;

            input.Give("/clear");
            await Until(() => herdr.Metadata.Length > beforeClear && LastMetadataMatches(herdr, "codeninja_activity=Ready") &&
                              FakeHerdr.Values(herdr.Metadata[^1], "--clear-token").Contains("codeninja_input_tokens"));
            Assert.Contains(herdr.Metadata[beforeClear..], c => c.Contains("--clear-state-labels"));
            Assert.DoesNotContain("codeninja_context=25%", herdr.Metadata[^1]);

            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Equal("release-agent", herdr.Commands[^1][1]);
        Assert.Contains("--clear-state-labels", herdr.Commands[^2]);
        Assert.Contains("--clear-display-agent", herdr.Commands[^2]);
        Assert.DoesNotContain(herdr.Metadata.SelectMany(c => c), a => a.Contains(privatePrompt) || a.Contains(privateReply) ||
            a.Contains(privateToolArg) || a.Contains("Implement in edit mode?"));
    }

    [Fact]
    public async Task AChatForkUpdatesIdleUsageWithoutReplacingTheRootContext()
    {
        var herdr = new FakeHerdr();
        var chat = new FakeChatPane();
        var handler = new Handler(
            """{"choices":[{"delta":{"content":"main answer"}}],"usage":{"prompt_tokens":100,"completion_tokens":8}}""",
            """{"choices":[{"delta":{"content":"fork answer"}}],"usage":{"prompt_tokens":500,"completion_tokens":4}}""");
        var settings = Settings(metadata: true) with { Tmux = new TmuxSettings(Enabled: true) };
        using var input = new GatedInput();
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using var repl = await CreateAsync(handler, terminal, herdr, settings, tmux: chat);
        var running = Task.Run(() => repl.RunAsync());
        var inbox = await chat.Inbox.Task.WaitAsync(Wait);
        input.Give("main turn");
        await Until(() => LastMetadataMatches(herdr, "codeninja_activity=Ready", "codeninja_input_tokens=100", "codeninja_context=10%"));
        int lifecycleReports = herdr.Reports.Length;

        File.AppendAllText(inbox, "@main a private fork question\n");
        await Until(() => LastMetadataMatches(herdr, "codeninja_activity=Ready", "codeninja_input_tokens=600", "codeninja_output_tokens=12", "codeninja_context=10%"));
        Assert.Equal(lifecycleReports, herdr.Reports.Length);
        Assert.DoesNotContain(herdr.Metadata.SelectMany(c => c), a => a.Contains("a private fork question") || a.Contains("fork answer"));

        input.Give(null);
        Assert.Equal(0, await running.WaitAsync(Wait));
    }

    [Fact]
    public async Task OptInMetadataTracksAProfileSwitchWithoutAnotherTurn()
    {
        var herdr = new FakeHerdr();
        var settings = Settings(metadata: true);
        var profile = settings.ProfileNamed("parent");
        settings = settings with { Profiles = [profile, profile with { Name = "second", Model = "second-model" }] };
        using var input = new GatedInput();
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using var repl = await CreateAsync(new Handler(), terminal, herdr, settings);
        var running = Task.Run(() => repl.RunAsync());
        await Until(() => LastMetadataMatches(herdr, "codeninja_activity=Ready", "codeninja_model=parent-model"));

        input.Give("/profile second");
        await Until(() => LastMetadataMatches(herdr, "codeninja_activity=Ready", "codeninja_model=second-model"));
        Assert.Equal("second", FakeHerdr.Value(herdr.Metadata[^1], "--display-agent"));

        input.Give(null);
        Assert.Equal(0, await running.WaitAsync(Wait));
    }

    private static bool LastMetadataMatches(FakeHerdr herdr, params string[] expected) => herdr.Metadata.LastOrDefault() is { } last &&
        expected.All(token => FakeHerdr.Values(last, "--token").Contains(token));

    [Fact]
    public async Task AOneShotRun_ReportsNothing()
    {
        var herdr = new FakeHerdr();
        await using (var repl = await CreateAsync(new Handler(), new OneShotTerminal(_stdout, _stderr), herdr, Settings(metadata: true)))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("hello"));
        }

        Assert.Empty(herdr.Commands);
        Assert.Empty(LogLines(Path.Combine(Sessions, RootId() + ".log.jsonl"), "startup-note"));
    }

    [Fact]
    public async Task HerdrEnabledFalse_ReportsNothing_AndLogsNoNote()
    {
        var herdr = new FakeHerdr();
        var terminal = new ConsoleTerminal(new StringReader("hello\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync(new Handler(), terminal, herdr, Settings(herdr: false, metadata: true)))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Empty(herdr.Commands);
        Assert.Empty(LogLines(Path.Combine(Sessions, RootId() + ".log.jsonl"), "startup-note"));
    }

    [Fact]
    public async Task RestrictedSessionsDoNotStartHerdrEvenWithExplicitOptIn()
    {
        var herdr = new FakeHerdr();
        var settings = Settings(herdr: true, metadata: true) with { Restricted = true };
        using var terminal = new ConsoleTerminal(new StringReader("hello\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync(new Handler(), terminal, herdr, settings))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Empty(herdr.Commands);
    }

    [Fact]
    public async Task OutsideHerdr_ReportsNothing_AndAPartialHerdrEnvironmentLogsOneNote()
    {
        var outside = new FakeHerdr();
        var terminal = new ConsoleTerminal(new StringReader("hello\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync(new Handler(), terminal, outside, environment: _ => null))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Empty(outside.Commands);
        Assert.Empty(LogLines(Path.Combine(Sessions, RootId() + ".log.jsonl"), "startup-note"));

        var partial = new FakeHerdr();
        string sessions = Sessions;
        Directory.Delete(sessions, true);
        terminal = new ConsoleTerminal(new StringReader("hello\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync(new Handler(), terminal, partial, environment: name => name == "HERDR_PANE_ID" ? null : InsideHerdr(name)))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Empty(partial.Commands);
        var note = Assert.Single(LogLines(Path.Combine(Sessions, RootId() + ".log.jsonl"), "startup-note"));
        Assert.Equal("CodeNinja runs inside Herdr (HERDR_ENV is 1), but HERDR_PANE_ID is not set, so it reports nothing to Herdr",
            note.GetProperty("message").GetString());
    }

    /// <summary>Input whose every line waits for <see cref="Give"/> (null for the end of input).</summary>
    private sealed class GatedInput : TextReader
    {
        private readonly BlockingCollection<string?> _lines = new();

        public void Give(string? line) => _lines.Add(line);

        public override string? ReadLine() => _lines.TryTake(out var line, TimeSpan.FromSeconds(20)) ? line : null;

        protected override void Dispose(bool disposing)
        {
            if (disposing) _lines.Dispose();
            base.Dispose(disposing);
        }
    }
}
