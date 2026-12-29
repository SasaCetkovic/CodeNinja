using System.Text.Json;
using System.Threading.Channels;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Decisions;
using CodeNinja.Hooks;
using CodeNinja.Providers;
using CodeNinja.Tests.Search;
using CodeNinja.Tests.Session;
using CodeNinja.Tools;
using static CodeNinja.Tests.Cli.ScriptedProvider;

namespace CodeNinja.Tests.Cli;

/// <summary>Real REPL, Agent calls and relay; fake tmux and Agy. Each test drives the hooks from outside the tmux callback:
/// PreInvocation signals startup, then waits for the child to join the chat.</summary>
public sealed class ReplInteractiveAgyTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private const string AgyPath = "/fake/bin/agy";
    private const string TaskText = "explain the map";
    private readonly string _root = Directory.CreateTempSubdirectory("cn-agy-i-").FullName;
    private readonly string _conversation = Guid.NewGuid().ToString("D");
    private readonly InteractiveTmux _tmux = new();
    private readonly Channel<(string[] Split, string Pane)> _opened = Channel.CreateUnbounded<(string[], string)>();

    private string Project => Path.Combine(_root, "project");
    private string Sessions => Path.Combine(_root, "sessions");
    private string ChildFile => Assert.Single(Directory.GetFiles(Sessions, "*.1.jsonl"));
    private string Transcript => Path.Combine(_root, _conversation, ".system_generated", "logs", "transcript_full.jsonl");

    public ReplInteractiveAgyTests()
    {
        Directory.CreateDirectory(Project);
        Directory.CreateDirectory(Path.GetDirectoryName(Transcript)!);
        _tmux.Screen = _ => "? for shortcuts   plan · Gemini Neon · xhigh";
        _tmux.OnCommand = (args, _, opened) =>
        {
            if (opened is not null && args.Contains(AgyPath)) _opened.Writer.TryWrite((args, opened));
        };
    }

    public void Dispose() => Directory.Delete(_root, true);

    private static string Agent() => Call("Agent", new { description = "ask agy", prompt = TaskText, model = "agy" }, "spawn");
    private static string Mention() => Call("ChatPost", new { text = "check the tests", mentions = new[] { "agent-1" } }, "ping");

    private Task<Repl> CreateAsync(
        ScriptedProvider parent,
        TimeProvider? time = null,
        string? printRunner = null,
        bool defaultRunner = false,
        IHookProcessExecutor? stop = null,
        IDecisionEngine? engine = null,
        ConsoleTerminal? interactiveTerminal = null)
    {
        var settings = new Settings(
            DefaultProfile: "parent",
            Profiles: [new("parent", Model: "parent-model", Endpoint: "https://example.com/v1", ApiKey: "key", PromptVariant: "glm"), TestProfiles.Shipped("agy")],
            Jev: new JevSettings(ApiKey: "", Enabled: engine is not null),
            Hooks: stop is null ? null : new HookSettings(SubagentStop: [new("*", [new(Command: "stop")])], MaxStopContinuations: 1),
            Tmux: new TmuxSettings(true),
            Agents: new AgentsSettings(
                Runners: defaultRunner ? new Dictionary<string, string> { ["*"] = "agy" } : null,
                Agy: new AgyRunnerSettings(Interactive: true, IdleMinutes: 1)));
        ITerminal terminal = printRunner is null
            ? interactiveTerminal ?? new ConsoleTerminal(new StringReader("delegate it\n"), TextWriter.Null, TextWriter.Null, onExit: _ => { }, width: 200)
            : new OneShotTerminal(TextWriter.Null, TextWriter.Null);
        return TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("parent"), terminal, new ReplOptions
        {
            SessionClientFactory = (profile, ids) => new ChatCompletionsClient(new HttpClient(parent, disposeHandler: false), profile, sessionCallIds: ids),
            SessionFolder = Sessions, ProfileName = "parent", UserHomeOverride = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName,
            XdgConfigHomeOverride = Path.Combine(_root, "config"), InteractiveTime = time,
            ResolveExecutable = name => name switch { "tmux" => Path.Combine(_root, "tmux"), "agy" => printRunner ?? AgyPath, _ => null },
            HookExecutor = stop, DecisionEngine = engine,
            TmuxRunner = _tmux,
            TmuxEnvironment = name => name switch { "TMUX" => "/tmp/tmux-1/default,1,0", "TMUX_PANE" => "%0", _ => null }
        });
    }

    [PlatformFact(Needs.Unix)]
    public async Task Agent_StartsWithTheTask_AnswersChatForTheRootOnly_AndReturnsTheTranscriptAnswer()
    {
        var parent = new ScriptedProvider(Agent(), Text("done"));
        Agy agy;
        string? nested, reply;
        await using (var repl = await CreateAsync(parent))
        {
            var running = repl.RunAsync();
            agy = await StartAsync();
            var read = new { toolCall = new { name = "run_command", args = new { CommandLine = "codeninja-chat read" } } };
            nested = await HookAsync(agy, "PreToolUse", read, nested: true);
            reply = await HookAsync(agy, "PreToolUse", read);
            await StopAsync(agy, "answer");
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Equal(Project, Argument(agy.Split, "-c"));
        Assert.Contains("--no-server", agy.Split);
        Assert.DoesNotContain("--conversation", agy.Split);
        Assert.DoesNotContain("-p", agy.Split);
        Assert.Contains(TaskText, agy.Prompt);
        Assert.Empty(_tmux.Named("load-buffer"));
        Assert.Empty(_tmux.Named("paste-buffer"));
        Assert.Null(nested);
        Assert.NotNull(reply);
        var denial = JsonElement.Parse(reply);
        Assert.Equal("deny", denial.GetProperty("decision").GetString());
        Assert.Contains("agent-1 (you, running): ask agy", denial.GetProperty("reason").GetString());
        Assert.Equal("answer", ToolResult(parent.Requests[1], "spawn"));
        Assert.Equal([TaskText, "answer"], SessionFiles.Transcript(ChildFile).Select(m => m.Text));
        Assert.False(_tmux.IsOpen(agy.Pane));
        Assert.False(Directory.Exists(agy.Folder));
        Assert.False(Directory.Exists(Path.GetDirectoryName(agy.Socket)));
    }

    [PlatformFact(Needs.Unix)]
    public async Task Mention_PastesTheWakeIntoTheOpenPane_AndRecordsTheNewAnswer()
    {
        string? loaded = null;
        var pasted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _tmux.OnCommand += (args, input, _) =>
        {
            if (args[0] == "load-buffer") loaded = input;
            if (args[0] == "paste-buffer") pasted.TrySetResult(loaded!);
        };
        var untyped = Call("Agent", new { description = "ask agy", prompt = TaskText }, "spawn");
        var parent = new ScriptedProvider(untyped, Mention(), Text("done"));
        Agy agy;
        string wake;
        await using (var repl = await CreateAsync(parent, defaultRunner: true))
        {
            var running = repl.RunAsync();
            agy = await StartAsync();
            await StopAsync(agy, "first answer");
            wake = await pasted.Task.WaitAsync(Wait);
            await PreInvocationAsync(agy, wake, 3);
            await StopAsync(agy, "wake answer", 3);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Single(_tmux.Named("split-window"), args => args.Contains(AgyPath));
        Assert.Equal(agy.Pane, Argument(Assert.Single(_tmux.Named("paste-buffer")), "-t"));
        Assert.StartsWith(Repl.WakePrompt, wake);
        Assert.Contains("check the tests", wake);
        Assert.Equal([TaskText, "first answer", wake, "wake answer"], SessionFiles.Transcript(ChildFile).Select(m => m.Text));
    }

    [PlatformFact(Needs.Unix)]
    public async Task AfterIdleTimeout_MentionReopensTheConversationWithTheWakeAndTheSameHookFolder()
    {
        var time = new ManualTimeProvider();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parent = new ScriptedProvider(async (round, _, token) =>
        {
            if (round == 1) return Agent();
            if (round != 2) return Text("done");
            // Receiving the Agent result means the child is idle and its timer is armed.
            time.Advance(TimeSpan.FromMinutes(1));
            await closed.Task.WaitAsync(Wait, token);
            return Mention();
        });
        Agy first, resumed;
        await using (var repl = await CreateAsync(parent, time))
        {
            var running = repl.RunAsync();
            first = await StartAsync();
            _tmux.OnCommand += (_, _, _) => { if (!_tmux.IsOpen(first.Pane)) closed.TrySetResult(); };
            await StopAsync(first, "first answer");
            resumed = await StartAsync(3);
            await StopAsync(resumed, "resumed answer", 3);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.NotEqual(first.Pane, resumed.Pane);
        Assert.Equal(_conversation, Argument(resumed.Split, "--conversation"));
        Assert.Equal(first.Folder, resumed.Folder);
        Assert.Contains(Repl.WakePrompt, resumed.Prompt);
        Assert.DoesNotContain("check the tests", resumed.Prompt);
        Assert.Contains("# Session chat", first.Context);
        Assert.DoesNotContain("# Session chat", resumed.Context);
        Assert.Contains("check the tests", resumed.Context);
        Assert.Empty(_tmux.Named("paste-buffer"));
        Assert.Equal("resumed answer", SessionFiles.Transcript(ChildFile).Last().Text);
        Assert.False(_tmux.IsOpen(resumed.Pane));
        Assert.False(Directory.Exists(resumed.Folder));
    }

    [PlatformFact(Needs.Unix)]
    public async Task Wake_WaitsForTheQuestionToCloseBeforePastingOrSendingEnter()
    {
        var parent = new ScriptedProvider(Agent(), Mention(), Text("done"));
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pasted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var repl = await CreateAsync(parent);
        var running = repl.RunAsync();
        var agy = await StartAsync();
        _tmux.Screen = _ =>
        {
            captured.TrySetResult();
            return "Question 1/1: Pick a color\n> 1. red\n  2. blue\n↑/↓ Navigate · enter Select · esc Skip\nesc to cancel   plan · Gemini Neon · xhigh · ⚑ 1 needs you · alt+[ agents";
        };
        _tmux.OnCommand += (args, input, _) =>
        {
            if (args[0] == "load-buffer") pasted.TrySetResult(input!);
        };
        await StopAsync(agy, "first answer");
        await captured.Task.WaitAsync(Wait);
        Assert.Empty(_tmux.Named("load-buffer"));
        Assert.DoesNotContain(_tmux.To(agy.Pane), args => args.Contains("Enter"));
        _tmux.Screen = _ => "? for shortcuts   plan · Gemini Neon · xhigh";
        var wake = await pasted.Task.WaitAsync(Wait);
        await PreInvocationAsync(agy, wake, 3);
        await StopAsync(agy, "wake answer", 3);
        Assert.Equal(0, await running.WaitAsync(Wait));
        Assert.Contains("check the tests", wake);
    }

    [PlatformFact(Needs.Unix)]
    public async Task FailedReopen_PreservesUnreadChatForTheNextMention()
    {
        var retry = Call("ChatPost", new { text = "try again", mentions = new[] { "agent-1" } }, "retry");
        var parent = new ScriptedProvider(Agent(), Mention(), retry, Text("done"));
        await using var repl = await CreateAsync(parent);
        var running = repl.RunAsync();
        var agy = await StartAsync();
        var attempts = 0;
        _tmux.Answer = args =>
        {
            // tmux 3.8a reports a missing pane with an empty line and exit code 0.
            if (args[0] == "display-message" && args.Contains(agy.Pane)) return TmuxResult.Success("\n");
            if (args[0] == "split-window" && args.Contains("--conversation") && ++attempts == 1) return TmuxResult.Failure("pane unavailable");
            return null;
        };
        await StopAsync(agy, "first answer");
        var resumed = await StartAsync(3);
        await StopAsync(resumed, "second answer", 3);
        Assert.Equal(0, await running.WaitAsync(Wait));
        Assert.Equal(2, attempts);
        Assert.Contains("check the tests", resumed.Context);
        Assert.Contains("try again", resumed.Context);
    }

    private sealed class ContinueOnce : IHookProcessExecutor
    {
        private int _calls;

        public Task<HookProcessOutput> ExecuteAsync(
            string command,
            string cwd,
            string stdinPayload,
            int? timeoutSeconds,
            CancellationToken cancellationToken = default)
        {
            var answer = ++_calls == 1 ? """{"decision":"block","reason":"finish"}""" : "{}";
            return Task.FromResult(new HookProcessOutput(0, answer, "", false, TimeSpan.Zero));
        }
    }

    [PlatformFact(Needs.Unix)]
    public async Task ContinuedStop_UsesNewStepsEvenWhenInvocationNumbersKeepIncreasing()
    {
        var parent = new ScriptedProvider(Agent(), Text("done"));
        await using (var repl = await CreateAsync(parent, stop: new ContinueOnce()))
        {
            var running = repl.RunAsync();
            var agy = await StartAsync();
            var reply = await StopAsync(agy, "draft");
            Assert.Equal("continue", JsonElement.Parse(reply!).GetProperty("decision").GetString());
            await PreInvocationAsync(agy, TaskText, 3, invocationNum: 2);
            await StopAsync(agy, "final", 3);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Equal("final", ToolResult(parent.Requests[1], "spawn"));
        Assert.Equal([TaskText, "draft", "finish", "final"], SessionFiles.Transcript(ChildFile).Select(m => m.Text));
    }

    [PlatformFact(Needs.Unix)]
    public async Task CtrlCDuringDialogKeys_DoesNotReportATmuxFailureOrPromptForInput()
    {
        using var errors = new StringWriter();
        var terminal = new ConsoleTerminal(new StringReader("delegate it\n"), TextWriter.Null, errors, onExit: _ => { }, width: 200);
        var answers = new Dictionary<string, DecisionAnswer> { ["option"] = new("choice", Choice: "No, exit", Confidence: 0.99) };
        var engine = RecordingDecisionEngine.Answering(new DecisionResult("jev", answers, TestJson.ToElement(answers)));
        _tmux.Screen = _ => AgyDialogScreenTests.Trust;
        _tmux.Answer = args =>
        {
            if (args is not ["send-keys", .., "Enter"]) return null;
            terminal.HandleCancelKey();
            throw new OperationCanceledException();
        };
        await using (var repl = await CreateAsync(new ScriptedProvider(Agent()), engine: engine, interactiveTerminal: terminal))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        Assert.Contains("Agent 1: canceled", errors.ToString());
        Assert.DoesNotContain("answer Antigravity CLI's dialog", errors.ToString());
        Assert.DoesNotContain(SessionFiles.Lines(Path.ChangeExtension(ChildFile, "log.jsonl")), line => line.GetProperty("kind").GetString() == "tmux");
    }

    [PlatformFact(Needs.Unix)]
    public Task CtrlCDuringWakePaneCheck_DoesNotLogReopenFailed() => CancelWakeAsync("display-message");

    [PlatformFact(Needs.Unix)]
    public Task CtrlCDuringWakeCapture_DoesNotPrintAWaitStatus() => CancelWakeAsync("capture-pane");

    [PlatformFact(Needs.Unix)]
    public Task CtrlCDuringWakeReopen_DoesNotLogReopenFailed() => CancelWakeAsync("split-window");

    private async Task CancelWakeAsync(string command)
    {
        using var errors = new StringWriter();
        var terminal = new ConsoleTerminal(new StringReader("delegate it\n"), TextWriter.Null, errors, onExit: _ => { }, width: 200);
        var parent = new ScriptedProvider(Agent(), Mention(), Text("done"));
        await using (var repl = await CreateAsync(parent, interactiveTerminal: terminal))
        {
            var running = repl.RunAsync();
            var agy = await StartAsync();
            _tmux.Answer = args =>
            {
                if (command == "split-window" && args[0] == "display-message" && args.Contains(agy.Pane)) return TmuxResult.Success("\n");
                if (args[0] != command || !(args.Contains(agy.Pane) || args.Contains("--conversation"))) return null;
                terminal.HandleCancelKey();
                throw new OperationCanceledException();
            };
            await StopAsync(agy, "first answer");
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Contains("Agent 1: canceled", errors.ToString());
        Assert.DoesNotContain("waiting for Antigravity CLI", errors.ToString());
        Assert.DoesNotContain(SessionFiles.Lines(Path.ChangeExtension(SessionFiles.Single(Sessions), "log.jsonl")),
            line => line.TryGetProperty("event", out var name) && name.GetString() == "reopenFailed");
    }

    [PlatformFact(Needs.Unix)]
    public async Task ManuallyAnsweredTrust_CancelsPendingDecisionAndLetsPreInvocationRun()
    {
        var asking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new RecordingDecisionEngine(async (_, _, token) =>
        {
            asking.TrySetResult();
            using var registration = token.Register(() => canceled.TrySetResult());
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        });
        _tmux.Screen = _ => AgyDialogScreenTests.Trust;
        var parent = new ScriptedProvider(Agent(), Text("done"));
        await using var repl = await CreateAsync(parent, engine: engine);
        var running = repl.RunAsync();
        await asking.Task.WaitAsync(Wait);
        var agy = await StartAsync();
        await canceled.Task.WaitAsync(Wait);
        await StopAsync(agy, "answer");
        Assert.Equal(0, await running.WaitAsync(Wait));
        Assert.DoesNotContain(_tmux.To(agy.Pane), args => args.Contains("Enter"));
        Assert.Equal("answer", ToolResult(parent.Requests[1], "spawn"));
    }

    [PlatformFact(Needs.Unix)]
    public async Task Stop_WithoutACurrentAnswer_DoesNotReturnHistoryOrToolOutput()
    {
        var parent = new ScriptedProvider(Agent(), Text("done"));
        await using var repl = await CreateAsync(parent);
        var running = repl.RunAsync();
        var agy = await StartAsync(3);
        File.WriteAllText(Transcript, """
            {"step_index":1,"source":"MODEL","type":"PLANNER_RESPONSE","status":"DONE","content":"stale"}
            {"step_index":3,"source":"MODEL","type":"RUN_COMMAND","status":"DONE","content":"tool"}
            {"step_index":4,"source":"MODEL","type":"PLANNER_RESPONSE","status":"ERROR","content":"partial"}
            """);
        await HookAsync(agy, "Stop", new { terminationReason = "NO_TOOL_CALL" });
        Assert.Equal(0, await running.WaitAsync(Wait));
        Assert.Contains("agy: no final answer", ToolResult(parent.Requests[1], "spawn"));
    }

    [PlatformFact(Needs.Unix)]
    public async Task FailedTurn_ReportsTheErrorWithoutWaitingForATranscript()
    {
        var parent = new ScriptedProvider(Agent(), Text("done"));
        await using var repl = await CreateAsync(parent);
        var running = repl.RunAsync();
        var agy = await StartAsync();
        await HookAsync(agy, "Stop", new { terminationReason = "ERROR", error = "model unavailable" });
        Assert.Equal(0, await running.WaitAsync(Wait));
        Assert.Contains("agy: model unavailable", ToolResult(parent.Requests[1], "spawn"));
    }

    [Fact]
    public async Task OneShot_StillUsesPrintMode()
    {
        string runner = TestScripts.WriteExecutable(Path.Combine(_root, "fake-agy"), """
            #!/usr/bin/env bash
            [ "$1" = -p ] || exit 1
            echo '{"event":"result","result":{"conversation_id":"c1","status":"SUCCESS","response":"printed"}}'
            """);
        var parent = new ScriptedProvider(Agent(), Text("done"));
        await using (var repl = await CreateAsync(parent, printRunner: runner))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go").WaitAsync(Wait));
        }

        Assert.Equal("printed", ToolResult(parent.Requests[1], "spawn"));
        Assert.DoesNotContain(_tmux.Named("split-window"), args => args.Contains(runner));
        var log = SessionFiles.Lines(Path.ChangeExtension(SessionFiles.Single(Sessions), "log.jsonl"));
        Assert.Contains(log, line => line.GetProperty("kind").GetString() == "startup-note" &&
            line.GetProperty("message").GetString() is { } message && message.Contains("agents.agy.interactive") && message.Contains("one-shot"));
    }

    private sealed record Agy(string[] Split, string Pane, string Socket, string Token)
    {
        public string Context { get; init; } = "";
        public string Folder => Argument(Split, "--add-dir");
        public string Prompt => Argument(Split, "-i");
    }

    private static string Argument(string[] args, string name)
    {
        Assert.Contains(name, args);
        return args[Array.IndexOf(args, name) + 1];
    }

    private async Task<Agy> StartAsync(int step = 1)
    {
        var (split, pane) = await _opened.Reader.ReadAsync().AsTask().WaitAsync(Wait);
        string path = Path.Combine(Argument(split, "--add-dir"), ".agents", "hooks.json");
        var hooks = JsonElement.Parse(File.ReadAllText(path)).EnumerateObject().First().Value;
        string command = hooks.GetProperty("PreInvocation")[0].GetProperty("command").GetString()!;
        string[] words = [.. BashReadOnlyCheck.Tokenize(command)!];
        var agy = new Agy(split, pane, Argument(words, "--socket"), Argument(words, "--token"));
        var response = await PreInvocationAsync(agy, agy.Prompt, step);
        var context = JsonElement.Parse(response!).GetProperty("injectSteps")[0].GetProperty("systemMessage").GetProperty("systemMessage").GetString();
        return agy with { Context = context! };
    }

    private Task<string?> PreInvocationAsync(Agy agy, string prompt, int step, int invocationNum = 0) =>
        HookAsync(agy, "PreInvocation", new { invocationNum, initialNumSteps = step, lastUserInput = prompt });

    private Task<string?> StopAsync(Agy agy, string answer, int step = 1)
    {
        File.AppendAllText(Transcript, TestJson.Serialize(new { step_index = step, source = "MODEL", type = "PLANNER_RESPONSE", status = "DONE", content = answer }) + "\n");
        return HookAsync(agy, "Stop", new { terminationReason = "NO_TOOL_CALL" });
    }

    private Task<string?> HookAsync(Agy agy, string name, object fields, bool nested = false)
    {
        var hook = new Dictionary<string, object>
        {
            ["hookEventName"] = name, ["conversationId"] = _conversation,
            ["rootConversationId"] = nested ? Guid.NewGuid().ToString("D") : _conversation, ["transcriptPath"] = Transcript
        };
        foreach (var field in TestJson.ToElement(fields).EnumerateObject()) hook[field.Name] = field.Value;
        return InteractiveRelayCommand.ExchangeAsync(agy.Socket, agy.Token, TestJson.Serialize(hook), CancellationToken.None).WaitAsync(Wait);
    }
}
