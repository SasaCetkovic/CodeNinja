using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tools;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// <c>/goal</c> through the REPL and one-shot runs (text and jsonl): the directive, the check request and its verdicts,
/// continuations, the stall, every pause, status and clear, the ordering against <c>Stop</c> hooks and the plan offer,
/// and the goal across a resume and a handoff.
/// </summary>
public sealed class ReplGoalTests : IDisposable
{
    private const string Notes = "### Decisions\n- Keep it.\n\n### Dead ends\n- None.\n\n### Next steps\n- Finish.";
    private const string BadRequest = "{\"error\":{\"message\":\"bad request\"}}";
    private const string TooLong = "{\"error\":{\"message\":\"This model's maximum context length is 1000 tokens\"}}";
    private const string Elapsed = @"(\d+s|\d+m \d\ds|\d+h \d\dm)";

    private readonly string _root = Directory.CreateTempSubdirectory("cn-goal-").FullName;
    private readonly StringWriter _stdout = new() { NewLine = "\n" };
    private readonly StringWriter _stderr = new() { NewLine = "\n" };

    private string Project => Path.Combine(_root, "project");
    private string Sessions => Path.Combine(_root, "sessions");
    private string PlanFile => Path.Combine(Project, ".agents", "plans", "x.md");

    public ReplGoalTests()
    {
        Directory.CreateDirectory(Project);
        Directory.CreateDirectory(Path.Combine(_root, "home"));
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        File.WriteAllText(Path.Combine(Project, "notes.txt"), "first line\n");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>Answers each request with the next response; a null response is an HTTP 400 with <see cref="RejectBody"/>.</summary>
    private sealed class ScriptedHandler(params string[]?[] responses) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        public Action<int>? OnRequest { get; set; }
        public string RejectBody { get; set; } = BadRequest;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int index;
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            lock (Bodies)
            {
                Bodies.Add(body);
                index = Bodies.Count - 1;
            }
            OnRequest?.Invoke(index);
            cancellationToken.ThrowIfCancellationRequested();
            var chunks = index < responses.Length ? responses[index] : [Content("extra")];
            if (chunks == null)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(RejectBody, Encoding.UTF8, "application/json")
                };
            }
            var sse = string.Concat(chunks.Select(c => $"data: {c}\n\n")) + "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    /// <summary>Typed input: a string is a line, and an action runs before the next line.</summary>
    private sealed class ScriptedInput(params object[] items) : TextReader
    {
        private readonly Queue<object> _items = new(items);

        public override string? ReadLine()
        {
            while (_items.TryDequeue(out var item))
            {
                if (item is Action action) action();
                else return (string)item;
            }
            return null;
        }
    }

    /// <summary>Records every hook payload; the first <c>Stop</c> blocks with <c>Run linter</c>, every other hook allows.</summary>
    private sealed class StopOnceHooks : IHookProcessExecutor
    {
        public List<JsonElement> Payloads { get; } = [];

        public int Count(string hookEvent)
        {
            lock (Payloads) return Payloads.Count(p => p.GetProperty("hook_event_name").GetString() == hookEvent);
        }

        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds,
            CancellationToken cancellationToken = default)
        {
            var payload = JsonDocument.Parse(stdinPayload).RootElement.Clone();
            bool block;
            lock (Payloads)
            {
                Payloads.Add(payload);
                block = payload.GetProperty("hook_event_name").GetString() == "Stop" &&
                        Payloads.Count(p => p.GetProperty("hook_event_name").GetString() == "Stop") == 1;
            }
            string output = block ? JsonSerializer.Serialize(new { decision = "block", reason = "Run linter" }, TestJson.Options) : "{}";
            return Task.FromResult(new HookProcessOutput(0, output, "", false, TimeSpan.FromMilliseconds(1)));
        }
    }

    /// <summary>Records every hook payload and answers each with <paramref name="answer"/>.</summary>
    private sealed class ScriptedHooks(Func<JsonElement, HookProcessOutput> answer) : IHookProcessExecutor
    {
        public List<JsonElement> Payloads { get; } = [];

        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds,
            CancellationToken cancellationToken = default)
        {
            var payload = JsonDocument.Parse(stdinPayload).RootElement.Clone();
            lock (Payloads) Payloads.Add(payload);
            return Task.FromResult(answer(payload));
        }
    }

    private static readonly List<HookMatcherEntry> RecordHook = [new(Matcher: "*", Hooks: [new HookCommandEntry(Command: "record")])];

    private static string Content(string text) =>
        FakeChatSse.Text(text);

    private static string[] Answer(string text) => [Content(text)];

    private static string[] Verdict(string verdict, string reason) =>
        [Content(JsonSerializer.Serialize(new { verdict, reason }, TestJson.Options))];

    private static string Usage(long promptTokens) =>
        JsonSerializer.Serialize(new
        {
            choices = Array.Empty<object>(),
            usage = new { prompt_tokens = promptTokens, completion_tokens = 3, total_tokens = promptTokens + 3 }
        }, TestJson.Options);

    private static string ToolCall(string id, string name, object arguments) =>
        FakeChatSse.ToolCall(name, arguments, id, finishReason: "tool_calls");

    private string[] ReadNotes(string id) => [ToolCall(id, "Read", new { file_path = Path.Combine(Project, "notes.txt") })];

    private string[] ReadNotes(string id, long promptTokens) =>
        [ToolCall(id, "Read", new { file_path = Path.Combine(Project, "notes.txt") }), Usage(promptTokens)];

    private string[] WritePlan() =>
        [ToolCall("call_plan", "Write", new { file_path = PlanFile, content = "# Plan\n\n1. step\n" })];

    private static Settings CreateSettings(HookSettings? hooks = null, int? contextWindow = null, ContextSettings? context = null) => new(
        DefaultProfile: "p",
        Profiles: [
            new Profile("p", Model: "m", Endpoint: "https://p.example.com", ApiKey: "k", PromptVariant: "glm",
                ContextWindow: contextWindow)
        ],
        Tools: new ToolSettings(MaxResultChars: 10000, MaxIterations: 10),
        Hooks: hooks,
        Jev: new JevSettings(ApiKey: ""),
        Context: context);

    private ReplOptions Options(ScriptedHandler handler, AgentMode mode, IHookProcessExecutor? hookExecutor = null,
        JsonLinesOutput? jsonLines = null) => new()
    {
        ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p),
        SessionFolder = Sessions,
        ProfileName = "p",
        InitialMode = mode,
        HookExecutor = hookExecutor,
        UserHomeOverride = Path.Combine(_root, "home"),
        XdgConfigHomeOverride = Path.Combine(_root, "config"),
        JsonLines = jsonLines
    };

    private async Task<Repl> CreateReplAsync(ScriptedHandler handler, TextReader input, AgentMode mode = AgentMode.Edit,
        Settings? settings = null, IHookProcessExecutor? hookExecutor = null, Action<ConsoleTerminal>? terminalCreated = null,
        bool sharedOutput = false)
    {
        settings ??= CreateSettings();
        var terminal = new ConsoleTerminal(input, _stdout, sharedOutput ? _stdout : _stderr, width: 200);
        terminalCreated?.Invoke(terminal);
        return await TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("p"), terminal, Options(handler, mode, hookExecutor));
    }

    /// <summary>A one-shot run's REPL over <see cref="_stdout"/> and <see cref="_stderr"/>, with the jsonl stream when asked.</summary>
    private async Task<(Repl Repl, OneShotTerminal Terminal)> CreateOneShotAsync(ScriptedHandler handler, bool jsonl = false,
        Settings? settings = null, IHookProcessExecutor? hookExecutor = null)
    {
        settings ??= CreateSettings();
        var jsonLines = jsonl ? new JsonLinesOutput(_stdout) : null;
        var terminal = new OneShotTerminal(_stdout, _stderr, onExit: _ => throw new InvalidOperationException("exited"), jsonLines: jsonLines);
        var repl = await TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("p"), terminal,
            Options(handler, AgentMode.Edit, hookExecutor, jsonLines));
        return (repl, terminal);
    }

    private static List<JsonElement> Messages(string body)
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("messages").EnumerateArray().Select(m => m.Clone()).ToList();
    }

    private static string Text(JsonElement message) =>
        message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String
            ? content.GetString() ?? string.Empty
            : string.Empty;

    private static string LastUserText(string body) =>
        Text(Messages(body).Last(m => m.GetProperty("role").GetString() == "user"));

    /// <summary>The prompt of a request's last user message: its last line, after any context blocks.</summary>
    private static string LastPrompt(string body) => LastUserText(body).Split('\n')[^1];

    /// <summary>
    ///     Whether the request is a goal check of <paramref name="condition"/>: its last user message is the check prompt,
    ///     for check number <paramref name="check"/> when given, with any elapsed time.
    /// </summary>
    private static bool IsCheck(string body, string condition, int? check = null)
    {
        string pattern = Regex.Escape(GoalCheck.CheckPrompt(condition, 1, TimeSpan.Zero))
            .Replace(Regex.Escape("check 1 of"), Regex.Escape("check ") + (check?.ToString() ?? @"\d+") + Regex.Escape(" of"))
            .Replace(Regex.Escape("running for 0s."), Regex.Escape("running for ") + Elapsed + Regex.Escape("."));
        return Regex.IsMatch(LastUserText(body), "^" + pattern + "$");
    }

    /// <summary>Stdout's lines with the REPL prompts that precede typed input removed.</summary>
    private string[] StdoutLines() =>
        _stdout.ToString().Split('\n').Select(line => Regex.Replace(line, "^((ask|plan|edit)> )+", "")).ToArray();

    private string[] StderrLines() => _stderr.ToString().Split('\n');

    private static List<JsonElement> GoalEvents(string sessionFile) => SessionFiles.Events(sessionFile, "goal").ToList();

    private static string? Condition(JsonElement goalEvent) =>
        goalEvent.GetProperty("condition").ValueKind == JsonValueKind.Null ? null : goalEvent.GetProperty("condition").GetString();

    private static string? Outcome(JsonElement goalEvent) =>
        goalEvent.TryGetProperty("outcome", out var outcome) ? outcome.GetString() : null;

    private JsonElement[] JsonlEvents() => _stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();

    private static string Type(JsonElement e) => e.GetProperty("type").GetString()!;

    private static string FreshTurnPrefix() =>
        AgentMode.Edit.ContextBlock() + "\n" + Repl.ReviewWorkflowBlock(new ChatPromptTools(CanPost: true, CanRead: true), main: true) + "\n";

    [Fact]
    public async Task SetAndMet_RunsTheConditionAsAPrompt_ContinuesWhileNotMet_AndEndsAchieved()
    {
        var handler = new ScriptedHandler(
            ReadNotes("c1"), Answer("I read the notes."),
            Verdict("not_met", "The line count is missing."),
            Answer("It has one line."),
            Verdict("met", "The answer gives the count."),
            Answer("next answer"));
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("/goal count the lines of notes.txt", "/goal", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(5, handler.Bodies.Count);
        Assert.Contains("Goal set: count the lines of notes.txt", StdoutLines());
        Assert.True(IsCheck(handler.Bodies[2], "count the lines of notes.txt", 1));
        Assert.True(IsCheck(handler.Bodies[4], "count the lines of notes.txt", 2));

        // The directive starts with the fresh-session context, then the goal block and verbatim condition.
        // The continuation carries only the goal block and the check's reason.
        string goalBlock = GoalCheck.ContextBlock("count the lines of notes.txt");
        Assert.Equal(FreshTurnPrefix() + goalBlock + "\ncount the lines of notes.txt", LastUserText(handler.Bodies[0]));
        Assert.Equal(goalBlock + "\nThe goal is not met yet: The line count is missing.", LastUserText(handler.Bodies[3]));

        var stderr = StderrLines();
        int notMet = Array.FindIndex(stderr, line => Regex.IsMatch(line, $@"^◎ goal not met \(turn 1, {Elapsed}\): The line count is missing\.$"));
        int achieved = Array.FindIndex(stderr, line => Regex.IsMatch(line, $@"^◎ goal achieved after 2 turns \({Elapsed}\): The answer gives the count\.$"));
        Assert.True(notMet >= 0 && achieved > notMet, _stderr.ToString());

        // The status after the goal ended names the achieved one.
        Assert.Contains(StdoutLines(), line => Regex.IsMatch(line, $@"^No goal set\. Last achieved: count the lines of notes\.txt \(2 turns, {Elapsed}\)$"));

        string file = SessionFiles.Single(Sessions);
        var events = GoalEvents(file);
        Assert.Equal(2, events.Count);
        Assert.Equal("count the lines of notes.txt", Condition(events[0]));
        Assert.Null(Outcome(events[0]));
        Assert.Null(Condition(events[1]));
        Assert.Equal("achieved", Outcome(events[1]));
        // The set event precedes the directive's user message; the end event follows the last unit.
        var lines = SessionFiles.Lines(file);
        Assert.Equal("goal", lines[^1].GetProperty("kind").GetString());
        int set = lines.ToList().FindIndex(l => l.TryGetProperty("kind", out var k) && k.GetString() == "goal");
        int firstMessage = lines.ToList().FindIndex(l => l.GetProperty("t").GetString() == "msg");
        Assert.True(set < firstMessage);
    }

    [Fact]
    public async Task TheCheckRequest_IsThePreviousRequestPlusTheTurnsReplyAndOneUserMessage_AndNothingOfItIsKept()
    {
        var handler = new ScriptedHandler(ReadNotes("c1"), Answer("It says first line."), Verdict("met", "The file was read."));
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("/goal read notes.txt", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(3, handler.Bodies.Count);
        var turn = Messages(handler.Bodies[1]);
        var check = Messages(handler.Bodies[2]);
        Assert.Equal(turn.Count + 2, check.Count);
        for (int i = 0; i < turn.Count; i++) Assert.Equal(turn[i].GetRawText(), check[i].GetRawText());
        Assert.Equal("assistant", check[^2].GetProperty("role").GetString());
        Assert.Equal("It says first line.", Text(check[^2]));
        Assert.Equal("user", check[^1].GetProperty("role").GetString());
        Assert.True(IsCheck(handler.Bodies[2], "read notes.txt", 1));
        using (var first = JsonDocument.Parse(handler.Bodies[0]))
        using (var request = JsonDocument.Parse(handler.Bodies[2]))
        {
            Assert.Equal("none", request.RootElement.GetProperty("tool_choice").GetString());
            Assert.Equal(first.RootElement.GetProperty("tools").GetRawText(), request.RootElement.GetProperty("tools").GetRawText());
        }

        // The session file holds the turn only, and neither the prompt nor the answer of the check was printed.
        string file = SessionFiles.Single(Sessions);
        Assert.Equal(4, SessionFiles.Transcript(file).Count);
        string fileText = LockedFile.Read(file);
        Assert.DoesNotContain("Judge whether", fileText);
        Assert.DoesNotContain("The file was read.", fileText);
        Assert.DoesNotContain("verdict", _stdout.ToString());
        Assert.DoesNotContain("verdict", _stderr.ToString());
        // The check is logged as a provider call of the session.
        string log = File.ReadAllText(Path.Combine(Sessions, SessionFiles.IdOf(file) + ".log.jsonl"));
        Assert.Equal(3, Regex.Matches(log, "\"kind\":\"provider\"").Count);
    }

    [Fact]
    public async Task Impossible_EndsTheGoal()
    {
        var handler = new ScriptedHandler(Answer("There is no such file."), Verdict("impossible", "The file does not exist."));
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("/goal fix missing.txt", "/goal", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(2, handler.Bodies.Count);
        Assert.Contains(StderrLines(), line => Regex.IsMatch(line, $@"^◎ goal impossible after 1 turn \({Elapsed}\): The file does not exist\.$"));
        Assert.Contains("No goal set. Usage: /goal <condition>, /goal clear", StdoutLines());
        Assert.Equal("impossible", Outcome(GoalEvents(SessionFiles.Single(Sessions))[^1]));
    }

    [Fact]
    public async Task Stall_PausesAfterThreeCheckedTurnsWithoutAToolCall_AndTheNextPromptIsCheckedAgain()
    {
        var handler = new ScriptedHandler(
            Answer("a"), Verdict("not_met", "r1"),
            Answer("b"), Verdict("not met", "r2"),
            Answer("c"), Verdict("NOT-MET", "r3"),
            ReadNotes("c1"), Answer("read"), Verdict("met", "r4"));
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("/goal g", "/goal", "go on", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(9, handler.Bodies.Count);
        var stderr = StderrLines();
        int third = Array.FindIndex(stderr, line => Regex.IsMatch(line, $@"^◎ goal not met \(turn 3, {Elapsed}\): r3$"));
        Assert.True(third > 0, _stderr.ToString());
        Assert.Equal("◎ goal paused: 3 turns in a row made no tool call; the goal stays set", stderr[third + 1]);

        // The goal stays set: the status shows it, and the next typed prompt (no goal block) is checked again.
        var stdout = StdoutLines();
        int status = Array.IndexOf(stdout, "Goal: g");
        Assert.True(status >= 0, _stdout.ToString());
        Assert.Matches($@"^Running for {Elapsed}, 3 turns checked$", stdout[status + 1]);
        Assert.Equal("Last check: r3", stdout[status + 2]);
        Assert.Equal("go on", LastPrompt(handler.Bodies[6]));
        Assert.DoesNotContain("kind=\"goal\"", LastUserText(handler.Bodies[6]));
        Assert.True(IsCheck(handler.Bodies[8], "g"));
        Assert.Contains(stderr, line => Regex.IsMatch(line, $@"^◎ goal achieved after 4 turns \({Elapsed}\): r4$"));
    }

    [Fact]
    public async Task Stall_CountsATurnsStopContinuationsToolCalls()
    {
        // The directive makes no call, but its Stop continuation does: that checked turn resets the count, so the
        // pause comes only after the fourth check.
        var hook = new List<HookMatcherEntry> { new(Matcher: "*", Hooks: [new HookCommandEntry(Command: "record")]) };
        var handler = new ScriptedHandler(
            Answer("a"), ReadNotes("c1"), Answer("linted"), Verdict("not_met", "r1"),
            Answer("b"), Verdict("not_met", "r2"),
            Answer("c"), Verdict("not_met", "r3"),
            Answer("d"), Verdict("not_met", "r4"));
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("/goal g", "/exit"),
            settings: CreateSettings(new HookSettings(Stop: hook)), hookExecutor: new StopOnceHooks()))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(10, handler.Bodies.Count);
        var stderr = StderrLines();
        int fourth = Array.FindIndex(stderr, line => Regex.IsMatch(line, $@"^◎ goal not met \(turn 4, {Elapsed}\): r4$"));
        Assert.True(fourth > 0, _stderr.ToString());
        Assert.Equal("◎ goal paused: 3 turns in a row made no tool call; the goal stays set", stderr[fourth + 1]);
        Assert.Single(stderr, line => line.StartsWith("◎ goal paused", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StatusAndClear_AndAClearWordFollowedByMoreTextIsACondition()
    {
        var handler = new ScriptedHandler(
            Answer("working"), Answer("no json here"),
            Answer("hello"),
            Answer("cleared"), Verdict("met", "done"));
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput(
            "/goal", "/goal clear", "/goal tests pass", "/goal", "/goal Off", "/goal", "hi", "/goal clear the cache", "/help", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(5, handler.Bodies.Count);
        var stdout = StdoutLines();
        Assert.Equal("No goal set. Usage: /goal <condition>, /goal clear", stdout.First(l => l.StartsWith("No goal set", StringComparison.Ordinal)));
        Assert.Contains("No goal set", stdout);
        Assert.Contains("◎ goal paused: the goal check gave no verdict; the goal stays set", StderrLines());
        int status = Array.IndexOf(stdout, "Goal: tests pass");
        Assert.Matches($@"^Running for {Elapsed}, 0 turns checked$", stdout[status + 1]);
        Assert.Equal("Last check: none yet", stdout[status + 2]);
        Assert.Contains("Goal cleared: tests pass", stdout);
        Assert.Equal(2, stdout.Count(l => l == "No goal set. Usage: /goal <condition>, /goal clear"));

        // "hi" ran with no goal: no check followed it. "clear the cache" is a condition.
        Assert.Equal("hi", LastPrompt(handler.Bodies[2]));
        Assert.Contains("Goal set: clear the cache", stdout);
        Assert.EndsWith("\nclear the cache", LastUserText(handler.Bodies[3]));
        Assert.True(IsCheck(handler.Bodies[4], "clear the cache"));

        Assert.Contains("  /goal <condition>     Keep working until a model judges the condition met", stdout);
        Assert.Contains("                        /goal shows the goal; /goal clear removes it", stdout);

        var events = GoalEvents(SessionFiles.Single(Sessions));
        Assert.Equal([("tests pass", null), (null, "cleared"), ("clear the cache", null), (null, "achieved")],
            events.Select(e => (Condition(e), Outcome(e))));
    }

    [Fact]
    public async Task ATooLongCondition_SetsAndSendsNothing_AndTheLimitCountsUtf16Units()
    {
        var handler = new ScriptedHandler(Answer("ok"), Verdict("met", "fine"));
        string tooLong = string.Concat(Enumerable.Repeat("😀", 2001));
        string longest = new('x', GoalCheck.MaxConditionLength);
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("/goal " + tooLong, "/goal", "/goal " + longest, "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        var stdout = StdoutLines();
        Assert.Contains("Goal condition too long: 4002 characters (limit 4000).", stdout);
        Assert.Contains("No goal set. Usage: /goal <condition>, /goal clear", stdout);
        Assert.Contains("Goal set: " + longest, stdout);
        Assert.Equal(2, handler.Bodies.Count);
        Assert.EndsWith("\n" + longest, LastUserText(handler.Bodies[0]));
    }

    [Fact]
    public async Task ACheckThatFails_Pauses_AndChangesNothingInTheSession()
    {
        var handler = new ScriptedHandler(
            Answer("one"), null,
            Answer("two"), [ToolCall("c9", "Read", new { file_path = Path.Combine(Project, "notes.txt") })]);
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("/goal g", "again", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(4, handler.Bodies.Count);
        var stderr = StderrLines();
        Assert.Contains(stderr, line => line.StartsWith("◎ goal paused: the goal check failed: ", StringComparison.Ordinal)
                                        && line.Contains("bad request", StringComparison.Ordinal)
                                        && line.EndsWith("; the goal stays set", StringComparison.Ordinal));
        // A check that answers with a tool call only gives no verdict; the call is never run or recorded.
        Assert.Contains("◎ goal paused: the goal check gave no verdict; the goal stays set", stderr);
        string file = SessionFiles.Single(Sessions);
        Assert.Equal(4, SessionFiles.Transcript(file).Count);
        Assert.Equal([("g", (string?)null)], GoalEvents(file).Select(e => (Condition(e), Outcome(e))));
    }

    [Fact]
    public async Task CtrlCDuringTheCheck_PausesTheGoal()
    {
        ConsoleTerminal? terminal = null;
        var handler = new ScriptedHandler(Answer("one"), Verdict("met", "never seen"), Answer("two"))
        {
            OnRequest = index =>
            {
                if (index == 1) terminal!.HandleCancelKey();
            }
        };
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("/goal g", "/goal", "/exit"), terminalCreated: t => terminal = t))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(2, handler.Bodies.Count);
        Assert.Contains("◎ goal paused: the goal check was canceled; the goal stays set", StderrLines());
        Assert.Contains("Goal: g", StdoutLines());
        Assert.Equal(2, SessionFiles.Transcript(SessionFiles.Single(Sessions)).Count);
    }

    [Fact]
    public async Task TheSessionTokenCanceledDuringTheCheck_Rethrows()
    {
        using var cts = new CancellationTokenSource();
        var handler = new ScriptedHandler(Answer("one"), Verdict("met", "never seen"))
        {
            OnRequest = index =>
            {
                if (index == 1) cts.Cancel();
            }
        };
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("/goal g", "/exit"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => repl.RunAsync(cts.Token));

        Assert.DoesNotContain("◎ goal paused", _stderr.ToString());
    }

    [Fact]
    public async Task ACanceledOrFailedTurn_PausesTheGoalWithoutACheck()
    {
        ConsoleTerminal? terminal = null;
        var handler = new ScriptedHandler(Answer("never"), null)
        {
            OnRequest = index =>
            {
                if (index == 0) terminal!.HandleCancelKey();
            }
        };
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("/goal g", "try again", "/goal", "/exit"),
            terminalCreated: t => terminal = t))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(2, handler.Bodies.Count);
        var stderr = StderrLines();
        int canceled = Array.IndexOf(stderr, "Turn canceled.");
        Assert.True(canceled >= 0, _stderr.ToString());
        Assert.Equal("◎ goal paused: the turn was canceled; the goal stays set", stderr[canceled + 1]);
        int failed = Array.FindIndex(stderr, line => line.StartsWith("Error: ", StringComparison.Ordinal));
        Assert.True(failed > canceled, _stderr.ToString());
        Assert.Equal("◎ goal paused: the turn failed; the goal stays set", stderr[failed + 1]);
        Assert.Contains("Goal: g", StdoutLines());
    }

    [Fact]
    public async Task TheCheckRunsOnlyAfterStopHooksStopBlocking_AndUserPromptSubmitRunsForTheDirectiveOnly()
    {
        var hook = new List<HookMatcherEntry> { new(Matcher: "*", Hooks: [new HookCommandEntry(Command: "record")]) };
        var executor = new StopOnceHooks();
        var stopsAtRequest = new List<int>();
        var handler = new ScriptedHandler(
            Answer("first"), Answer("linted"), Verdict("not_met", "Show the output."),
            Answer("output shown"), Verdict("met", "Shown."))
        {
            OnRequest = _ => stopsAtRequest.Add(executor.Count("Stop"))
        };
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("/goal lint passes", "/exit"),
            settings: CreateSettings(new HookSettings(UserPromptSubmit: hook, Stop: hook)), hookExecutor: executor))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(5, handler.Bodies.Count);
        Assert.Equal("Run linter", LastUserText(handler.Bodies[1]));
        Assert.True(IsCheck(handler.Bodies[2], "lint passes"));
        Assert.True(IsCheck(handler.Bodies[4], "lint passes"));
        // The first check waits for the second Stop run (which no longer blocks); the second for the continuation's.
        Assert.Equal([0, 1, 2, 2, 3], stopsAtRequest);
        var events = executor.Payloads.Select(p => p.GetProperty("hook_event_name").GetString()).ToList();
        Assert.Equal(["UserPromptSubmit", "Stop", "Stop", "Stop"], events);
        Assert.Equal("lint passes", executor.Payloads[0].GetProperty("prompt").GetString());
    }

    [Fact]
    public async Task InPlanMode_ThePlanOfferFollowsTheAchievedLine()
    {
        var handler = new ScriptedHandler(WritePlan(), Answer("Planned."), Verdict("met", "The plan exists."));
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("/goal write a plan", "n", "/exit"),
            AgentMode.Plan, sharedOutput: true))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(3, handler.Bodies.Count);
        string output = _stdout.ToString();
        int achieved = output.IndexOf("◎ goal achieved after 1 turn", StringComparison.Ordinal);
        int offer = output.IndexOf("Implement in edit mode? [Y/n or type instructions]", StringComparison.Ordinal);
        Assert.True(achieved >= 0 && offer > achieved, output);
    }

    [Fact]
    public async Task AGoalAnsweredAtThePlanOffer_RunsItsDirective()
    {
        var handler = new ScriptedHandler(WritePlan(), Answer("Planned."), Answer("Working on it."), Verdict("met", "Done."));
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("make a plan", "/goal tests pass", "/exit"), AgentMode.Plan))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(4, handler.Bodies.Count);
        // The line follows the offer's question on the same line.
        Assert.Contains("[Y/n or type instructions] Goal set: tests pass\n", _stdout.ToString());
        Assert.Equal(GoalCheck.ContextBlock("tests pass") + "\ntests pass", LastUserText(handler.Bodies[2]));
        Assert.True(IsCheck(handler.Bodies[3], "tests pass"));
    }

    [Fact]
    public async Task WithoutAGoal_NoCheckIsSent_AndNoGoalIsRecorded()
    {
        var handler = new ScriptedHandler(ReadNotes("c1"), Answer("read"), Answer("again"));
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("read notes.txt", "more", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(3, handler.Bodies.Count);
        Assert.Empty(GoalEvents(SessionFiles.Single(Sessions)));
        Assert.DoesNotContain("◎", _stderr.ToString());

        _stdout.GetStringBuilder().Clear();
        Directory.Delete(Sessions, recursive: true);
        var oneShot = new ScriptedHandler(Answer("hi"));
        var (repl2, _) = await CreateOneShotAsync(oneShot, jsonl: true);
        await using (repl2)
        {
            Assert.Equal(0, await repl2.RunOneShotAsync("say hi"));
        }

        Assert.Single(oneShot.Bodies);
        Assert.DoesNotContain(JsonlEvents(), e => Type(e) == "goal");
        Assert.Empty(GoalEvents(SessionFiles.Single(Sessions)));
    }

    [Fact]
    public async Task Resume_RestoresAnActiveGoalWithItsCountersReset()
    {
        var first = new ScriptedHandler(Answer("working"), Verdict("not_met", "r1"), Answer("more"), Answer("garbage"));
        await using (var repl = await CreateReplAsync(first, new ScriptedInput("/goal tests pass", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }
        Assert.Equal(4, first.Bodies.Count);
        var path = SessionFiles.Single(Sessions);
        string id = SessionFiles.IdOf(path);
        var transcript = SessionFiles.Transcript(path);
        Assert.Equal(["/goal tests pass"], Repl.ExtractPromptHistory(transcript));
        Assert.Equal(new Repl.ResumedExchange(null, "more"), Repl.ExtractLastExchange(transcript));

        _stdout.GetStringBuilder().Clear();
        _stderr.GetStringBuilder().Clear();
        var second = new ScriptedHandler(Answer("done"), Verdict("met", "They pass."));
        await using (var repl = await CreateReplAsync(second, new ScriptedInput("/resume " + id, "/goal", "next", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        var stdout = StdoutLines();
        int resumed = Array.FindIndex(stdout, line => line.StartsWith("Resumed session " + id, StringComparison.Ordinal));
        Assert.True(resumed >= 0, _stdout.ToString());
        Assert.Equal("Goal restored: tests pass", stdout[resumed + 1]);
        Assert.Matches($@"^Running for {Elapsed}, 0 turns checked$", stdout[Array.IndexOf(stdout, "Goal: tests pass") + 1]);
        Assert.Equal(2, second.Bodies.Count);
        Assert.True(IsCheck(second.Bodies[1], "tests pass", 1));
        Assert.Contains(StderrLines(), line => Regex.IsMatch(line, $@"^◎ goal achieved after 1 turn \({Elapsed}\): They pass\.$"));
        Assert.Equal("achieved", Outcome(GoalEvents(SessionStore.PathFor(Sessions, id))[^1]));
    }

    [Fact]
    public async Task Resume_OfASessionWithoutAnActiveGoal_ClearsTheGoalInMemory()
    {
        var first = new ScriptedHandler(Answer("nothing to do"), Verdict("impossible", "No."));
        await using (var repl = await CreateReplAsync(first, new ScriptedInput("/goal g", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }
        string id = SessionFiles.IdOf(SessionFiles.Single(Sessions));

        _stdout.GetStringBuilder().Clear();
        var second = new ScriptedHandler(Answer("working"), Answer("garbage"), Answer("hello"));
        await using (var repl = await CreateReplAsync(second, new ScriptedInput("/goal other", "/resume " + id, "/goal", "hi", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.DoesNotContain(StdoutLines(), line => line.StartsWith("Goal restored", StringComparison.Ordinal));
        Assert.Contains("No goal set. Usage: /goal <condition>, /goal clear", StdoutLines());
        Assert.Equal(3, second.Bodies.Count);
        Assert.Equal("hi", LastPrompt(second.Bodies[2]));
    }

    [Fact]
    public async Task Handoff_CarriesTheGoalIntoTheFreshSession()
    {
        var handler = new ScriptedHandler(
            Answer("working"), Verdict("not_met", "Run them."), Answer("more"), Answer("garbage"),
            Answer(Notes),
            Answer("continued"), Verdict("met", "Done."));
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("/goal tests pass", "/handoff", "y", "go on", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(7, handler.Bodies.Count);
        Assert.True(IsCheck(handler.Bodies[6], "tests pass", 2));
        // The fresh session's first user message shows the goal after the handoff block.
        string first = LastUserText(handler.Bodies[5]);
        Assert.StartsWith(FreshTurnPrefix() + "<cn-context kind=\"handoff\">\n", first);
        Assert.EndsWith("\n</cn-context>\n" + GoalCheck.ContextBlock("tests pass") + "\ngo on", first);
        var files = SessionFiles.All(Sessions);
        Assert.Equal(2, files.Count);
        string fresh = files.Single(f => SessionFiles.Events(f, "handoff").Count > 0 && GoalEvents(f).Count > 0 && Outcome(GoalEvents(f)[^1]) == "achieved");
        string old = files.Single(f => f != fresh);
        var lines = SessionFiles.Lines(fresh).ToList();
        int handoff = lines.FindIndex(l => l.TryGetProperty("kind", out var k) && k.GetString() == "handoff");
        Assert.Equal("goal", lines[handoff + 1].GetProperty("kind").GetString());
        Assert.Equal("tests pass", Condition(lines[handoff + 1]));
        // The old session's goal stays set there, and the counters carried over: the first check counts.
        Assert.Equal([("tests pass", (string?)null)], GoalEvents(old).Select(e => (Condition(e), Outcome(e))));
        Assert.Contains(StderrLines(), line => Regex.IsMatch(line, $@"^◎ goal achieved after 2 turns \({Elapsed}\): Done\.$"));
    }

    [Fact]
    public async Task Handoff_ThenAGoalClearedOrReplacedBeforeTheFirstPrompt_CarriesOnlyTheGoalSetWhenItIsSent()
    {
        // Cleared before the fresh session's first prompt: no goal block, and no check.
        var cleared = new ScriptedHandler(
            Answer("working"), Verdict("not_met", "Run them."), Answer("more"), Answer("garbage"),
            Answer(Notes),
            Answer("continued"));
        await using (var repl = await CreateReplAsync(cleared, new ScriptedInput("/goal tests pass", "/handoff", "y", "/goal clear", "go on", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(6, cleared.Bodies.Count);
        string first = LastUserText(cleared.Bodies[5]);
        Assert.StartsWith(FreshTurnPrefix() + "<cn-context kind=\"handoff\">\n", first);
        Assert.EndsWith("\n</cn-context>\ngo on", first);
        Assert.DoesNotContain("kind=\"goal\"", first);

        // Replaced before it: only the new goal's block, once, on its directive.
        Directory.Delete(Sessions, recursive: true);
        var replaced = new ScriptedHandler(
            Answer("working"), Verdict("not_met", "Run them."), Answer("more"), Answer("garbage"),
            Answer(Notes),
            Answer("lint done"), Verdict("met", "Clean."));
        await using (var repl = await CreateReplAsync(replaced, new ScriptedInput("/goal tests pass", "/handoff", "y", "/goal lint is clean", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(7, replaced.Bodies.Count);
        string directive = LastUserText(replaced.Bodies[5]);
        Assert.StartsWith(FreshTurnPrefix() + "<cn-context kind=\"handoff\">\n", directive);
        Assert.EndsWith("\n</cn-context>\n" + GoalCheck.ContextBlock("lint is clean") + "\nlint is clean", directive);
        Assert.Single(Regex.Matches(directive, "<cn-context kind=\"goal\">"));
        Assert.DoesNotContain("tests pass", directive[directive.LastIndexOf("</cn-context>\n<cn-context kind=\"goal\">", StringComparison.Ordinal)..]);
        Assert.True(IsCheck(replaced.Bodies[6], "lint is clean", 1));
    }

    [Fact]
    public async Task AnAcceptedPlansEditTurn_IsChecked()
    {
        var handler = new ScriptedHandler(WritePlan(), Answer("Planned."), Answer("garbage"), Answer("Implemented."), Verdict("met", "It is implemented."));
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("/goal implement a plan", "y", "/exit"), AgentMode.Plan))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(5, handler.Bodies.Count);
        Assert.Contains("◎ goal paused: the goal check gave no verdict; the goal stays set", StderrLines());
        Assert.Equal("Implement the plan.", LastPrompt(handler.Bodies[3]));
        Assert.True(IsCheck(handler.Bodies[4], "implement a plan", 1));
        Assert.Contains(StderrLines(), line => Regex.IsMatch(line, $@"^◎ goal achieved after 1 turn \({Elapsed}\): It is implemented\.$"));
    }

    [Fact]
    public async Task AConditionStartingWithASlash_IsSentVerbatim_AndNeverRunAsACommand()
    {
        var handler = new ScriptedHandler(Answer("ok"), Verdict("met", "fine"), Answer("still here"));
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("/goal /exit when done", "next", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(3, handler.Bodies.Count);
        Assert.Equal(FreshTurnPrefix() + GoalCheck.ContextBlock("/exit when done") + "\n/exit when done",
            LastUserText(handler.Bodies[0]));
        Assert.True(IsCheck(handler.Bodies[1], "/exit when done", 1));
        Assert.Equal("next", LastPrompt(handler.Bodies[2]));
        Assert.DoesNotContain("Available commands:", _stdout.ToString());
        Assert.DoesNotContain("Unknown command", _stdout.ToString());
    }

    [Fact]
    public async Task Resume_ForgetsTheLastAchievedGoal()
    {
        var first = new ScriptedHandler(Answer("hello"));
        await using (var repl = await CreateReplAsync(first, new ScriptedInput("hi", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }
        string id = SessionFiles.IdOf(SessionFiles.Single(Sessions));

        _stdout.GetStringBuilder().Clear();
        var second = new ScriptedHandler(Answer("ok"), Verdict("met", "fine"));
        await using (var repl = await CreateReplAsync(second, new ScriptedInput("/goal g", "/goal", "/resume " + id, "/goal", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        var stdout = StdoutLines();
        int achieved = Array.FindIndex(stdout, line => line.StartsWith("No goal set. Last achieved: g (1 turn, ", StringComparison.Ordinal));
        int usage = Array.IndexOf(stdout, "No goal set. Usage: /goal <condition>, /goal clear");
        Assert.True(achieved >= 0 && usage > achieved, _stdout.ToString());
        Assert.Single(stdout, line => line.StartsWith("No goal set. Last achieved", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ANewGoal_ReplacesTheActiveOne()
    {
        var handler = new ScriptedHandler(Answer("x"), Answer("garbage"), Answer("y"), Verdict("met", "fine"));
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("/goal a", "/goal b", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(4, handler.Bodies.Count);
        Assert.Contains("Goal set: b", StdoutLines());
        Assert.Equal("b", LastPrompt(handler.Bodies[2]));
        Assert.True(IsCheck(handler.Bodies[3], "b", 1));
        Assert.Equal([("a", null), ("b", null), (null, "achieved")],
            GoalEvents(SessionFiles.Single(Sessions)).Select(e => (Condition(e), Outcome(e))));
    }

    [Fact]
    public async Task AUserPromptSubmitHookBlockingTheDirective_SendsNothing_AndLeavesTheGoalSet()
    {
        var hooks = new ScriptedHooks(_ => new HookProcessOutput(2, "", "not now", false, TimeSpan.FromMilliseconds(1)));
        var handler = new ScriptedHandler();
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("/goal tests pass", "/goal", "/exit"),
            settings: CreateSettings(new HookSettings(UserPromptSubmit: RecordHook)), hookExecutor: hooks))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Empty(handler.Bodies);
        Assert.Equal("tests pass", Assert.Single(hooks.Payloads).GetProperty("prompt").GetString());
        Assert.Contains("not now", StderrLines());
        var stdout = StdoutLines();
        Assert.Contains("Goal set: tests pass", stdout);
        Assert.Equal("Last check: none yet", stdout[Array.IndexOf(stdout, "Goal: tests pass") + 2]);
        Assert.Equal([("tests pass", (string?)null)], GoalEvents(SessionFiles.Single(Sessions)).Select(e => (Condition(e), Outcome(e))));
    }

    [Fact]
    public async Task OneShot_RunsTheGoalToItsEnd_AndDeliversTheLastTurnsAnswer()
    {
        var handler = new ScriptedHandler(Answer("first"), Verdict("not_met", "Not yet."), Answer("second"), Verdict("met", "Yes."));
        var hooks = new ScriptedHooks(_ => new HookProcessOutput(0, "{}", "", false, TimeSpan.FromMilliseconds(1)));
        var (repl, _) = await CreateOneShotAsync(handler, settings: CreateSettings(new HookSettings(UserPromptSubmit: RecordHook)),
            hookExecutor: hooks);
        await using (repl)
        {
            Assert.Equal(0, await repl.RunOneShotAsync("/GOAL say second"));
        }

        Assert.Equal(4, handler.Bodies.Count);
        Assert.Equal("second\n", _stdout.ToString());
        string goalBlock = GoalCheck.ContextBlock("say second");
        Assert.Equal(FreshTurnPrefix() + goalBlock + "\nsay second", LastUserText(handler.Bodies[0]));
        Assert.True(IsCheck(handler.Bodies[1], "say second", 1));
        Assert.Equal(goalBlock + "\nThe goal is not met yet: Not yet.", LastUserText(handler.Bodies[2]));
        Assert.True(IsCheck(handler.Bodies[3], "say second", 2));
        // UserPromptSubmit ran once, for the condition, not for "/GOAL …" or the continuation.
        var prompt = Assert.Single(hooks.Payloads);
        Assert.Equal("UserPromptSubmit", prompt.GetProperty("hook_event_name").GetString());
        Assert.Equal("say second", prompt.GetProperty("prompt").GetString());
        Assert.Contains(StderrLines(), line => Regex.IsMatch(line, $@"^◎ goal not met \(turn 1, {Elapsed}\): Not yet\.$"));
        Assert.Contains(StderrLines(), line => Regex.IsMatch(line, $@"^◎ goal achieved after 2 turns \({Elapsed}\): Yes\.$"));
        Assert.Equal("achieved", Outcome(GoalEvents(SessionFiles.Single(Sessions))[^1]));
    }

    [Theory]
    [InlineData("impossible", "◎ goal impossible after 1 turn")]
    [InlineData("garbage", "◎ goal paused: the goal check gave no verdict; the goal stays set")]
    public async Task OneShot_AnImpossibleOrPausedGoal_Exits1WithoutAnAnswer(string verdict, string line)
    {
        var handler = new ScriptedHandler(Answer("answer"), verdict == "garbage" ? Answer("garbage") : Verdict(verdict, "No."));
        var (repl, _) = await CreateOneShotAsync(handler);
        await using (repl)
        {
            Assert.Equal(1, await repl.RunOneShotAsync("/goal g"));
        }

        Assert.Equal(2, handler.Bodies.Count);
        Assert.Equal("", _stdout.ToString());
        Assert.Contains(StderrLines(), l => l.StartsWith(line, StringComparison.Ordinal));
    }

    [Fact]
    public async Task OneShot_AFailedTurnWithAGoal_PausesAndExits1()
    {
        var handler = new ScriptedHandler([null]);
        var (repl, _) = await CreateOneShotAsync(handler, jsonl: true);
        await using (repl)
        {
            Assert.Equal(1, await repl.RunOneShotAsync("/goal g"));
        }

        Assert.Single(handler.Bodies);
        Assert.Contains("◎ goal paused: the turn failed; the goal stays set", StderrLines());
        var last = JsonlEvents()[^1];
        Assert.Equal("error", Type(last));
        Assert.Contains("bad request", last.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("/goal")]
    [InlineData("/goal   ")]
    [InlineData("/Goal clear")]
    [InlineData("/goal STOP")]
    public async Task OneShot_AGoalWithoutACondition_IsAUsageError_BeforeTheStreamStarts(string prompt)
    {
        var handler = new ScriptedHandler();
        var (repl, _) = await CreateOneShotAsync(handler, jsonl: true);
        await using (repl)
        {
            Assert.Equal(2, await repl.RunOneShotAsync(prompt));
        }

        Assert.Empty(handler.Bodies);
        Assert.Equal("", _stdout.ToString());
        Assert.Contains("Usage: codeninja -p \"/goal <condition>\"", StderrLines());
        Assert.Empty(SessionFiles.All(Sessions));
    }

    [Fact]
    public async Task OneShot_ATooLongCondition_IsAUsageError_BeforeTheStreamStarts()
    {
        var handler = new ScriptedHandler();
        var (repl, _) = await CreateOneShotAsync(handler, jsonl: true);
        await using (repl)
        {
            Assert.Equal(2, await repl.RunOneShotAsync("/goal " + new string('x', 4001)));
        }

        Assert.Empty(handler.Bodies);
        Assert.Equal("", _stdout.ToString());
        Assert.Contains("Goal condition too long: 4001 characters (limit 4000).", StderrLines());
    }

    [Fact]
    public async Task OneShot_OtherSlashPrompts_AreSentAsTyped()
    {
        var handler = new ScriptedHandler(Answer("ok"));
        var (repl, _) = await CreateOneShotAsync(handler);
        await using (repl)
        {
            Assert.Equal(0, await repl.RunOneShotAsync("/goals are nice"));
        }

        Assert.Single(handler.Bodies);
        Assert.Equal("/goals are nice", LastPrompt(handler.Bodies[0]));
    }

    [Fact]
    public async Task Jsonl_WritesAGoalEventPerCheck_AfterTheTurnsEventsAndTheChecksUsage()
    {
        var handler = new ScriptedHandler(
            ReadNotes("c1"), Answer("first"), Verdict("not_met", "Count them."),
            Answer("second"), Verdict("met", "Counted."));
        var (repl, _) = await CreateOneShotAsync(handler, jsonl: true);
        await using (repl)
        {
            Assert.Equal(0, await repl.RunOneShotAsync("/goal count"));
        }

        var events = JsonlEvents();
        Assert.Equal(
            ["start", "usage", "assistant", "toolCall", "toolResult", "usage", "assistant", "usage", "goal", "usage", "assistant", "usage", "goal", "result"],
            events.Select(Type));
        Assert.Equal(["turn", "turn", "goal", "turn", "goal"],
            events.Where(e => Type(e) == "usage").Select(e => e.GetProperty("purpose").GetString()));
        var goals = events.Where(e => Type(e) == "goal").ToList();
        Assert.Equal("notMet", goals[0].GetProperty("verdict").GetString());
        Assert.Equal("Count them.", goals[0].GetProperty("reason").GetString());
        Assert.Equal(1, goals[0].GetProperty("turns").GetInt32());
        Assert.Equal("met", goals[1].GetProperty("verdict").GetString());
        Assert.Equal(2, goals[1].GetProperty("turns").GetInt32());
        Assert.Equal("second", events[^1].GetProperty("text").GetString());
    }

    [Theory]
    [InlineData("impossible", "goal impossible: No such file.", 1)]
    [InlineData("impossible without a reason", "goal impossible", 1)]
    [InlineData("garbage", "goal paused: the goal check gave no verdict", 0)]
    [InlineData("failed", "goal paused: the goal check failed: ", 0)]
    public async Task Jsonl_AnImpossibleOrPausedGoal_EndsWithAnError(string check, string message, int goalEvents)
    {
        string[]? response = check switch
        {
            "impossible" => Verdict("impossible", "No such file."),
            "impossible without a reason" => Verdict("impossible", ""),
            "garbage" => Answer("garbage"),
            _ => null
        };
        var handler = new ScriptedHandler(Answer("answer"), response);
        var (repl, _) = await CreateOneShotAsync(handler, jsonl: true);
        await using (repl)
        {
            Assert.Equal(1, await repl.RunOneShotAsync("/goal g"));
        }

        var events = JsonlEvents();
        Assert.Equal(goalEvents, events.Count(e => Type(e) == "goal"));
        Assert.Equal("error", Type(events[^1]));
        string actual = events[^1].GetProperty("message").GetString()!;
        if (check == "failed")
        {
            // The provider's error follows the prefix.
            Assert.StartsWith(message, actual);
            Assert.Contains("bad request", actual);
        }
        else
        {
            Assert.Equal(message, actual);
        }
        Assert.False(events[^1].GetProperty("canceled").GetBoolean());
    }

    [Fact]
    public async Task OneShot_OverflowInReadOnlyCheckPausesWithoutEchoingTheRejectedBody()
    {
        var handler = new ScriptedHandler(Answer("answer"), null) { RejectBody = "context_length_exceeded: body-private" };
        var (repl, _) = await CreateOneShotAsync(handler, jsonl: true);
        await using (repl)
        {
            Assert.Equal(1, await repl.RunOneShotAsync("/goal g"));
        }

        Assert.Equal(2, handler.Bodies.Count);
        Assert.Contains("context_length_exceeded", JsonlEvents()[^1].GetProperty("message").GetString());
        Assert.DoesNotContain("body-private", _stdout.ToString());
        Assert.DoesNotContain("body-private", _stderr.ToString());
    }

    [Fact]
    public async Task OneShot_ATooLongTurnAtMaxHandoffs_PausesTheGoal()
    {
        var handler = new ScriptedHandler([null]) { RejectBody = TooLong };
        var settings = CreateSettings(contextWindow: 1000, context: new ContextSettings(MaxHandoffs: 0));
        var (repl, _) = await CreateOneShotAsync(handler, settings: settings);
        await using (repl)
        {
            Assert.Equal(1, await repl.RunOneShotAsync("/goal g"));
        }

        Assert.Single(handler.Bodies);
        var stderr = StderrLines();
        int limit = Array.IndexOf(stderr, "Error: the run reached context.maxHandoffs (0) and cannot hand off again");
        Assert.True(limit >= 0, _stderr.ToString());
        Assert.Equal("◎ goal paused: the turn failed; the goal stays set", stderr[limit + 1]);
    }

    [Theory]
    [InlineData("met", 0)]
    [InlineData("impossible", 1)]
    public async Task OneShot_ResumingASessionWithAnActiveGoal_ChecksThePromptsTurn(string verdict, int exitCode)
    {
        var first = new ScriptedHandler(Answer("working"), Answer("garbage"));
        await using (var interactive = await CreateReplAsync(first, new ScriptedInput("/goal tests pass", "/exit")))
        {
            Assert.Equal(0, await interactive.RunAsync());
        }
        string id = SessionFiles.IdOf(SessionFiles.Single(Sessions));

        _stdout.GetStringBuilder().Clear();
        _stderr.GetStringBuilder().Clear();
        var handler = new ScriptedHandler(Answer("done"), Verdict(verdict, "Checked."));
        var (repl, _) = await CreateOneShotAsync(handler);
        await using (repl)
        {
            Assert.True(await repl.ResumeAsync(id, null, AgentMode.Edit));
            Assert.Equal(exitCode, await repl.RunOneShotAsync("go on"));
        }

        Assert.Equal(2, handler.Bodies.Count);
        Assert.Equal("go on", LastPrompt(handler.Bodies[0]));
        Assert.True(IsCheck(handler.Bodies[1], "tests pass", 1));
        Assert.Equal(exitCode == 0 ? "done\n" : "", _stdout.ToString());
        Assert.Equal(verdict == "met" ? "achieved" : "impossible", Outcome(GoalEvents(SessionStore.PathFor(Sessions, id))[^1]));
    }

    [Fact]
    public async Task Jsonl_CtrlCDuringTheCheck_EndsWithACanceledError()
    {
        OneShotTerminal? terminal = null;
        var handler = new ScriptedHandler(Answer("answer"), Verdict("met", "never"))
        {
            OnRequest = index =>
            {
                if (index == 1) terminal!.HandleCancelKey();
            }
        };
        var (repl, created) = await CreateOneShotAsync(handler, jsonl: true);
        terminal = created;
        await using (repl)
        {
            Assert.Equal(1, await repl.RunOneShotAsync("/goal g"));
        }

        var last = JsonlEvents()[^1];
        Assert.Equal("goal paused: the goal check was canceled", last.GetProperty("message").GetString());
        Assert.True(last.GetProperty("canceled").GetBoolean());
    }

    [Fact]
    public async Task OneShot_AnAutomaticHandoff_CarriesTheGoal_AndTheContinueTurnIsChecked()
    {
        var handler = new ScriptedHandler(
            ReadNotes("c1", 100), ReadNotes("c2", 900),
            [Content(Notes), Usage(920)],
            [Content("Done."), Usage(150)],
            Verdict("met", "Finished."));
        var settings = CreateSettings(contextWindow: 1000, context: new ContextSettings(HandoffPercent: 50));
        var (repl, _) = await CreateOneShotAsync(handler, settings: settings);
        await using (repl)
        {
            Assert.Equal(0, await repl.RunOneShotAsync("/goal read the notes"));
        }

        Assert.Equal(5, handler.Bodies.Count);
        Assert.Equal("Done.\n", _stdout.ToString());
        Assert.True(IsCheck(handler.Bodies[4], "read the notes", 1));
        // The continue turn's user message shows the goal after the handoff block.
        string continued = LastUserText(handler.Bodies[3]);
        Assert.Contains("\n</cn-context>\n" + GoalCheck.ContextBlock("read the notes") + "\n", continued);
        Assert.EndsWith("\n" + Handoff.ContinuePrompt, continued);
        string fresh = SessionFiles.All(Sessions).Single(f => GoalEvents(f).Count == 2);
        var lines = SessionFiles.Lines(fresh).ToList();
        int handoff = lines.FindIndex(l => l.TryGetProperty("kind", out var k) && k.GetString() == "handoff");
        Assert.Equal("read the notes", Condition(lines[handoff + 1]));
        Assert.Equal("achieved", Outcome(GoalEvents(fresh)[^1]));
        Assert.Contains(StderrLines(), line => Regex.IsMatch(line, $@"^◎ goal achieved after 1 turn \({Elapsed}\): Finished\.$"));
    }
}
