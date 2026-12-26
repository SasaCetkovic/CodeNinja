using System.Diagnostics;
using System.Collections.Concurrent;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tests.Agents;
using CodeNinja.Tests.Search;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The question pane's conversation and the question decision points through the interactive REPL, on the same harness
/// as the other question pane tests and a fake decision engine: <c>input.escalate</c> keeping the default (no pane, no
/// budget slot) or not, unsure, failing or off, and not consulted without a default or a pane; <c>input.reply</c> telling
/// a follow-up, which gets one more fork request whose reply the pane shows, from an answer; an option number, the timeout
/// or Ctrl+C while a follow-up runs; and, with Jev off, story 4's pane unchanged but for the <c>jev</c> records.
/// </summary>
public sealed partial class ReplQuestionPaneTests
{
    private const string Reply = "9090 is the port the staging proxy expects;\n8080 is taken by the local API.";

    /// <summary>
    /// A decision engine that answers <c>needsUser</c> and <c>isAnswer</c> with the next of <paramref name="needsUser"/> and
    /// <paramref name="isAnswer"/> (0.9 once they run out: ask the user, and the line is the answer).
    /// </summary>
    private static RecordingDecisionEngine Engine(double[]? needsUser = null, double[]? isAnswer = null)
    {
        var escalate = new ConcurrentQueue<double>(needsUser ?? []);
        var reply = new ConcurrentQueue<double>(isAnswer ?? []);
        return new RecordingDecisionEngine((_, questions, _) => Task.FromResult(questions[0].Id switch
        {
            "needsUser" => PointFallbackCases.Noul("needsUser", escalate.TryDequeue(out var p) ? p : 0.9),
            "isAnswer" => PointFallbackCases.Noul("isAnswer", reply.TryDequeue(out var q) ? q : 0.9),
            _ => throw new InvalidOperationException("only the question points ask")
        }));
    }

    /// <summary>
    /// The root's provider: a question's fork request gets <paramref name="forkReply"/>, a follow-up's what
    /// <paramref name="followUp"/> returns for its line, every other request the next of <paramref name="rounds"/>.
    /// </summary>
    private static Handler Conversing(string forkReply, Func<string, CancellationToken, Task<string>> followUp, params string[] rounds)
    {
        var queue = new ConcurrentQueue<string>(rounds);
        return new Handler(async (_, request, token) =>
            IsQuestionFork(request) ? Text(forkReply)
            : IsFollowUp(request) ? Text(await followUp(FollowUpLine(request), token))
            : queue.TryDequeue(out var next) ? next : Text("default answer"));
    }

    private static bool IsFollowUp(JsonElement request) =>
        LastUser(request).StartsWith("<cn-context kind=\"question-reply\">\n", StringComparison.Ordinal);

    /// <summary>The line of a follow-up request, from its last user message's block.</summary>
    private static string FollowUpLine(JsonElement request)
    {
        string user = LastUser(request);
        int start = user.IndexOf('\n', StringComparison.Ordinal) + 1;
        return JsonDocument.Parse(user[start..user.IndexOf("\n</cn-context>\n", StringComparison.Ordinal)]).RootElement.GetProperty("line").GetString()!;
    }

    private static (string Role, string Content)[] Messages(JsonElement request) => request.GetProperty("messages").EnumerateArray()
        .Select(m => (m.GetProperty("role").GetString()!, m.GetProperty("content").ValueKind == JsonValueKind.String ? m.GetProperty("content").GetString()! : m.GetProperty("content").GetRawText()))
        .ToArray();

    private JsonElement[] ChildJev() => LogLines(Path.Combine(Sessions, ParentId + ".1.log.jsonl"), "jev");

    private static (string? Point, string? Chosen, string? Reason) Jev(JsonElement record) =>
        (Field(record, "point"), Field(record, "chosen"), Field(record, "fallbackReason"));

    private static int? FollowUps(JsonElement logged) =>
        logged.GetProperty("followUps").ValueKind == JsonValueKind.Null ? null : logged.GetProperty("followUps").GetInt32();

    private static Task FeedHolds(string feed, string text) => Until(() => File.Exists(feed) && ReadShared(feed).Contains(text, StringComparison.Ordinal));

    [Fact]
    public async Task EscalateKeepingTheDefault_OpensNoPane_TheChildGetsTheDefault_AndMainsChatBlockLabelsItDefault()
    {
        var tmux = new FakeTmux();
        var engine = Engine(needsUser: [0.1]);
        var root = Root(AskUser, Agent(), Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        var terminal = new ConsoleTerminal(new StringReader("delegate it\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([root, child], tmux, terminal, Settings(jev: true), engine: engine))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        Assert.Equal("The user was not asked; proceed with the default: 9090", ToolResult(child, "ask"));
        Assert.Empty(tmux.QuestionSplits);
        Assert.DoesNotContain("answer in its pane", _stderr.ToString());
        var record = JsonDocument.Parse(ToolResult(root, "spawn").Split('\n').Single(l => l.StartsWith("{\"id\":1,", StringComparison.Ordinal))).RootElement;
        Assert.Equal(("default", "default", "9090"),
            (Field(record.GetProperty("resolution"), "source"), Field(record.GetProperty("resolution"), "label"), Field(record.GetProperty("resolution"), "answer")));
        Assert.Equal(("default", "9090"), (Field(Assert.Single(Resolutions()), "source"), Field(Resolutions()[0], "text")));

        // The state: the Agent call's description, the child's mode, the question, its options and the default.
        var (state, questions) = Assert.Single(engine.Requests);
        Assert.Equal("needsUser", Assert.Single(questions).Id);
        Assert.Equal("""{"task":"inspect repository","mode":"ask","question":"Which port should the dev server use?","options":["8080","9090"],"recommended":"9090"}""", state);
        var jev = Assert.Single(ChildJev());
        Assert.Equal(("input.escalate", "keepDefault", null), Jev(jev));
        Assert.Equal(0.9, jev.GetProperty("confidence").GetDouble(), 10);

        var logged = Assert.Single(QuestionLog());
        Assert.Equal(["ts", "session", "kind", "questionId", "agent", "callId", "verdict", "escalate", "source", "followUps", "detail"],
            logged.EnumerateObject().Select(p => p.Name));
        Assert.Equal(("askUser", "keepDefault", "default", "input.escalate kept the default"),
            (Field(logged, "verdict"), Field(logged, "escalate"), Field(logged, "source"), Field(logged, "detail")));
        Assert.Null(FollowUps(logged));
    }

    [Fact]
    public async Task AKeptDefault_TakesNoBudgetSlot_SoTheNextQuestionInTheWindowStillGetsAPane()
    {
        var tmux = new FakeTmux();
        var engine = Engine(needsUser: [0.1, 0.9]);
        var root = Root(AskUser, Agent(), Text("root answer"));
        var child = new Handler(Ask("ask-1"), Ask("ask-2"), Text("child final"));
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([root, child], tmux, terminal, Settings(maxPerWindow: 1, jev: true), engine: engine))
        {
            var running = Task.Run(() => repl.RunAsync());
            var (feed, inbox) = Files(await tmux.QuestionSplit(1).WaitAsync(Wait));
            await FeedWritten(feed);
            File.AppendAllText(inbox, "1\n");
            await input.Reading(2).WaitAsync(Wait);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Equal("The user was not asked; proceed with the default: 9090", ToolResult(child, "ask-1"));
        Assert.StartsWith("The user answered: 8080", ToolResult(child, "ask-2"));
        Assert.Single(tmux.QuestionSplits);
        var logged = QuestionLog();
        Assert.Equal([("keepDefault", "default"), ("askUser", "operator")], logged.Select(l => (Field(l, "escalate"), Field(l, "source"))));
        Assert.Equal([null, 0], logged.Select(FollowUps));
        // An option number settles without input.reply.
        Assert.Equal([("input.escalate", "keepDefault", null), ("input.escalate", "askUser", null)], ChildJev().Select(Jev));
        Assert.Equal(2, engine.Requests.Count);
    }

    [Theory]
    [InlineData("unsure", "low-confidence")]
    [InlineData("fails", "http-error")]
    [InlineData("off", "disabled")]
    public async Task EscalateUnsureFailingOrOff_OpensThePane_AndLogsWhy(string engineCase, string reason)
    {
        var tmux = new FakeTmux();
        var engine = engineCase switch
        {
            "unsure" => Engine(needsUser: [0.4]),
            "fails" => RecordingDecisionEngine.Throwing(new CodeNinja.Exceptions.DecisionEngineException("Jev request failed with HTTP 500.", 500)),
            _ => Engine()
        };
        var root = Root(AskUser, Agent(), Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([root, child], tmux, terminal, Settings(jev: engineCase != "off"), engine: engine))
        {
            var running = Task.Run(() => repl.RunAsync());
            var (feed, inbox) = Files(await tmux.QuestionSplit(1).WaitAsync(Wait));
            await FeedWritten(feed);
            File.AppendAllText(inbox, "2\n");
            await input.Reading(2).WaitAsync(Wait);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Equal("The user answered: 9090", ToolResult(child, "ask"));
        Assert.Equal(("input.escalate", "askUser", reason), Jev(Assert.Single(ChildJev())));
        var logged = Assert.Single(QuestionLog());
        Assert.Equal(("askUser", "operator", 0), (Field(logged, "escalate"), Field(logged, "source"), FollowUps(logged)));
        Assert.Equal(engineCase == "off" ? 0 : 1, engine.Requests.Count);
    }

    [Fact]
    public async Task WithoutADefault_EscalateIsNotConsulted_AndThePaneOpens()
    {
        var tmux = new FakeTmux();
        var engine = Engine(needsUser: [0.1]);
        var root = Root(AskUserNoDefault, Agent(), Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([root, child], tmux, terminal, Settings(jev: true), engine: engine))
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
        Assert.Empty(engine.Requests);
        Assert.Empty(ChildJev());
        var logged = Assert.Single(QuestionLog());
        Assert.Equal(JsonValueKind.Null, logged.GetProperty("escalate").ValueKind);
        Assert.Equal(("operator", 0), (Field(logged, "source"), FollowUps(logged)));
    }

    [Theory]
    [InlineData("one-shot")]
    [InlineData("tmux-off")]
    [InlineData("budget-spent")]
    public async Task WithNoPanePossible_OrTheBudgetSpent_EscalateIsNotConsulted(string reason)
    {
        var tmux = reason == "tmux-off" ? null : new FakeTmux();
        var engine = Engine(needsUser: [0.1]);
        var root = Root(AskUser, Agent(), Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        var settings = Settings(maxPerWindow: reason == "budget-spent" ? 0 : null, tmux: reason != "tmux-off", jev: true);
        ITerminal terminal = reason == "one-shot"
            ? new OneShotTerminal(_stdout, _stderr)
            : new ConsoleTerminal(new StringReader("delegate it\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([root, child], tmux, terminal, settings, engine: engine))
        {
            Assert.Equal(0, await (reason == "one-shot" ? repl.RunOneShotAsync("go") : repl.RunAsync()).WaitAsync(Wait));
        }

        Assert.Equal("The user cannot be asked; proceed with the default: 9090", ToolResult(child, "ask"));
        Assert.Empty(engine.Requests);
        Assert.Empty(ChildJev());
        var logged = Assert.Single(QuestionLog());
        Assert.Equal(JsonValueKind.Null, logged.GetProperty("escalate").ValueKind);
        Assert.Equal(JsonValueKind.Null, logged.GetProperty("followUps").ValueKind);
    }

    [Fact]
    public async Task AFollowUp_GetsMainsReplyInThePane_AndTheNextLineJudgedAnAnswer_SettlesIt()
    {
        var tmux = new FakeTmux();
        var engine = Engine(needsUser: [0.9], isAnswer: [0.1, 0.9]);
        var root = Conversing(AskUser, (_, _) => Task.FromResult(Reply), Agent(), Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        string feedBeforeAnswer;
        await using (var repl = await CreateAsync([root, child], tmux, terminal, Settings(jev: true), engine: engine))
        {
            var running = Task.Run(() => repl.RunAsync());
            var (feed, inbox) = Files(await tmux.QuestionSplit(1).WaitAsync(Wait));
            await FeedWritten(feed);
            File.AppendAllText(inbox, "what is 9090 for?\n");
            await FeedHolds(feed, "8080 is taken by the local API.");
            feedBeforeAnswer = ReadShared(feed);
            // The question stays open.
            Assert.DoesNotContain(tmux.Named("kill-pane"), c => c[2] == tmux.QuestionPaneId(1));
            File.AppendAllText(inbox, "use 9090\n");
            await input.Reading(2).WaitAsync(Wait);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        // The feed, with follow-ups on: the golden of the design notes, after the question.
        Assert.Equal(
            "Question #1 from agent-1 (inspect repository)\n" + Question + "\n  1. 8080\n  2. 9090\nRecommended: 2. 9090\n" +
            "Type an option number or your own answer, or ask main about it, then Enter. With no answer within 7 minutes, agent-1 proceeds with the recommended option.\n" +
            "main: 9090 is the port the staging proxy expects;\n  8080 is taken by the local API.\n",
            feedBeforeAnswer);
        Assert.Equal("The user answered: use 9090", ToolResult(child, "ask"));
        Assert.Equal(("operator", "use 9090"), (Field(Assert.Single(Resolutions()), "source"), Field(Resolutions()[0], "text")));

        // The follow-up request: the first fork request's messages, the fork's verdict reply, then the follow-up's message,
        // with main's tools and unchanged tool choice.
        var forks = root.Requests.Where(IsFork).ToArray();
        Assert.Equal(2, forks.Length);
        var (first, followUp) = (forks[0], forks[1]);
        Assert.True(IsFollowUp(followUp));
        Assert.Equal([.. Messages(first), ("assistant", AskUser), ("user", QuestionFork.FollowUpPrompt("what is 9090 for?"))], Messages(followUp));
        Assert.Equal(first.GetProperty("tools").GetRawText(), followUp.GetProperty("tools").GetRawText());
        ReplQuestionTests.AssertSameToolChoice(root.Requests[0], followUp);
        // Nothing of it reaches main's transcript.
        Assert.DoesNotContain(SessionFiles.Transcript(Path.Combine(Sessions, ParentId + ".jsonl")), m => m.Text.Contains("question-reply", StringComparison.Ordinal));

        // input.reply's state for the second line holds the first as an earlier follow-up with main's reply.
        var replies = engine.Requests.Where(r => r.Questions[0].Id == "isAnswer").Select(r => JsonDocument.Parse(r.State).RootElement).ToArray();
        Assert.Equal(2, replies.Length);
        Assert.Equal("""{"question":"Which port should the dev server use?","options":["8080","9090"],"exchange":[],"line":"what is 9090 for?"}""",
            replies[0].GetRawText());
        var exchange = Assert.Single(replies[1].GetProperty("exchange").EnumerateArray());
        Assert.Equal(("what is 9090 for?", Reply), (Field(exchange, "user"), Field(exchange, "main")));
        Assert.Equal("use 9090", Field(replies[1], "line"));

        Assert.Equal([("input.escalate", "askUser", null), ("input.reply", "followUp", null), ("input.reply", "answer", null)], ChildJev().Select(Jev));
        var logged = Assert.Single(QuestionLog());
        Assert.Equal(("askUser", "askUser", "operator", 1), (Field(logged, "verdict"), Field(logged, "escalate"), Field(logged, "source"), FollowUps(logged)));
    }

    [Fact]
    public async Task FollowUpReturningTextAndAToolCall_LogsTheRejectionWithoutShowingTheTextOrRunningTheTool()
    {
        var tmux = new FakeTmux();
        var mixed = FakeChatSse.ToolCall("ChatPost", new { text = "unexpected post" }, "fork-call", content: "discard this reply");
        var root = Root(AskUser, Agent(), mixed, Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        var handlers = new Queue<Handler>([root, child]);
        var settings = Settings(jev: true);
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        // Observe the child's tool events even though an interactive run doesn't start a JSONL stream itself.
        using var events = new StringWriter();
        var jsonLines = new JsonLinesOutput(events);
        jsonLines.Start("test", "parent", AgentMode.Ask);
        var options = new ReplOptions
        {
            SessionClientFactory = (profile, ids) => new ChatCompletionsClient(new HttpClient(handlers.Dequeue()), profile, sessionCallIds: ids, disposeHttpClient: true),
            SessionFolder = Sessions, ProfileName = "parent", JsonLines = jsonLines,
            UserHomeOverride = Home, XdgConfigHomeOverride = Path.Combine(_root, "config"),
            ResolveExecutable = name => name == "tmux" ? "/usr/bin/tmux" : null,
            TmuxRunner = tmux, TmuxEnvironment = InsideTmux, DecisionEngine = Engine(isAnswer: [0.1])
        };
        await using (var repl = await TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("parent"), terminal, options))
        {
            var running = Task.Run(() => repl.RunAsync());
            var (feed, inbox) = Files(await tmux.QuestionSplit(1).WaitAsync(Wait));
            await FeedWritten(feed);
            File.AppendAllText(inbox, "why not 8080?\n");
            await FeedHolds(feed, QuestionPane.NoReplyLine);
            Assert.DoesNotContain("discard this reply", ReadShared(feed));
            File.AppendAllText(inbox, "1\n");
            await input.Reading(2).WaitAsync(Wait);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Single(root.Requests, IsFollowUp);
        Assert.Equal("The user answered: 8080", ToolResult(child, "ask"));
        Assert.Empty(ChatLines("msg"));
        var toolEvents = events.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement).Where(e => Field(e, "type") is "toolCall" or "toolResult");
        Assert.Equal([("toolCall", "ask"), ("toolResult", "ask")], toolEvents.Select(e => (Field(e, "type"), Field(e, "id"))));
        var failure = Assert.Single(LogLines(Path.Combine(Sessions, ParentId + ".log.jsonl"), "chat"), l => Field(l, "event") == "questionFollowUpFailed");
        Assert.Equal(("agent-1", 1L, "tool call rejected"), (Field(failure, "agent"), failure.GetProperty("messageId").GetInt64(), Field(failure, "detail")));
    }

    [Fact]
    public async Task AFollowUpWithoutAReply_SaysSo_AndALaterOneCarriesOnlyTheEarlierPairThatGotAReply()
    {
        var tmux = new FakeTmux();
        var engine = Engine(isAnswer: [0.1, 0.1, 0.1]);
        var root = Conversing(AskUser, (line, _) => line switch
        {
            "why not 8080?" => Task.FromResult("8080 is taken by the local API."),
            "and 3000?" => Task.FromResult("   "),
            "who uses 3000?" => throw new InvalidOperationException("provider down"),
            _ => Task.FromResult("Nobody does.")
        }, Agent(), Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        string feedBeforeAnswer;
        await using (var repl = await CreateAsync([root, child], tmux, terminal, Settings(jev: true), engine: engine))
        {
            var running = Task.Run(() => repl.RunAsync());
            var (feed, inbox) = Files(await tmux.QuestionSplit(1).WaitAsync(Wait));
            await FeedWritten(feed);
            // All three at once: they are handled in order, one at a time.
            File.AppendAllText(inbox, "why not 8080?\nand 3000?\nwho uses 3000?\n");
            await Until(() => Count(ReadShared(feed), "main could not reply") == 2);
            feedBeforeAnswer = ReadShared(feed);
            File.AppendAllText(inbox, "2\n");
            await input.Reading(2).WaitAsync(Wait);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.EndsWith("\nmain: 8080 is taken by the local API.\n" +
                        "main could not reply; type an option number or your own answer.\n" +
                        "main could not reply; type an option number or your own answer.\n", feedBeforeAnswer);
        Assert.Equal("The user answered: 9090", ToolResult(child, "ask"));
        var followUps = root.Requests.Where(IsFollowUp).ToArray();
        Assert.Equal(["why not 8080?", "and 3000?", "who uses 3000?"], followUps.Select(FollowUpLine));
        // The last carries the first follow-up as a user/assistant pair, but not the second, which got no reply.
        var last = Messages(followUps[^1]);
        Assert.Equal([("user", QuestionFork.FollowUpPrompt("why not 8080?")), ("assistant", "8080 is taken by the local API."),
            ("user", QuestionFork.FollowUpPrompt("who uses 3000?"))], last[^3..]);
        Assert.Equal(("assistant", AskUser), last[^4]);
        var state = JsonDocument.Parse(engine.Requests.Last(r => r.Questions[0].Id == "isAnswer").State).RootElement;
        Assert.Equal([("why not 8080?", "8080 is taken by the local API."), ("and 3000?", null)],
            state.GetProperty("exchange").EnumerateArray().Select(e => (Field(e, "user"), Field(e, "main"))));
        var logged = Assert.Single(QuestionLog());
        Assert.Equal(("operator", 3), (Field(logged, "source"), FollowUps(logged)));
    }

    [Theory]
    [InlineData("unsure")]
    [InlineData("fails")]
    public async Task ALineInputReplyIsUnsureAboutOrFailsOn_IsTheAnswer(string engineCase)
    {
        var tmux = new FakeTmux();
        var engine = engineCase == "unsure"
            ? Engine(needsUser: [0.9], isAnswer: [0.4])
            : new RecordingDecisionEngine((_, questions, _) => questions[0].Id == "needsUser"
                ? Task.FromResult(PointFallbackCases.Noul("needsUser", 0.9))
                : Task.FromException<CodeNinja.Decisions.DecisionResult>(new HttpRequestException("connection refused")));
        var root = Conversing(AskUser, (_, _) => Task.FromResult("MUST NOT BE ASKED"), Agent(), Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([root, child], tmux, terminal, Settings(jev: true), engine: engine))
        {
            var running = Task.Run(() => repl.RunAsync());
            var (feed, inbox) = Files(await tmux.QuestionSplit(1).WaitAsync(Wait));
            await FeedWritten(feed);
            File.AppendAllText(inbox, "what is 9090 for?\n");
            await input.Reading(2).WaitAsync(Wait);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Equal("The user answered: what is 9090 for?", ToolResult(child, "ask"));
        Assert.DoesNotContain(root.Requests, IsFollowUp);
        Assert.Equal(("input.reply", "answer", engineCase == "unsure" ? "low-confidence" : "http-error"), Jev(ChildJev()[^1]));
        Assert.Equal(0, FollowUps(Assert.Single(QuestionLog())));
    }

    [Theory]
    [InlineData("option")]
    [InlineData("timeout")]
    [InlineData("ctrl-c")]
    public async Task WhileAFollowUpWaitsForMain_AnOptionNumberTheTimeoutOrCtrlC_SettlesTheQuestion_AndCancelsTheRequest(string how)
    {
        var tmux = new FakeTmux();
        // The child's second question, once the first has settled, is kept at its default.
        var engine = Engine(needsUser: [0.9, 0.1], isAnswer: [0.1]);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var root = Conversing(AskUser, async (_, token) =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
                canceled.TrySetResult();
                throw;
            }

            return "unreachable";
        }, Agent(), Text("root answer"));
        var child = how == "ctrl-c" ? new Handler(Ask(), Text("MUST NOT RUN")) : new Handler(Ask(), Ask("ask-2"), Text("child final"));
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        // A 7-minute timeout of 150 ms, counted from the line read: long enough for the follow-up to start.
        var minute = how == "timeout" ? TimeSpan.FromMilliseconds(150) : (TimeSpan?)null;
        await using (var repl = await CreateAsync([root, child], tmux, terminal, Settings(jev: true), minute, engine: engine))
        {
            var running = Task.Run(() => repl.RunAsync());
            var (feed, inbox) = Files(await tmux.QuestionSplit(1).WaitAsync(Wait));
            await FeedWritten(feed);
            File.AppendAllText(inbox, "what is 9090 for?\n");
            await started.Task.WaitAsync(Wait);
            if (how == "option") File.AppendAllText(inbox, "2\n");
            if (how == "ctrl-c") terminal.HandleCancelKey();
            await canceled.Task.WaitAsync(Wait);
            await input.Reading(2).WaitAsync(Wait);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        var expected = how switch
        {
            "option" => ("The user answered: 9090", "operator"),
            "timeout" => ("No answer within 7 minutes; proceed with the default: 9090", "default"),
            _ => ("error: canceled", "canceled")
        };
        string result = how == "ctrl-c"
            ? SessionFiles.Transcript(Path.Combine(Sessions, ParentId + ".1.jsonl")).SelectMany(m => m.Contents)
                .OfType<Microsoft.Extensions.AI.FunctionResultContent>().Single().Result!.ToString()!
            : ToolResult(child, "ask");
        Assert.StartsWith(expected.Item1, result);
        Assert.Equal(expected.Item2, Field(Resolutions()[0], "source"));
        Assert.Contains(["kill-pane", "-t", tmux.QuestionPaneId(1)], tmux.Named("kill-pane"));
        Assert.Empty(QuestionFiles());
        var logged = QuestionLog()[0];
        Assert.Equal((expected.Item2, 1), (Field(logged, "source"), FollowUps(logged)));
        if (how == "ctrl-c")
        {
            Assert.Single(child.Requests);
            Assert.Single(QuestionLog());
            return;
        }

        // The canceled follow-up gave its turn among the fork requests back: the child's next question got its fork request.
        Assert.Equal(2, root.Requests.Count(IsQuestionFork));
        Assert.StartsWith("The user was not asked; proceed with the default: 9090", ToolResult(child, "ask-2"));
        Assert.Equal(2, QuestionLog().Length);
    }

    [Fact]
    public async Task WithJevOff_ANonOptionLine_IsTheAnswer_TheFeedIsStory4s_AndTheChildsLogHoldsDisabledRecords()
    {
        var tmux = new FakeTmux();
        var root = Conversing(AskUser, (_, _) => Task.FromResult("MUST NOT BE ASKED"), Agent(), Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        string feedText;
        await using (var repl = await CreateAsync([root, child], tmux, terminal))
        {
            var running = Task.Run(() => repl.RunAsync());
            var (feed, inbox) = Files(await tmux.QuestionSplit(1).WaitAsync(Wait));
            await FeedWritten(feed);
            feedText = ReadShared(feed);
            File.AppendAllText(inbox, "what is 9090 for?\n");
            await input.Reading(2).WaitAsync(Wait);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Equal(
            "Question #1 from agent-1 (inspect repository)\n" + Question + "\n  1. 8080\n  2. 9090\nRecommended: 2. 9090\n" +
            "Type an option number or your own answer, then Enter. With no answer within 7 minutes, agent-1 proceeds with the recommended option.\n",
            feedText);
        Assert.Equal("The user answered: what is 9090 for?", ToolResult(child, "ask"));
        Assert.Equal(("operator", "what is 9090 for?"), (Field(Assert.Single(Resolutions()), "source"), Field(Resolutions()[0], "text")));
        Assert.DoesNotContain(root.Requests, IsFollowUp);
        Assert.Equal([("input.escalate", "askUser", "disabled"), ("input.reply", "answer", "disabled")], ChildJev().Select(Jev));
        var logged = Assert.Single(QuestionLog());
        Assert.Equal(("askUser", "operator", 0), (Field(logged, "escalate"), Field(logged, "source"), FollowUps(logged)));
    }

    /// <summary>
    /// Jev on without a usable key, or with <c>jev.input.reply.enabled: false</c>: input.reply cannot ask, so the pane does
    /// not invite a follow-up (story 4's instructions line), and a non-option line is the answer.
    /// </summary>
    [Theory]
    [InlineData("no-engine", "no-key")]
    [InlineData("reply-off", "disabled")]
    public async Task WhenInputReplyCannotAsk_ThePaneKeepsStory4sInstructions_AndALineIsTheAnswer(string how, string reason)
    {
        var tmux = new FakeTmux();
        var settings = Settings(jev: true);
        if (how == "reply-off")
            settings = settings with { Jev = settings.Jev! with { Input = new JevInputSettings(Reply: new JevDecisionPointSettings(Enabled: false)) } };
        var root = Conversing(AskUser, (_, _) => Task.FromResult("MUST NOT BE ASKED"), Agent(), Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        string lastFeedLine;
        await using (var repl = await CreateAsync([root, child], tmux, terminal, settings, engine: how == "no-engine" ? null : Engine()))
        {
            var running = Task.Run(() => repl.RunAsync());
            var (feed, inbox) = Files(await tmux.QuestionSplit(1).WaitAsync(Wait));
            await FeedWritten(feed);
            lastFeedLine = ReadShared(feed).TrimEnd('\n').Split('\n')[^1];
            File.AppendAllText(inbox, "what is 9090 for?\n");
            await input.Reading(2).WaitAsync(Wait);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Equal("Type an option number or your own answer, then Enter. With no answer within 7 minutes, agent-1 proceeds with the recommended option.",
            lastFeedLine);
        Assert.Equal("The user answered: what is 9090 for?", ToolResult(child, "ask"));
        Assert.DoesNotContain(root.Requests, IsFollowUp);
        Assert.Equal(("input.reply", "answer", reason), Jev(ChildJev()[^1]));
    }

    [Fact]
    public async Task CtrlC_WhileInputEscalateIsPending_CancelsTheCall_WithoutAPane_AndLogsNoEscalate()
    {
        var tmux = new FakeTmux();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new RecordingDecisionEngine(async (_, _, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("unreachable");
        });
        var settings = Settings(jev: true);
        // A long jev.timeout, so only the Ctrl+C ends the decision.
        settings = settings with { Jev = settings.Jev! with { Timeout = 60 } };
        var root = Root(AskUser, Agent(), Text("after cancel"));
        var child = new Handler(Ask(), Text("MUST NOT RUN"));
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([root, child], tmux, terminal, settings, engine: engine))
        {
            var running = Task.Run(() => repl.RunAsync());
            await started.Task.WaitAsync(Wait);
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
        Assert.Equal(JsonValueKind.Null, logged.GetProperty("escalate").ValueKind);
        Assert.Null(FollowUps(logged));
        Assert.Empty(tmux.QuestionSplits);
        Assert.Equal(("input.escalate", null, "canceled"), Jev(Assert.Single(ChildJev())));
    }

    /// <summary>
    /// A 1-minute timeout of 3 s, restarted as the line is read and again once main's reply, which takes 2.2 s, is written:
    /// the question outlives the deadline counted from the line, then times out about one window after the reply.
    /// </summary>
    [Fact]
    public async Task MainsReply_RestartsTheTimer_SoTheQuestionTimesOutOneWindowAfterIt()
    {
        var tmux = new FakeTmux();
        var engine = Engine(isAnswer: [0.1]);
        var clock = Stopwatch.StartNew();
        long replied = 0;
        var root = Conversing(AskUser, async (_, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(2.2), token);
            Interlocked.Exchange(ref replied, clock.ElapsedMilliseconds);
            return Reply;
        }, Agent(), Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        long typed, settled;
        await using (var repl = await CreateAsync([root, child], tmux, terminal, Settings(timeoutMinutes: 1, jev: true), TimeSpan.FromSeconds(3), engine: engine))
        {
            var running = Task.Run(() => repl.RunAsync());
            var (feed, inbox) = Files(await tmux.QuestionSplit(1).WaitAsync(Wait));
            await FeedWritten(feed);
            typed = clock.ElapsedMilliseconds;
            File.AppendAllText(inbox, "what is 9090 for?\n");
            await FeedHolds(feed, "main: ");

            // The line was read within a poll (200 ms) of being typed: without the restart, the question would have timed
            // out 3 s after that. It is still open 4 s after the line.
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(0, typed + 4_000 - clock.ElapsedMilliseconds)));
            Assert.DoesNotContain(tmux.Named("kill-pane"), c => c[2] == tmux.QuestionPaneId(1));
            Assert.Empty(Resolutions());

            await Until(() => tmux.Named("kill-pane").Any(c => c[2] == tmux.QuestionPaneId(1)));
            settled = clock.ElapsedMilliseconds;
            await input.Reading(2).WaitAsync(Wait);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Equal("No answer within 1 minute; proceed with the default: 9090", ToolResult(child, "ask"));
        Assert.InRange(settled - Interlocked.Read(ref replied), 2_500, 4_500);
        Assert.Equal(("default", 1), (Field(Assert.Single(QuestionLog()), "source"), FollowUps(QuestionLog()[0])));
    }

    [Fact]
    public async Task AFollowUp_WaitsItsTurnAmongTheForkRequests_SoAnotherChildsQuestionGoesAfterIt()
    {
        var tmux = new FakeTmux();
        var engine = Engine(isAnswer: [0.1]);
        var followUpStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var followUpDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bForkArrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rounds = new ConcurrentQueue<string>([
            Batch(("Agent", new { description = "task a", prompt = "do task a" }, "spawn-a"), ("Agent", new { description = "task b", prompt = "do task b" }, "spawn-b")),
            Text("root answer")
        ]);
        var root = new Handler(async (_, request, token) =>
        {
            if (IsQuestionFork(request))
            {
                // Child b's fork request records whether child a's follow-up had finished when it arrived.
                if (LastUser(request).Contains("do task b", StringComparison.Ordinal)) bForkArrived.TrySetResult(followUpDone.Task.IsCompleted);
                return Text(AskUser);
            }

            if (IsFollowUp(request))
            {
                followUpStarted.TrySetResult();
                await release.Task.WaitAsync(token);
                followUpDone.TrySetResult();
                return Text(Reply);
            }

            return rounds.TryDequeue(out var next) ? next : Text("default answer");
        });
        // Child a asks at once; child b only once a's follow-up holds the fork requests' turn.
        async Task<string> Child(int number, JsonElement request, CancellationToken token)
        {
            if (number > 1) return Text("done");
            if (request.GetRawText().Contains("do task b", StringComparison.Ordinal)) await followUpStarted.Task.WaitAsync(token);
            return Ask();
        }

        var a = new Handler(Child);
        var b = new Handler(Child);
        using var input = new GatedInput("delegate both");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([root, a, b], tmux, terminal, Settings(jev: true), engine: engine))
        {
            var running = Task.Run(() => repl.RunAsync());
            var first = Files(await tmux.QuestionSplit(1).WaitAsync(Wait));
            await FeedWritten(first.Feed);
            Assert.EndsWith("(task a)", ReadShared(first.Feed).Split('\n')[0]);
            File.AppendAllText(first.Inbox, "why not 8080?\n");
            await followUpStarted.Task.WaitAsync(Wait);

            // Child b has asked (its record is stored), but its fork request waits for the follow-up's turn.
            await Until(() => ChatLines("question").Length == 2);
            await Task.Delay(500);
            Assert.False(bForkArrived.Task.IsCompleted);

            release.TrySetResult();
            Assert.True(await bForkArrived.Task.WaitAsync(Wait));
            var second = Files(await tmux.QuestionSplit(2).WaitAsync(Wait));
            await FeedWritten(second.Feed);
            await FeedHolds(first.Feed, "main: ");
            File.AppendAllText(first.Inbox, "1\n");
            File.AppendAllText(second.Inbox, "2\n");
            await input.Reading(2).WaitAsync(Wait);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        var (childA, childB) = a.Requests[0].GetRawText().Contains("do task a", StringComparison.Ordinal) ? (a, b) : (b, a);
        Assert.StartsWith("The user answered: 8080", ToolResult(childA, "ask"));
        Assert.StartsWith("The user answered: 9090", ToolResult(childB, "ask"));
        Assert.Equal([1, 0], QuestionLog().OrderBy(l => l.GetProperty("questionId").GetInt64()).Select(l => FollowUps(l) ?? -1));
    }

    [Fact]
    public async Task LinesTypedTogether_AreJudgedOneAtATime_TheSecondAfterTheFirstsReplyIsInTheFeed()
    {
        var tmux = new FakeTmux();
        string? feedPath = null;
        string? feedWhenSecondJudged = null;
        var engine = new RecordingDecisionEngine((state, questions, _) =>
        {
            if (questions[0].Id == "needsUser") return Task.FromResult(PointFallbackCases.Noul("needsUser", 0.9));
            string line = JsonDocument.Parse(state).RootElement.GetProperty("line").GetString()!;
            if (line == "use 9090") feedWhenSecondJudged = ReadShared(Volatile.Read(ref feedPath)!);
            return Task.FromResult(PointFallbackCases.Noul("isAnswer", line == "use 9090" ? 0.9 : 0.1));
        });
        // The reply takes a while, so a second line judged at once would be judged before it is written.
        var root = Conversing(AskUser, async (_, token) =>
        {
            await Task.Delay(300, token);
            return Reply;
        }, Agent(), Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([root, child], tmux, terminal, Settings(jev: true), engine: engine))
        {
            var running = Task.Run(() => repl.RunAsync());
            var (feed, inbox) = Files(await tmux.QuestionSplit(1).WaitAsync(Wait));
            Volatile.Write(ref feedPath, feed);
            await FeedWritten(feed);
            File.AppendAllText(inbox, "what is 9090 for?\nuse 9090\n");
            await input.Reading(2).WaitAsync(Wait);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Equal("The user answered: use 9090", ToolResult(child, "ask"));
        Assert.Contains("main: 9090 is the port the staging proxy expects;\n  8080 is taken by the local API.\n", feedWhenSecondJudged);
        var lines = engine.Requests.Where(r => r.Questions[0].Id == "isAnswer").Select(r => JsonDocument.Parse(r.State).RootElement).ToArray();
        Assert.Equal(["what is 9090 for?", "use 9090"], lines.Select(l => Field(l, "line")));
        var exchange = Assert.Single(lines[1].GetProperty("exchange").EnumerateArray());
        Assert.Equal(("what is 9090 for?", Reply), (Field(exchange, "user"), Field(exchange, "main")));
        Assert.Single(root.Requests, IsFollowUp);
    }

    /// <summary>The session chat file's lines of type <paramref name="type"/>.</summary>
    private JsonElement[] ChatLines(string type)
    {
        string path = SessionChat.PathFor(SessionChat.FolderFor(Project), ParentId);
        try
        {
            return File.Exists(path) ? SessionFiles.Lines(path).Where(l => l.GetProperty("t").GetString() == type).ToArray() : [];
        }
        catch (JsonException)
        {
            // A line still being written: read again.
            return [];
        }
    }
}
