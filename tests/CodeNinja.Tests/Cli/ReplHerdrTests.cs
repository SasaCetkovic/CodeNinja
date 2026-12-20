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

    private static Settings Settings(bool? herdr = null) => new(
        DefaultProfile: "parent", Profiles: [
            new("parent", Model: "parent-model", Endpoint: "https://example.com/v1", ApiKey: "key", PromptVariant: "glm")
        ],
        Jev: new JevSettings(ApiKey: ""),
        Herdr: herdr is null ? null : new HerdrSettings(herdr));

    private static string? InsideHerdr(string name) => name switch
    {
        "HERDR_ENV" => "1",
        "HERDR_PANE_ID" => "w1:p7",
        "HERDR_BIN_PATH" => "/opt/homebrew/bin/herdr",
        "HERDR_SOCKET_PATH" => "/tmp/herdr.sock",
        _ => null
    };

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

    private Task<Repl> CreateAsync(Handler handler, ITerminal terminal, FakeHerdr? herdr, Settings? settings = null,
        Func<string, string?>? environment = null, bool codeninjaOnPath = true, string? worktree = null, AgentMode mode = AgentMode.Ask)
    {
        settings ??= Settings();
        return TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("parent"), terminal, new ReplOptions
        {
            ClientFactory = profile => new ChatCompletionsClient(new HttpClient(handler), profile),
            SessionFolder = Sessions, ProfileName = "parent", InitialMode = mode,
            UserHomeOverride = Path.Combine(_root, "home"), XdgConfigHomeOverride = Path.Combine(_root, "config"),
            ResolveExecutable = name => name == "codeninja" && codeninjaOnPath ? "/usr/local/bin/codeninja" : null,
            HerdrEnvironment = environment ?? InsideHerdr,
            HerdrRunner = herdr,
            WorktreeName = worktree
        });
    }

    private string RootId() => SessionFiles.IdOf(SessionFiles.Latest(Sessions));

    private static JsonElement[] LogLines(string path, string kind) => !File.Exists(path)
        ? []
        : File.ReadLines(path).Select(line => JsonDocument.Parse(line).RootElement.Clone())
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

    [Fact]
    public async Task InAWorktree_TheResumeCommandNamesIt()
    {
        var herdr = new FakeHerdr();
        using var input = new GatedInput();
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync(new Handler(), terminal, herdr, worktree: "feature-x"))
        {
            var running = Task.Run(() => repl.RunAsync());
            input.Give("hello");
            await Until(() => herdr.Reports.LastOrDefault() is { } last && FakeHerdr.Value(last, "--agent-session-id") is not null &&
                              FakeHerdr.Value(last, "--state") == "idle");
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Equal(["codeninja", "-w", "feature-x", "--resume", RootId()], Resume(herdr.Reports[^1]));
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
                             ResolveExecutable = name => name == "codeninja" ? "/usr/local/bin/codeninja" : null,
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

    [Fact]
    public async Task AOneShotRun_ReportsNothing()
    {
        var herdr = new FakeHerdr();
        await using (var repl = await CreateAsync(new Handler(), new OneShotTerminal(_stdout, _stderr), herdr))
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
        await using (var repl = await CreateAsync(new Handler(), terminal, herdr, Settings(herdr: false)))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Empty(herdr.Commands);
        Assert.Empty(LogLines(Path.Combine(Sessions, RootId() + ".log.jsonl"), "startup-note"));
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
