using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tests.Search;
using static CodeNinja.Tests.Cli.HerdrReporterTests;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// Question panes through the interactive REPL on <see cref="TestRepl"/> inside a fake tmux, with a scripted provider per
/// session whose fork requests (<c>tool_choice</c> <c>none</c>) want the user: the pane opens with <c>split-window -d</c>
/// running <c>tmux-chat</c>, titled, with the question in its feed; a line appended to its inbox answers (an option number,
/// typed text, a number that is no option), blank lines only restart its timer, and no line within the shortened timeout
/// leaves the default or "decide yourself"; the pane is killed and its files deleted as it settles. The budget per window,
/// a failed split, Ctrl+C, two panes at once, a question with no record, stderr, Herdr and the REPL without tmux panes.
/// The conversation in the pane and the question decision points are in <c>ReplQuestionConversationTests.cs</c>.
/// </summary>
public sealed partial class ReplQuestionPaneTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private const string Question = "Which port should the dev server use?";
    private const string AskUser = "ASK USER: " + Question + "\n1. 8080\n2. 9090\nDEFAULT: 2";
    private const string AskUserNoDefault = "ASK USER: " + Question + "\n1. 8080\n2. 9090\nDEFAULT: none";
    private readonly string _root = Directory.CreateTempSubdirectory("cn-question-pane-").FullName;
    private readonly LockedWriter _stdout = new();
    private readonly LockedWriter _stderr = new();

    private string Project => Path.Combine(_root, "project");
    private string Home => Path.Combine(_root, "home");
    private string Sessions => Path.Combine(_root, "sessions");

    public ReplQuestionPaneTests()
    {
        Directory.CreateDirectory(Project);
        Directory.CreateDirectory(Home);
        Directory.CreateDirectory(Path.Combine(_root, "config"));
    }

    public void Dispose() => Directory.Delete(_root, true);

    /// <summary>The test's settings; <paramref name="jev"/> turns Jev on, for a test that passes a fake decision engine.</summary>
    private static Settings Settings(int? maxPerWindow = null, int? timeoutMinutes = null, bool tmux = true, bool jev = false) => new(
        DefaultProfile: "parent", Profiles: [
            new("parent", Model: "parent-model", Endpoint: "https://example.com/v1", ApiKey: "key", PromptVariant: "glm")
        ],
        // Hermetic: the default router is Jev; an empty key keeps it offline even when TYPESAFE_API_KEY is set, and a test
        // that turns Jev on answers it with a fake engine.
        Jev: new JevSettings(ApiKey: "", Enabled: jev ? true : null),
        Tmux: tmux ? new TmuxSettings(true) : null,
        Agents: new AgentsSettings(Questions: new QuestionSettings(timeoutMinutes, maxPerWindow)));

    /// <summary>Inside tmux, in pane <c>%0</c>.</summary>
    private static string? InsideTmux(string name) => name switch
    {
        "TMUX" => "/tmp/tmux-1000/default,4242,0",
        "TMUX_PANE" => "%0",
        _ => null
    };

    private static string? InsideHerdr(string name) => name switch
    {
        "HERDR_ENV" => "1",
        "HERDR_PANE_ID" => "w1:p7",
        "HERDR_BIN_PATH" => "/opt/homebrew/bin/herdr",
        "HERDR_SOCKET_PATH" => "/tmp/herdr.sock",
        _ => null
    };

    private async Task<Repl> CreateAsync(Handler[] handlers, FakeTmux? tmux, ITerminal terminal, Settings? settings = null,
        TimeSpan? minute = null, FakeHerdr? herdr = null, RecordingDecisionEngine? engine = null)
    {
        settings ??= Settings();
        var queue = new Queue<Handler>(handlers);
        return await TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("parent"), terminal,
            new ReplOptions
            {
                SessionClientFactory = (profile, ids) =>
                {
                    lock (queue) return new ChatCompletionsClient(new HttpClient(queue.Dequeue()), profile, sessionCallIds: ids, disposeHttpClient: true);
                },
                SessionFolder = Sessions, ProfileName = "parent", InitialMode = AgentMode.Ask,
                UserHomeOverride = Home, XdgConfigHomeOverride = Path.Combine(_root, "config"),
                ResolveExecutable = name => name == "tmux" && tmux is not null ? "/usr/bin/tmux" : null,
                TmuxRunner = tmux,
                TmuxEnvironment = tmux is null ? _ => null : InsideTmux,
                QuestionMinute = minute,
                HerdrEnvironment = herdr is null ? null : InsideHerdr,
                HerdrRunner = herdr,
                DecisionEngine = engine
            });
    }

    /// <summary>
    /// A provider: <c>respond</c> gets the request number (from 1) and the request, and returns one SSE chunk. Requests are
    /// recorded in order.
    /// </summary>
    private sealed class Handler(Func<int, JsonElement, CancellationToken, Task<string>> respond) : HttpMessageHandler
    {
        private readonly List<JsonElement> _requests = [];

        public Handler(params string[] rounds) : this(Rounds(rounds))
        {
        }

        public JsonElement[] Requests
        {
            get
            {
                lock (_requests) return _requests.ToArray();
            }
        }

        private static Func<int, JsonElement, CancellationToken, Task<string>> Rounds(string[] rounds)
        {
            var queue = new ConcurrentQueue<string>(rounds);
            return (_, _, _) => Task.FromResult(queue.TryDequeue(out var next) ? next : Text("default answer"));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement.Clone();
            int number;
            lock (_requests)
            {
                _requests.Add(body);
                number = _requests.Count;
            }

            string response = await respond(number, body, cancellationToken);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + response + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }

    /// <summary>The root's provider: a fork request gets <paramref name="forkReply"/>, every other request the next of <paramref name="rounds"/>.</summary>
    private static Handler Root(string forkReply, params string[] rounds)
    {
        var queue = new ConcurrentQueue<string>(rounds);
        return new Handler((_, request, _) => Task.FromResult(IsQuestionFork(request)
            ? Text(forkReply)
            : queue.TryDequeue(out var next) ? next : Text("default answer")));
    }

    private static bool IsFork(JsonElement request) =>
        request.TryGetProperty("tool_choice", out var choice) && choice.ValueKind == JsonValueKind.String && choice.GetString() == "none";

    /// <summary>A question's fork request; a handoff's notes request also goes without tools, but asks no question.</summary>
    private static bool IsQuestionFork(JsonElement request) =>
        IsFork(request) && LastUser(request).StartsWith("<cn-context kind=\"question\">", StringComparison.Ordinal);

    private static string LastUser(JsonElement request) => request.GetProperty("messages").EnumerateArray()
        .Where(m => m.GetProperty("role").GetString() == "user").Select(m => m.GetProperty("content").GetString() ?? "").Last();

    private static string Text(string content) => JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content } } } }, TestJson.Options);

    private static string Call(string name, object arguments, string id) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new
        {
            tool_calls = new[] { new { index = 0, id, type = "function", function = new { name, arguments = JsonSerializer.Serialize(arguments, TestJson.Options) } } }
        } } } }, TestJson.Options);

    private static string Batch(params (string Name, object Arguments, string Id)[] calls) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new
        {
            tool_calls = calls.Select((call, index) => new
            {
                index, id = call.Id, type = "function",
                function = new { name = call.Name, arguments = JsonSerializer.Serialize(call.Arguments, TestJson.Options) }
            }).ToArray()
        } } } }, TestJson.Options);

    private static string Agent(string id = "spawn") => Call("Agent", new { description = "inspect repository", prompt = "set up the dev server" }, id);

    private static string Ask(string id = "ask") => Call("RequestInput", new { question = Question }, id);

    /// <summary>The result of call <paramref name="callId"/> in the first of <paramref name="handler"/>'s requests that holds it.</summary>
    private static string ToolResult(Handler handler, string callId) => handler.Requests
        .SelectMany(r => r.GetProperty("messages").EnumerateArray())
        .First(m => m.GetProperty("role").GetString() == "tool" && m.GetProperty("tool_call_id").GetString() == callId)
        .GetProperty("content").GetString()!;

    private string ParentId => SessionFiles.IdOf(SessionFiles.Single(Sessions));

    private static JsonElement[] LogLines(string path, string kind) => !File.Exists(path)
        ? []
        : File.ReadLines(path).Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .Where(line => line.GetProperty("kind").GetString() == kind).ToArray();

    private JsonElement[] QuestionLog() => LogLines(Path.Combine(Sessions, ParentId + ".log.jsonl"), "question");

    private JsonElement[] Resolutions() => SessionFiles.Lines(SessionChat.PathFor(SessionChat.FolderFor(Project), ParentId))
        .Where(l => l.GetProperty("t").GetString() == "resolution").ToArray();

    private string[] QuestionFiles() => Directory.Exists(Sessions) ? Directory.GetFiles(Sessions, "*.question-*") : [];

    private static string? Field(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>The question pane's feed and inbox, from its <c>split-window</c> arguments.</summary>
    private static (string Feed, string Inbox) Files(string[] split)
    {
        int viewer = Array.IndexOf(split, "tmux-chat");
        return (split[viewer + 1], split[viewer + 2]);
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>Waits until the pane's feed holds the whole question, its last line written.</summary>
    private static Task FeedWritten(string feed) =>
        Until(() => File.Exists(feed) && ReadShared(feed).Contains("Type an option number", StringComparison.Ordinal));

    private static int Count(string text, string part) => text.Split(part).Length - 1;

    [Fact]
    public async Task AnOptionNumber_InTheInbox_IsTheUsersDecision_ThePaneOpenedWithoutFocusIsKilled_AndStderrNamedItOnce()
    {
        var tmux = new FakeTmux();
        var root = Root(AskUser, Agent(), Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        string[] split;
        await using (var repl = await CreateAsync([root, child], tmux, terminal))
        {
            var running = Task.Run(() => repl.RunAsync());
            split = await tmux.QuestionSplit(1).WaitAsync(Wait);
            var (feed, inbox) = Files(split);
            await FeedWritten(feed);
            Assert.Equal(
                "Question #1 from agent-1 (inspect repository)\n" + Question + "\n  1. 8080\n  2. 9090\nRecommended: 2. 9090\n" +
                "Type an option number or your own answer, then Enter. With no answer within 7 minutes, agent-1 proceeds with the recommended option.\n",
                ReadShared(feed));
            // The status line follows the feed: it is on stderr while the pane waits.
            await Until(() => _stderr.ToString().Contains("Question #1 (agent-1): answer in its pane", StringComparison.Ordinal));

            File.AppendAllText(inbox, "2\n");
            await input.Reading(2).WaitAsync(Wait);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        // The child got the user's answer and finished; main's Agent result carries the record as the user's decision.
        Assert.Equal("The user answered: 9090", ToolResult(child, "ask"));
        string spawn = ToolResult(root, "spawn");
        Assert.StartsWith("child final\n<cn-context kind=\"chat\">", spawn);
        var record = JsonDocument.Parse(spawn.Split('\n').Single(l => l.StartsWith("{\"id\":1,", StringComparison.Ordinal))).RootElement;
        Assert.Equal(("operator", "the user's decision", "9090"),
            (Field(record.GetProperty("resolution"), "source"), Field(record.GetProperty("resolution"), "label"), Field(record.GetProperty("resolution"), "answer")));
        var resolution = Assert.Single(Resolutions());
        Assert.Equal(("operator", "9090"), (Field(resolution, "source"), Field(resolution, "text")));

        // Split without focus, from the child's pane (%2, beside the chat pane %1), running the chat pane's viewer.
        string pid = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(["split-window", "-d", "-v", "-t", "%2", "-P", "-F", "#{pane_id} #{pane_width}", "--"], split[..9]);
        Assert.Equal(["tmux-chat", Path.Combine(Sessions, ParentId + ".question-1.pane"), Path.Combine(Sessions, ParentId + ".question-1.inbox"), pid], split[^4..]);
        Assert.Equal(["select-pane", "-t", "%3", "-T", "Question ##1: agent-1"], tmux.Named("select-pane").Single(c => c[2] == "%3"));
        Assert.All(tmux.Named("select-pane"), c => Assert.Contains("-T", c));
        Assert.Contains(["kill-pane", "-t", "%3"], tmux.Named("kill-pane"));
        Assert.Contains("Question #1 from agent-1", tmux.Snapshots["%3"]);
        Assert.Empty(QuestionFiles());
        Assert.Equal(1, Count(_stderr.ToString(), "Question #1 (agent-1): answer in its pane"));
        Assert.Equal(1, Count(_stderr.ToString(), "answer in its pane"));
        Assert.DoesNotContain(tmux.Commands, c => c[0] is "send-keys" or "capture-pane" or "set-option");

        var logged = Assert.Single(QuestionLog());
        Assert.Equal(1, logged.GetProperty("questionId").GetInt64());
        Assert.Equal(("askUser", "operator"), (Field(logged, "verdict"), Field(logged, "source")));
        Assert.Equal(JsonValueKind.Null, logged.GetProperty("detail").ValueKind);
    }

    [Theory]
    [InlineData("  use 7000 ", "use 7000")]
    [InlineData("7", "7")]
    [InlineData("1", "8080")]
    public async Task ATypedLine_IsTheAnswer_TrimmedOrTheOptionItNumbers(string line, string answer)
    {
        var tmux = new FakeTmux();
        var root = Root(AskUser, Agent(), Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([root, child], tmux, terminal))
        {
            var running = Task.Run(() => repl.RunAsync());
            var (feed, inbox) = Files(await tmux.QuestionSplit(1).WaitAsync(Wait));
            await FeedWritten(feed);
            File.AppendAllText(inbox, line + "\n");
            await input.Reading(2).WaitAsync(Wait);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Equal("The user answered: " + answer, ToolResult(child, "ask"));
        Assert.Equal(("operator", answer), (Field(Assert.Single(Resolutions()), "source"), Field(Resolutions()[0], "text")));
    }

    [Fact]
    public async Task BlankLines_OnlyRestartTheTimer_SoThePaneOutlivesItsTimeout_UntilTheAnswer()
    {
        var tmux = new FakeTmux();
        var root = Root(AskUser, Agent(), Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        var minute = TimeSpan.FromSeconds(2.5);
        var stopwatch = new Stopwatch();
        await using (var repl = await CreateAsync([root, child], tmux, terminal, Settings(timeoutMinutes: 1), minute))
        {
            var running = Task.Run(() => repl.RunAsync());
            var (_, inbox) = Files(await tmux.QuestionSplit(1).WaitAsync(Wait));
            stopwatch.Start();
            while (stopwatch.Elapsed < minute * 2)
            {
                File.AppendAllText(inbox, "\n");
                await Task.Delay(100);
            }

            File.AppendAllText(inbox, "1\n");
            await input.Reading(2).WaitAsync(Wait);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Equal("The user answered: 8080", ToolResult(child, "ask"));
    }

    [Theory]
    [InlineData(AskUser, "No answer within 7 minutes; proceed with the default: 9090", "default", "9090")]
    [InlineData(AskUserNoDefault, "No answer within 7 minutes; decide yourself and state the assumption in your final answer.", "none", null)]
    public async Task NoAnswerWithinTheTimeout_LeavesTheDefault_OrDecideYourself_AndClosesThePane(string forkReply, string expected, string source, string? answer)
    {
        var tmux = new FakeTmux();
        var root = Root(forkReply, Agent(), Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        var terminal = new ConsoleTerminal(new StringReader("delegate it\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([root, child], tmux, terminal, minute: TimeSpan.FromMilliseconds(40)))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        Assert.Equal(expected, ToolResult(child, "ask"));
        var resolution = Assert.Single(Resolutions());
        Assert.Equal((source, answer), (Field(resolution, "source"), Field(resolution, "text")));
        var logged = Assert.Single(QuestionLog());
        Assert.Equal(("askUser", source, "no answer within 7 minutes"), (Field(logged, "verdict"), Field(logged, "source"), Field(logged, "detail")));
        Assert.Single(tmux.QuestionSplits);
        Assert.Contains(tmux.Named("kill-pane"), c => tmux.Snapshots.TryGetValue(c[2], out var feed) && feed.StartsWith("Question #1", StringComparison.Ordinal));
        Assert.Empty(QuestionFiles());
        Assert.Contains("answer in its pane", _stderr.ToString());
    }

    [Fact]
    public async Task OverTheWindowsBudget_TheQuestionGetsNoPane_AndTheNextPromptLineOpensOneAgain()
    {
        var tmux = new FakeTmux();
        var root = Root(AskUser, Agent(), Text("first done"), Agent("spawn-2"), Text("second done"));
        var first = new Handler(Ask("ask-1"), Ask("ask-2"), Text("child final"));
        var second = new Handler(Ask("ask-3"), Text("child 2 final"));
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([root, first, second], tmux, terminal, Settings(maxPerWindow: 1)))
        {
            var running = Task.Run(() => repl.RunAsync());
            var (feed, inbox) = Files(await tmux.QuestionSplit(1).WaitAsync(Wait));
            await FeedWritten(feed);
            File.AppendAllText(inbox, "1\n");
            await input.Reading(2).WaitAsync(Wait);
            Assert.Single(tmux.QuestionSplits);

            input.Give("delegate again");
            (feed, inbox) = Files(await tmux.QuestionSplit(2).WaitAsync(Wait));
            await FeedWritten(feed);
            File.AppendAllText(inbox, "2\n");
            await input.Reading(3).WaitAsync(Wait);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Equal("The user answered: 8080", ToolResult(first, "ask-1"));
        Assert.StartsWith("The user cannot be asked; proceed with the default: 9090", ToolResult(first, "ask-2"));
        Assert.Equal("The user answered: 9090", ToolResult(second, "ask-3"));
        var logged = QuestionLog();
        Assert.Equal(["operator", "default", "operator"], logged.Select(l => Field(l, "source")));
        Assert.Equal("agents.questions.maxPerWindow (1) used up in this window", Field(logged[1], "detail"));
    }

    [Fact]
    public async Task ZeroQuestionsPerWindow_OpensNoPane_AndTheDefaultStands()
    {
        var tmux = new FakeTmux();
        var root = Root(AskUser, Agent(), Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        var terminal = new ConsoleTerminal(new StringReader("delegate it\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([root, child], tmux, terminal, Settings(maxPerWindow: 0)))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        Assert.Equal("The user cannot be asked; proceed with the default: 9090", ToolResult(child, "ask"));
        Assert.Empty(tmux.QuestionSplits);
        var logged = Assert.Single(QuestionLog());
        Assert.Equal(("askUser", "default", "agents.questions.maxPerWindow (0) used up in this window"),
            (Field(logged, "verdict"), Field(logged, "source"), Field(logged, "detail")));
        Assert.DoesNotContain(LogLines(Path.Combine(Sessions, ParentId + ".log.jsonl"), "startup-note"),
            l => Field(l, "message")!.Contains("sub-agent question", StringComparison.Ordinal));
        Assert.DoesNotContain("answer in its pane", _stderr.ToString());
    }

    [Fact]
    public async Task AFailedSplit_LeavesTheDefault_LogsATmuxRecord_TakesTheSlotAnyway_AndChangesNeitherStderrNorHerdr()
    {
        var tmux = new FakeTmux { Answer = args => args[0] == "split-window" && args.Any(a => a.Contains(".question-", StringComparison.Ordinal)) ? TmuxResult.Failure("no space for new pane") : null };
        var herdr = new FakeHerdr();
        var root = Root(AskUser, Agent(), Text("root answer"));
        var child = new Handler(Ask("ask-1"), Ask("ask-2"), Text("child final"));
        var terminal = new ConsoleTerminal(new StringReader("delegate it\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([root, child], tmux, terminal, Settings(maxPerWindow: 1), herdr: herdr))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        Assert.Equal("The user cannot be asked; proceed with the default: 9090", ToolResult(child, "ask-1"));
        Assert.StartsWith("The user cannot be asked; proceed with the default: 9090", ToolResult(child, "ask-2"));
        var logged = QuestionLog();
        Assert.Equal(["the question pane did not open", "agents.questions.maxPerWindow (1) used up in this window"], logged.Select(l => Field(l, "detail")));
        var failure = Assert.Single(LogLines(Path.Combine(Sessions, ParentId + ".1.log.jsonl"), "tmux"));
        Assert.Equal(("split-window", "no space for new pane"), (Field(failure, "command"), Field(failure, "error")));
        Assert.Empty(QuestionFiles());
        Assert.DoesNotContain("answer in its pane", _stderr.ToString());
        Assert.DoesNotContain(herdr.Reports, r => FakeHerdr.Value(r, "--state") == "blocked");
    }

    [Fact]
    public async Task CtrlC_WithThePaneOpen_CancelsTheCall_KillsThePane_AndRecordsTheQuestionAsCanceled()
    {
        var tmux = new FakeTmux();
        var herdr = new FakeHerdr();
        var root = Root(AskUser, Agent(), Text("after cancel"));
        var child = new Handler(Ask(), Text("MUST NOT RUN"));
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([root, child], tmux, terminal, herdr: herdr))
        {
            var running = Task.Run(() => repl.RunAsync());
            var (feed, _) = Files(await tmux.QuestionSplit(1).WaitAsync(Wait));
            await FeedWritten(feed);
            await Until(() => LastState(herdr) == "blocked");
            terminal.HandleCancelKey();
            await input.Reading(2).WaitAsync(Wait);
            await Until(() => LastState(herdr) == "idle");
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Single(child.Requests);
        var results = SessionFiles.Transcript(Path.Combine(Sessions, ParentId + ".1.jsonl"))
            .SelectMany(m => m.Contents).OfType<Microsoft.Extensions.AI.FunctionResultContent>().ToArray();
        Assert.Equal("error: canceled", Assert.Single(results).Result?.ToString());
        var resolution = Assert.Single(Resolutions());
        Assert.Equal("canceled", Field(resolution, "source"));
        Assert.Equal(("askUser", "canceled"), (Field(QuestionLog().Single(), "verdict"), Field(QuestionLog().Single(), "source")));
        Assert.Contains(["kill-pane", "-t", "%3"], tmux.Named("kill-pane"));
        Assert.Empty(QuestionFiles());
    }

    [Fact]
    public async Task TwoChildren_HaveTheirPanesOpenAtOnce_EachSettledFromItsOwnInbox_WhileForkRequestsRunOneAtATime_AndHerdrShowsTheLatestOpen()
    {
        var tmux = new FakeTmux();
        var herdr = new FakeHerdr();
        int inFlight = 0, most = 0;
        var rounds = new ConcurrentQueue<string>([
            Batch(("Agent", new { description = "task a", prompt = "do task a" }, "spawn-a"), ("Agent", new { description = "task b", prompt = "do task b" }, "spawn-b")),
            Text("root answer")
        ]);
        static string Port(string task) => "Which port for task " + task + "?";
        var root = new Handler(async (_, request, token) =>
        {
            if (!IsFork(request))
                return rounds.TryDequeue(out var next) ? next : Text("default answer");
            InterlockedMax(ref most, Interlocked.Increment(ref inFlight));
            try
            {
                await Task.Delay(20, token);
                // Each child's question for the user is its own, so Herdr's message tells them apart.
                string task = LastUser(request).Contains("do task a", StringComparison.Ordinal) ? "a" : "b";
                return Text("ASK USER: " + Port(task) + "\n1. 8080\n2. 9090\nDEFAULT: 2");
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        });

        // Both children ask once both have started, so the two calls overlap.
        var started = new CountdownEvent(2);
        async Task<string> Child(int number, JsonElement request, CancellationToken token)
        {
            if (number > 1) return Text("done");
            started.Signal();
            await Task.Run(() => started.Wait(Wait, token), token);
            return Ask();
        }

        var a = new Handler(Child);
        var b = new Handler(Child);
        using var input = new GatedInput("delegate both");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([root, a, b], tmux, terminal, herdr: herdr))
        {
            var running = Task.Run(() => repl.RunAsync());
            var earlier = Files(await tmux.QuestionSplit(1).WaitAsync(Wait));
            var later = Files(await tmux.QuestionSplit(2).WaitAsync(Wait));
            await FeedWritten(earlier.Feed);
            await FeedWritten(later.Feed);
            string TaskOf(string feed) => ReadShared(feed).Split('\n')[0].EndsWith("(task a)", StringComparison.Ordinal) ? "a" : "b";
            string earlierTask = TaskOf(earlier.Feed), laterTask = TaskOf(later.Feed);
            Assert.NotEqual(earlierTask, laterTask);

            // Both are open at once: no pane has been killed yet, and Herdr shows the question of the one opened last.
            Assert.Empty(tmux.Named("kill-pane"));
            await Until(() => LastState(herdr) == "blocked" && LastMessage(herdr) == Port(laterTask));

            // Once the later one is answered, the one still open is shown.
            File.AppendAllText(later.Inbox, "for " + laterTask + "\n");
            await Until(() => LastState(herdr) == "blocked" && LastMessage(herdr) == Port(earlierTask));

            // Once both are, Herdr gets the REPL's own state back.
            File.AppendAllText(earlier.Inbox, "for " + earlierTask + "\n");
            await Until(() => LastState(herdr) is "working" or "idle");
            Assert.Null(LastMessage(herdr));

            await input.Reading(2).WaitAsync(Wait);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Equal(1, most);
        foreach (var handler in new[] { a, b })
        {
            string task = handler.Requests[0].GetRawText().Contains("do task a", StringComparison.Ordinal) ? "a" : "b";
            // The other child's record may come with the answer, at that boundary.
            Assert.StartsWith("The user answered: for " + task, ToolResult(handler, "ask"));
        }

        Assert.Equal(2, tmux.QuestionSplits.Length);
        Assert.All(tmux.QuestionSplits, split => Assert.Equal(["split-window", "-d"], split[..2]));
        Assert.All(tmux.Named("select-pane"), c => Assert.Contains("-T", c));
        Assert.Equal(["operator", "operator"], QuestionLog().Select(l => Field(l, "source")));
        Assert.Empty(QuestionFiles());
    }

    [Fact]
    public async Task WithoutARecord_ThePaneAndTheStderrLineNameOnlyTheAgent()
    {
        // A file where the chat folder should be: no record can be stored.
        Directory.CreateDirectory(Path.Combine(Project, ".codeninja"));
        File.WriteAllText(SessionChat.FolderFor(Project), "not a folder");
        var tmux = new FakeTmux();
        var root = Root(AskUser, Agent(), Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([root, child], tmux, terminal))
        {
            var running = Task.Run(() => repl.RunAsync());
            var split = await tmux.QuestionSplit(1).WaitAsync(Wait);
            var (feed, inbox) = Files(split);
            await FeedWritten(feed);
            Assert.StartsWith("Question from agent-1 (inspect repository)\n", ReadShared(feed));
            File.AppendAllText(inbox, "1\n");
            await input.Reading(2).WaitAsync(Wait);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Equal("The user answered: 8080", ToolResult(child, "ask"));
        Assert.Contains(tmux.Named("select-pane"), c => c[^1] == "Question: agent-1");
        Assert.Equal(1, Count(_stderr.ToString(), "Question (agent-1): answer in its pane"));
        var logged = Assert.Single(QuestionLog());
        Assert.Equal(JsonValueKind.Null, logged.GetProperty("questionId").ValueKind);
        Assert.Equal("operator", Field(logged, "source"));
    }

    [Fact]
    public async Task WhileThePaneIsOpen_HerdrShowsBlockedWithTheQuestion_AndAfterwardsTheStateTheReplReported()
    {
        var tmux = new FakeTmux();
        var herdr = new FakeHerdr();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var childFinal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var root = Root(AskUser, Agent(), Text("root answer"));
        var child = new Handler(async (number, _, token) =>
        {
            if (number == 1) return Ask();
            childFinal.TrySetResult();
            await hold.Task.WaitAsync(token);
            return Text("child final");
        });
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([root, child], tmux, terminal, herdr: herdr))
        {
            var running = Task.Run(() => repl.RunAsync());
            var (feed, inbox) = Files(await tmux.QuestionSplit(1).WaitAsync(Wait));
            await FeedWritten(feed);
            await Until(() => LastState(herdr) == "blocked");
            Assert.Equal(Question, FakeHerdr.Value(herdr.Reports[^1], "--message"));

            File.AppendAllText(inbox, "1\n");
            await childFinal.Task.WaitAsync(Wait);
            // The question has settled while the root's turn still runs: Herdr is back to working, without a message.
            await Until(() => LastState(herdr) == "working");
            Assert.Null(FakeHerdr.Value(herdr.Reports[^1], "--message"));
            hold.TrySetResult();
            await input.Reading(2).WaitAsync(Wait);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Equal("The user answered: 8080", ToolResult(child, "ask"));
    }

    [Fact]
    public async Task WithoutTmuxPanes_TheInteractiveReplAsksNobody_AndLogsOneStartupNoteForTwoQuestions()
    {
        var root = Root(AskUser, Agent(), Text("root answer"));
        var child = new Handler(Ask("ask-1"), Ask("ask-2"), Text("child final"));
        var terminal = new ConsoleTerminal(new StringReader("delegate it\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([root, child], null, terminal, Settings(tmux: false)))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        Assert.Equal("The user cannot be asked; proceed with the default: 9090", ToolResult(child, "ask-1"));
        Assert.StartsWith("The user cannot be asked; proceed with the default: 9090", ToolResult(child, "ask-2"));
        Assert.All(QuestionLog(), l => Assert.Equal("the user cannot be asked: tmux panes are off", Field(l, "detail")));
        Assert.Equal(2, QuestionLog().Length);
        var note = Assert.Single(LogLines(Path.Combine(Sessions, ParentId + ".log.jsonl"), "startup-note"),
            l => Field(l, "message")!.Contains("sub-agent question", StringComparison.Ordinal));
        Assert.Equal("a sub-agent question needs the user, but tmux panes are off, so the fork's recommended default stands, or the sub-agent decides itself",
            Field(note, "message"));
        Assert.DoesNotContain("answer in its pane", _stderr.ToString());
    }

    [Fact]
    public async Task AOneShotRunWithTmuxPanes_AsksNobody_AndTheDefaultStands()
    {
        var tmux = new FakeTmux();
        var root = Root(AskUser, Agent(), Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        await using (var repl = await CreateAsync([root, child], tmux, new OneShotTerminal(_stdout, _stderr)))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go").WaitAsync(Wait));
        }

        // Panes are on (the child got one), but no question pane opened.
        Assert.Single(tmux.Named("split-window"));
        Assert.DoesNotContain(tmux.Commands, c => c.Any(a => a.Contains(".question-", StringComparison.Ordinal)));
        Assert.Equal("The user cannot be asked; proceed with the default: 9090", ToolResult(child, "ask"));
        var logged = Assert.Single(QuestionLog());
        Assert.Equal(("askUser", "default", "the user cannot be asked: this is a one-shot run"),
            (Field(logged, "verdict"), Field(logged, "source"), Field(logged, "detail")));
        Assert.DoesNotContain("answer in its pane", _stderr.ToString());
    }

    [Fact]
    public async Task CtrlC_WhileThePaneIsStillOpening_CancelsTheCall_LeavesNoFile_AndNeverBlocksHerdr()
    {
        var tmux = new FakeTmux { HoldQuestionSplit = true };
        var herdr = new FakeHerdr();
        var root = Root(AskUser, Agent(), Text("after cancel"));
        var child = new Handler(Ask(), Text("MUST NOT RUN"));
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([root, child], tmux, terminal, herdr: herdr))
        {
            var running = Task.Run(() => repl.RunAsync());
            await tmux.QuestionSplitHeld.WaitAsync(Wait);
            terminal.HandleCancelKey();
            await input.Reading(2).WaitAsync(Wait);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Single(child.Requests);
        var results = SessionFiles.Transcript(Path.Combine(Sessions, ParentId + ".1.jsonl"))
            .SelectMany(m => m.Contents).OfType<Microsoft.Extensions.AI.FunctionResultContent>().ToArray();
        Assert.Equal("error: canceled", Assert.Single(results).Result?.ToString());
        Assert.Equal("canceled", Field(Assert.Single(Resolutions()), "source"));
        var logged = Assert.Single(QuestionLog());
        Assert.Equal(("askUser", "canceled"), (Field(logged, "verdict"), Field(logged, "source")));
        Assert.Equal(JsonValueKind.Null, logged.GetProperty("detail").ValueKind);
        Assert.Empty(QuestionFiles());
        Assert.DoesNotContain(herdr.Reports, r => FakeHerdr.Value(r, "--state") == "blocked");
        Assert.DoesNotContain("answer in its pane", _stderr.ToString());
    }

    [Fact]
    public async Task TheLongestTimeout_IsArmedCapped_TheFeedNamesItsMinutes_AndAnAnswerStillSettlesIt()
    {
        var tmux = new FakeTmux();
        var root = Root(AskUser, Agent(), Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([root, child], tmux, terminal, Settings(timeoutMinutes: int.MaxValue)))
        {
            var running = Task.Run(() => repl.RunAsync());
            var (feed, inbox) = Files(await tmux.QuestionSplit(1).WaitAsync(Wait));
            await FeedWritten(feed);
            Assert.EndsWith("With no answer within 2147483647 minutes, agent-1 proceeds with the recommended option.",
                ReadShared(feed).TrimEnd('\n').Split('\n')[^1]);
            File.AppendAllText(inbox, "1\n");
            await input.Reading(2).WaitAsync(Wait);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Equal("The user answered: 8080", ToolResult(child, "ask"));
    }

    [Fact]
    public async Task AFailedKillPane_AsThePaneCloses_LogsOneTmuxRecordInTheChildsLog_AndStillDeletesItsFiles()
    {
        var tmux = new FakeTmux { FailQuestionKill = "can't find pane" };
        var root = Root(AskUser, Agent(), Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([root, child], tmux, terminal))
        {
            var running = Task.Run(() => repl.RunAsync());
            var (feed, inbox) = Files(await tmux.QuestionSplit(1).WaitAsync(Wait));
            await FeedWritten(feed);
            File.AppendAllText(inbox, "1\n");
            await input.Reading(2).WaitAsync(Wait);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Equal("The user answered: 8080", ToolResult(child, "ask"));
        Assert.Contains(["kill-pane", "-t", tmux.QuestionPaneId(1)], tmux.Named("kill-pane"));
        var failure = Assert.Single(LogLines(Path.Combine(Sessions, ParentId + ".1.log.jsonl"), "tmux"));
        Assert.Equal(("kill-pane", "can't find pane"), (Field(failure, "command"), Field(failure, "error")));
        Assert.Empty(QuestionFiles());
    }

    [Fact]
    public async Task AnOfferRead_WhileAWokenChildsQuestionPaneIsOpen_KeepsHerdrBlockedWithTheQuestion()
    {
        var tmux = new FakeTmux();
        var herdr = new FakeHerdr();
        // The turn's spawn and answer, then the handoff's notes.
        var root = Root(AskUser, Agent(), Text("done"), Text("### Decisions\nnone"));
        var child = new Handler(Text("ready"), Ask(), Text("woke done"));
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([root, child], tmux, terminal, herdr: herdr))
        {
            var running = Task.Run(() => repl.RunAsync());
            await input.Reading(2).WaitAsync(Wait);
            input.Give("/handoff");
            await input.Reading(3).WaitAsync(Wait);
            await Until(() => LastState(herdr) == "blocked" && LastMessage(herdr) == "Start a fresh session from it?");

            // While the offer waits, an operator post wakes the idle child, whose question opens a pane.
            File.AppendAllText(tmux.ChatInbox(), "@agent-1 check the port\n");
            var (feed, inbox) = Files(await tmux.QuestionSplit(1).WaitAsync(Wait));
            await FeedWritten(feed);
            await Until(() => LastState(herdr) == "blocked" && LastMessage(herdr) == Question);

            // Declining reports the REPL's working state, which the open question keeps blocked.
            int before = herdr.Reports.Length;
            input.Give("n");
            await Until(() => herdr.Reports.Length > before);
            Assert.Equal(("blocked", Question), (LastState(herdr), LastMessage(herdr)));

            File.AppendAllText(inbox, "1\n");
            await input.Reading(4).WaitAsync(Wait);
            await Until(() => LastState(herdr) == "idle");
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Equal("The user answered: 8080", ToolResult(child, "ask"));
    }

    [Fact]
    public async Task ASessionSwitch_WithAWokenChildsQuestionPaneOpen_CancelsTheCall_AndClosesThePane()
    {
        var tmux = new FakeTmux();
        // The turn's spawn and answer, then the handoff's notes.
        var root = Root(AskUser, Agent(), Text("done"), Text("### Decisions\nnone"));
        var child = new Handler(Text("ready"), Ask(), Text("MUST NOT RUN"));
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        string firstId;
        await using (var repl = await CreateAsync([root, child, new Handler()], tmux, terminal))
        {
            var running = Task.Run(() => repl.RunAsync());
            await input.Reading(2).WaitAsync(Wait);
            input.Give("/handoff");
            await input.Reading(3).WaitAsync(Wait);
            firstId = ParentId;

            // While the offer waits, an operator post wakes the idle child, whose question opens a pane; accepting the
            // offer switches sessions, which cancels the child's wake run.
            File.AppendAllText(tmux.ChatInbox(), "@agent-1 check the port\n");
            await FeedWritten(Files(await tmux.QuestionSplit(1).WaitAsync(Wait)).Feed);
            input.Give("y");
            await input.Reading(4).WaitAsync(Wait);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Equal(2, child.Requests.Length);
        var results = SessionFiles.Transcript(Path.Combine(Sessions, firstId + ".1.jsonl"))
            .SelectMany(m => m.Contents).OfType<Microsoft.Extensions.AI.FunctionResultContent>().ToArray();
        Assert.Equal("error: canceled", Assert.Single(results, r => r.CallId == "ask").Result?.ToString());
        var resolutions = SessionFiles.Lines(SessionChat.PathFor(SessionChat.FolderFor(Project), firstId))
            .Where(l => l.GetProperty("t").GetString() == "resolution").ToArray();
        Assert.Equal("canceled", Field(Assert.Single(resolutions), "source"));
        var logged = Assert.Single(LogLines(Path.Combine(Sessions, firstId + ".log.jsonl"), "question"));
        Assert.Equal(("askUser", "canceled"), (Field(logged, "verdict"), Field(logged, "source")));
        Assert.Contains(["kill-pane", "-t", tmux.QuestionPaneId(1)], tmux.Named("kill-pane"));
        Assert.Empty(QuestionFiles());
    }

    private static string? LastState(FakeHerdr herdr) => herdr.Reports.LastOrDefault() is { } last ? FakeHerdr.Value(last, "--state") : null;

    private static string? LastMessage(FakeHerdr herdr) => herdr.Reports.LastOrDefault() is { } last ? FakeHerdr.Value(last, "--message") : null;

    private static async Task Until(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(Wait);
        while (!condition()) await Task.Delay(20, deadline.Token);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    /// <summary>
    /// A tmux that records every command: <c>split-window</c> opens <c>%1</c>, <c>%2</c>, … 100 columns wide,
    /// <c>list-panes</c> lists each of them as 100 by 60 cells, <c>kill-pane</c> snapshots the pane's feed file first,
    /// and <see cref="Answer"/> can replace any answer. <see cref="QuestionSplit"/> completes with a question pane's
    /// <c>split-window</c> arguments once it opened.
    /// </summary>
    private sealed class FakeTmux : ITmuxRunner
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<string, string> _feeds = new(StringComparer.Ordinal);
        private readonly TaskCompletionSource<string[]>[] _questions = Enumerable.Range(0, 8)
            .Select(_ => new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        private readonly List<string[]> _questionSplits = [];
        private readonly List<string> _questionPaneIds = [];
        private readonly TaskCompletionSource _questionSplitHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _opened;

        public List<string[]> Commands { get; } = [];
        public Dictionary<string, string> Snapshots { get; } = new(StringComparer.Ordinal);
        public Func<string[], TmuxResult?>? Answer { get; init; }

        /// <summary>Holds a question pane's <c>split-window</c> until its token is canceled.</summary>
        public bool HoldQuestionSplit { get; init; }

        /// <summary>Fails a question pane's <c>kill-pane</c> with this error.</summary>
        public string? FailQuestionKill { get; init; }

        /// <summary>Completes once a held question <c>split-window</c> has started.</summary>
        public Task QuestionSplitHeld => _questionSplitHeld.Task;

        public string[][] QuestionSplits
        {
            get { lock (_lock) return [.. _questionSplits]; }
        }

        public Task<string[]> QuestionSplit(int n) => _questions[n - 1].Task;

        /// <summary>The tmux id of the question pane opened <paramref name="n"/>th (from 1).</summary>
        public string QuestionPaneId(int n)
        {
            lock (_lock) return _questionPaneIds[n - 1];
        }

        public Task<TmuxResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            var args = arguments.ToArray();
            if (HoldQuestionSplit && args[0] == "split-window" && args.Any(a => a.Contains(".question-", StringComparison.Ordinal)))
            {
                lock (_lock) Commands.Add(args);
                _questionSplitHeld.TrySetResult();
                return HoldAsync(cancellationToken);
            }

            lock (_lock)
            {
                Commands.Add(args);
                if (args[0] == "kill-pane" && _feeds.TryGetValue(args[2], out var feed))
                    Snapshots[args[2]] = ReadShared(feed);
                if (args[0] == "kill-pane" && FailQuestionKill is { } error && _questionPaneIds.Contains(args[2]))
                    return Task.FromResult(TmuxResult.Failure(error));
                if (Answer?.Invoke(args) is { } answer)
                    return Task.FromResult(answer);
                if (args[0] == "list-panes")
                    return Task.FromResult(TmuxResult.Success(string.Concat(_feeds.Keys.Select(id => id + " 100 60\n"))));
                if (args[0] != "split-window")
                    return Task.FromResult(TmuxResult.Success());
                string id = "%" + ++_opened;
                int viewer = Array.FindIndex(args, a => a is "tmux-pane" or "tmux-chat" or "tmux-status");
                if (viewer >= 0)
                    _feeds[id] = args[viewer + 1];
                if (viewer >= 0 && args[viewer + 1].Contains(".question-", StringComparison.Ordinal))
                {
                    _questionSplits.Add(args);
                    _questionPaneIds.Add(id);
                    _questions[_questionSplits.Count - 1].TrySetResult(args);
                }

                return Task.FromResult(TmuxResult.Success(id + " 100\n"));
            }
        }

        private static async Task<TmuxResult> HoldAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return TmuxResult.Success();
        }

        /// <summary>The chat pane's inbox, from its <c>split-window</c> arguments.</summary>
        public string ChatInbox()
        {
            lock (_lock)
            {
                var split = Commands.First(c => c[0] == "split-window" && c.Any(a => a.EndsWith(".chat.pane", StringComparison.Ordinal)));
                return split[Array.IndexOf(split, "tmux-chat") + 2];
            }
        }

        public string[][] Named(string subcommand)
        {
            lock (_lock) return Commands.Where(c => c[0] == subcommand).ToArray();
        }
    }

    /// <summary>A writer whose text can be read while other threads write it.</summary>
    private sealed class LockedWriter : StringWriter
    {
        private readonly Lock _lock = new();

        public override void Write(char value)
        {
            lock (_lock) base.Write(value);
        }

        public override void Write(string? value)
        {
            lock (_lock) base.Write(value);
        }

        public override void Write(char[] buffer, int index, int count)
        {
            lock (_lock) base.Write(buffer, index, count);
        }

        public override string ToString()
        {
            lock (_lock) return base.ToString();
        }
    }

    /// <summary>
    /// Input that gives its first line at once (unless it is null) and each later one only once <see cref="Give"/>
    /// supplies it (null for the end of input). <see cref="Reading"/> of n completes when read n (counting from 1) begins,
    /// which is once the line before it has been handled.
    /// </summary>
    private sealed class GatedInput(string? first) : TextReader
    {
        private readonly ConcurrentQueue<string?> _lines = new();
        private readonly SemaphoreSlim _given = new(0);
        private readonly TaskCompletionSource[] _reads = Enumerable.Range(0, 8)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        private int _count;

        public Task Reading(int read) => _reads[read - 1].Task;

        public void Give(string? line)
        {
            _lines.Enqueue(line);
            _given.Release();
        }

        public override string? ReadLine()
        {
            int read = ++_count;
            _reads[read - 1].TrySetResult();
            if (read == 1 && first is not null) return first;
            if (!_given.Wait(TimeSpan.FromSeconds(15))) return null;
            _lines.TryDequeue(out var line);
            return line;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _given.Dispose();
            base.Dispose(disposing);
        }
    }
}
