using System.Collections.Concurrent;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Decisions;
using CodeNinja.Hooks;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tests.Search;
using CodeNinja.Tests.Session;
using CodeNinja.Utilities;
using static CodeNinja.Tests.Cli.ScriptedProvider;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// Interactive claude children (<c>agents.claude.interactive</c>) through real <c>Agent</c> calls in the interactive REPL,
/// with a fake tmux (<see cref="InteractiveTmux"/>) and Claude Code played by hook JSON sent straight to the relay
/// (<see cref="FakeClaude"/>): the pane and its argv, the pasted task and the <c>Stop</c> answer, the conditions that
/// keep print mode, dialogs answered by <c>claude.dialog</c> or left to the user, a claude that does not start, a blocking
/// <c>SubagentStop</c>, Ctrl+C, chat delivery by hooks, wakes, <c>codeninja-chat</c>, a type without <c>Bash</c>, the idle
/// close and the reopen, and the end of the session. No real claude or tmux ever starts.
/// </summary>
public sealed class ReplInteractiveClaudeTests : IDisposable
{
    // These cases require the actual relay, even though tmux and Claude Code are fakes.
    private const string NoRelay = "Interactive Claude needs a relay socket in a private Unix directory; Windows uses print mode";

    private sealed class InteractiveRelayFactAttribute : FactAttribute
    {
        public InteractiveRelayFactAttribute()
        {
            if (OperatingSystem.IsWindows()) Skip = NoRelay;
        }
    }

    private sealed class InteractiveRelayTheoryAttribute : TheoryAttribute
    {
        public InteractiveRelayTheoryAttribute()
        {
            if (OperatingSystem.IsWindows()) Skip = NoRelay;
        }
    }

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private const string ClaudePath = "/fake/bin/claude";
    private const string Disallowed = "CronCreate,CronDelete,CronList,ScheduleWakeup,RemoteTrigger,EnterWorktree,ExitWorktree";

    private readonly string _root = Directory.CreateTempSubdirectory("cn-claude-i-").FullName;
    private readonly StringWriter _stdout = new();
    private readonly StringWriter _stderrText = new();
    private readonly TextWriter _stderr;

    public ReplInteractiveClaudeTests()
    {
        _stderr = TextWriter.Synchronized(_stderrText);
        Directory.CreateDirectory(Project);
        Directory.CreateDirectory(Home);
    }

    public void Dispose() => Directory.Delete(_root, true);

    private string Project => Path.Combine(_root, "project");
    private string Home => Path.Combine(_root, "home");
    private string Sessions => Path.Combine(_root, "sessions");
    private string Chats => SessionChat.FolderFor(Project);

    private string Stderr()
    {
        lock (_stderr) return _stderrText.ToString();
    }

    private static string Buffer(int child = 1) => $"codeninja-{Environment.ProcessId}-agent-{child}";

    private static Settings Settings(bool interactive = true, bool? tmux = true, HookSettings? hooks = null, JevSettings? jev = null,
        int? idleMinutes = null) => new(
        DefaultProfile: "parent",
        Profiles: [
            new("parent", Model: "parent-model", Endpoint: "https://example.com/v1", ApiKey: "key", PromptVariant: "glm"),
            TestProfiles.Shipped("claude")
        ],
        // Hermetic: an empty key keeps Jev offline even when TYPESAFE_API_KEY is set.
        Jev: jev ?? new JevSettings(ApiKey: ""),
        Hooks: hooks,
        Tmux: tmux is null ? null : new TmuxSettings(tmux),
        Agents: new AgentsSettings(Claude: new ClaudeRunnerSettings(interactive, idleMinutes)));

    private async Task<Repl> CreateAsync(ScriptedProvider parent, ClaudeScript script, ITerminal terminal, Settings? settings = null,
        IHookProcessExecutor? hooks = null, IDecisionEngine? engine = null, TimeProvider? time = null, AgentMode mode = AgentMode.Ask,
        Func<string, string?>? resolveExecutable = null)
    {
        settings ??= Settings();
        return await TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("parent"), terminal,
            new ReplOptions
            {
                SessionClientFactory = (profile, ids) => new ChatCompletionsClient(new HttpClient(parent, disposeHandler: false), profile, sessionCallIds: ids),
                SessionFolder = Sessions, ProfileName = "parent", UserHomeOverride = Home, InitialMode = mode,
                XdgConfigHomeOverride = Path.Combine(_root, "config"),
                HookExecutor = hooks, DecisionEngine = engine, InteractiveTime = time,
                HerdrEnvironment = key => settings.Herdr?.Panes == true && key == "HC_TERMINAL_ID" ? "t7" : null,
                ResolveExecutable = resolveExecutable ?? (name => name switch { "tmux" => Path.Combine(_root, "tmux"), "claude" => ClaudePath, _ => null }),
                TmuxRunner = script.Tmux,
                TmuxEnvironment = name => name switch { "TMUX" => "/tmp/tmux-1/default,1,0", "TMUX_PANE" => "%0", _ => null }
            });
    }

    private ConsoleTerminal Terminal(string lines) => new(new StringReader(lines), _stdout, _stderr, onExit: _ => { }, width: 200);

    private string ParentId => Directory.GetFiles(Sessions, "*.jsonl").Select(Path.GetFileNameWithoutExtension)
        .Single(name => !name!.Contains('.'))!;

    private string ChildFile(int child = 1) => Path.Combine(Sessions, $"{ParentId}.{child}.jsonl");

    private static string Agent(string description = "ask claude", string prompt = "explain the map", string? type = null, string id = "spawn") =>
        Call("Agent", type is null ? new { description, prompt, model = "claude" } : new { description, prompt, model = "claude", subagent_type = type }, id);

    private (string Role, string Text)[] Transcript(int child = 1) =>
        SessionFiles.Transcript(ChildFile(child)).Select(m => (m.Role.Value, m.Text)).ToArray();

    private static async Task WaitUntil(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Wait);
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    private void WriteAgentType(string name, string fields, string body = "")
    {
        Directory.CreateDirectory(Path.Combine(Project, ".agents", "agents"));
        File.WriteAllText(Path.Combine(Project, ".agents", "agents", name + ".md"), $"---\nname: {name}\ndescription: {name} type\n{fields}---\n{body}");
    }

    private JsonElement[] RootLog(string kind) => SessionFiles.Lines(Path.Combine(Sessions, ParentId + ".log.jsonl"))
        .Where(l => l.GetProperty("kind").GetString() == kind).ToArray();

    // ----- The run -----

    [InteractiveRelayFact]
    public async Task AnAgentCallToClaude_RunsClaudeInItsOwnPane_PastesTheTask_ReturnsTheStopAnswer_AndKeepsThePane()
    {
        var script = new ClaudeScript
        {
            OnPaste = async (claude, text, _) =>
            {
                await claude.Prompt(text);
                await claude.Bash("ls");
                await claude.PostTool();
                await claude.Stop("A");
            }
        };
        var parent = new ScriptedProvider(Agent(), Text("root answer"), Text("second answer"));
        await using (var repl = await CreateAsync(parent, script, Terminal("delegate it\nand now?\n")))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        await script.Done.WaitAsync(Wait);
        string childId = ParentId + ".1";
        var header = SessionFiles.Lines(ChildFile())[0];
        string claudeSession = header.GetProperty("claudeSessionId").GetString()!;
        Assert.True(Guid.TryParse(claudeSession, out _));
        Assert.Equal("claude", header.GetProperty("profile").GetString());

        // The pane runs claude itself, with no -p, --output-format, --verbose or prompt, and the hooks as --settings.
        var claude = Assert.Single(script.Claudes);
        var split = script.Tmux.Named("split-window").Single(a => a.Contains("--settings"));
        string[] expected =
        [
            "split-window", "-d", "-h", "-f", "-t", "%0", "-c", Project, "-P", "-F", "#{pane_id} #{pane_width}", "--",
            "env", .. HerdrSettings.PaneVariables.SelectMany(v => new[] { "-u", v }), ClaudePath,
            "--session-id", claudeSession, "--permission-mode", "plan",
            "--append-system-prompt", Repl.InteractiveChatPromptBlock("agent-1"),
            "--name", $"CodeNinja {childId}: ask claude",
            "--disallowed-tools", Disallowed + ",ExitPlanMode",
            "--settings", ClaudeHookSettings.Build(TmuxPanes.ViewerCommand(Environment.ProcessPath!, Environment.GetCommandLineArgs()[0]), claude.Socket, claude.Token, false)
        ];
        Assert.Equal(expected, split);
        string prompt = split[Array.IndexOf(split, "--append-system-prompt") + 1];
        Assert.Contains("Mention main for questions, not routine updates.", prompt);
        Assert.Contains("--resolves=<id>", prompt);
        Assert.Contains("--claims-offset <n>", prompt);
        // Claude Code may not retitle it: the pane keeps CodeNinja's title.
        Assert.Contains(script.Tmux.Named("set-option"), a => a.SequenceEqual(["set-option", "-p", "-t", claude.Pane, "allow-set-title", "off"]));
        Assert.Contains(script.Tmux.Named("select-pane"), a => a.SequenceEqual(["select-pane", "-t", claude.Pane, "-T", "Agent 1: ask claude"]));

        // The task is pasted whole, then submitted.
        var load = script.Tmux.Commands.Single(c => c.Args[0] == "load-buffer");
        Assert.Equal(["load-buffer", "-b", Buffer(), "-"], load.Args);
        Assert.Equal("explain the map", load.Input);
        Assert.Equal(["paste-buffer", "-p", "-d", "-b", Buffer(), "-t", claude.Pane], script.Tmux.Named("paste-buffer").Single());
        Assert.Contains(script.Tmux.To(claude.Pane), a => a.SequenceEqual(["send-keys", "-t", claude.Pane, "Enter"]));

        // The roster is injected only on the task, even with no messages. The Stop answer remains the Agent result.
        Assert.Equal("A", ToolResult(parent.Requests[1], "spawn"));
        var join = claude.Replies.ToArray()[1].Reply;
        Assert.Contains("agent-1 (you, running): ask claude", FakeClaude.Context(join));
        Assert.DoesNotContain("ChatRead returns them", FakeClaude.Context(join));
        Assert.DoesNotContain("Agents: main", prompt);
        Assert.DoesNotContain("[codeninja-chat ok]", prompt);
        (string, string?)[] replies = [("SessionStart", null), ("UserPromptSubmit", join), ("PreToolUse", null), ("PostToolUse", null), ("Stop", null)];
        Assert.Equal(replies, claude.Replies.ToArray());
        (string, string)[] transcript = [("user", "explain the map"), ("assistant", "A")];
        Assert.Equal(transcript, Transcript());
        string stderr = Stderr();
        Assert.Contains("Agent 1: started: ask claude (profile 'claude')", stderr);
        Assert.Contains("Agent 1: completed (1 tool call)", stderr);

        // The pane stays through the next line's sweep; the session's end types /exit, and claude closes it.
        Assert.DoesNotContain(script.Tmux.Named("kill-pane"), a => a[2] == claude.Pane);
        Assert.Contains(script.Tmux.To(claude.Pane), a => a.SequenceEqual(["send-keys", "-t", claude.Pane, "-l", "/exit"]));
        Assert.False(script.Tmux.IsOpen(claude.Pane));
        Assert.Contains("second answer", _stdout.ToString());

        // The REPL's end stopped the relay and deleted its owner-only folder.
        Assert.Matches("^cn-[0-9a-f]{8}$", Path.GetFileName(Path.GetDirectoryName(claude.Socket)));
        Assert.False(Directory.Exists(Path.GetDirectoryName(claude.Socket)));
    }

    [InteractiveRelayTheory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task SteeredParallelRunner_ReleasesOnlyAfterStartAndKeepsOriginalWorker(bool interactive, bool cancel)
    {
        var terminal = new ReplSteeringTests.SteeringTestTerminal(["delegate"]);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pasted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var script = new ClaudeScript
        {
            OnPaste = async (claude, text, _) =>
            {
                await claude.Prompt(text);
                pasted.TrySetResult();
                await release.Task.WaitAsync(Wait);
                if (!cancel) await claude.Stop("runner-final");
            }
        };
        var signal = Path.Combine(_root, "release");
        var runner = interactive ? ClaudePath : TestScripts.WriteExecutable(Path.Combine(_root, "print"), $$"""
            #!/usr/bin/env bash
            while [[ ! -e {{ShellQuote.Quote(signal)}} ]]; do sleep 0.02; done
            echo '{"type":"result","subtype":"success","is_error":false,"result":"runner-final","session_id":"s1"}'
            """);
        var parent = new ScriptedProvider(async (number, _, token) =>
        {
            if (number == 1)
            {
                terminal.EmitMidTurn(MidTurnInputKind.Steer, "change direction during startup");
                return FakeChatSse.ToolCalls(("Agent", new { description = "worker", prompt = "explain the map", model = "claude" }, "spawn"),
                    ("Agent", new { description = "invalid", prompt = "do nothing", subagent_type = "unknown-fixture-type" }, "bad"));
            }
            if (number == 2)
            {
                if (interactive) await pasted.Task.WaitAsync(Wait, token);
                if (cancel) terminal.CancelTurn();
                else File.WriteAllText(signal, "done");
                release.TrySetResult();
                return Text("coordinated");
            }
            return Text("complete");
        });
        using var timeout = new CancellationTokenSource(Wait);
        await using (var repl = await CreateAsync(parent, script, terminal, Settings(interactive),
                         resolveExecutable: name => name switch { "tmux" => Path.Combine(_root, "tmux"), "claude" => runner, _ => null }))
        {
            await repl.RunAsync(timeout.Token);
        }
        await script.Done.WaitAsync(Wait);
        Assert.False(timeout.IsCancellationRequested);
        Assert.Equal(cancel ? 2 : 3, parent.Requests.Length);
        var receipt = ToolResult(parent.Requests[1], "spawn");
        Assert.Contains("agent-1 is still running", receipt);
        Assert.Contains(interactive ? "ChatPost" : "cannot receive chat", receipt);
        Assert.Contains("error:", ToolResult(parent.Requests[1], "bad"));
        Assert.Single(terminal.DeliveryNotices);
        Assert.Equal(interactive ? 1 : 0, script.Claudes.Length);
        if (cancel)
        {
            Assert.Contains(terminal.Errors, line => line.Contains("not collected", StringComparison.Ordinal));
            Assert.DoesNotContain(Transcript(), item => item.Text == "runner-final");
        }
        else
        {
            Assert.Contains("runner-final", parent.Requests[2].GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString());
            Assert.Single(Transcript(), item => item.Text == "runner-final");
        }
    }

    private string PrintArgs => Path.Combine(_root, "args");

    private string PrintRunner() => TestScripts.WriteExecutable(Path.Combine(_root, "fake-claude"), $$"""
        #!/usr/bin/env bash
        printf '%s\n' "$@" > {{ShellQuote.Quote(PrintArgs)}}
        echo '{"type":"result","subtype":"success","is_error":false,"result":"printed","session_id":"s1"}'
        """);

    [Fact]
    public async Task AOneShotRun_KeepsPrintMode_WithAStartupNote()
    {
        string runner = PrintRunner();
        var script = new ClaudeScript();
        var parent = new ScriptedProvider(Agent(), Text("done"));
        await using (var repl = await CreateAsync(parent, script, new OneShotTerminal(_stdout, _stderr),
                         resolveExecutable: name => name switch { "tmux" => Path.Combine(_root, "tmux"), "claude" => runner, _ => null }))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go").WaitAsync(Wait));
        }

        Assert.Equal("printed", ToolResult(parent.Requests[1], "spawn"));
        Assert.Equal("-p", File.ReadAllLines(PrintArgs)[0]);
        Assert.Empty(script.Claudes);
        Assert.Equal("agents.claude.interactive is on, but this is a one-shot run, so claude sub-agents run in print mode",
            Assert.Single(RootLog("startup-note")).GetProperty("message").GetString());
    }

    [Fact]
    public void InteractiveRunnerBlocker_NamesTheFirstConditionThatFails()
    {
        Assert.Equal("this is a one-shot run", Repl.InteractiveRunnerBlocker(false, false, false, true));
        Assert.Equal("this is a one-shot run", Repl.InteractiveRunnerBlocker(false, true, true, false));
        Assert.Equal("neither Herdr nor tmux panes are enabled", Repl.InteractiveRunnerBlocker(true, false, false, false));
        Assert.Equal("no interactive pane backend is available", Repl.InteractiveRunnerBlocker(true, true, false, false));
        Assert.Equal("CodeNinja runs on Windows", Repl.InteractiveRunnerBlocker(true, true, true, true));
        Assert.Null(Repl.InteractiveRunnerBlocker(true, true, true, false));
    }

    [Fact]
    public async Task WithTmuxAvailable_TheReplUsesPrintMode_OnWindowsOrWithInteractiveClaudeOff()
    {
        // Request interactive Claude on Windows to exercise the platform fallback. On Unix
        // turn it off explicitly: both paths must start the print runner, not the relay.
        string runner = PrintRunner();
        var script = new ClaudeScript();
        var parent = new ScriptedProvider(Agent(), Text("done"));
        await using (var repl = await CreateAsync(parent, script, Terminal("delegate it\n"), Settings(interactive: OperatingSystem.IsWindows()),
                         resolveExecutable: name => name switch { "tmux" => Path.Combine(_root, "tmux"), "claude" => runner, _ => null }))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        Assert.Equal("printed", ToolResult(parent.Requests[1], "spawn"));
        Assert.Equal("-p", File.ReadAllLines(PrintArgs)[0]);
        Assert.Empty(script.Claudes);
        Assert.Contains(script.Tmux.Named("split-window"), a => a.Contains("tmux-pane"));
        Assert.False(SessionFiles.Lines(ChildFile())[0].TryGetProperty("claudeSessionId", out _));
        if (OperatingSystem.IsWindows())
            Assert.Equal("agents.claude.interactive is on, but CodeNinja runs on Windows, so claude sub-agents run in print mode",
                Assert.Single(RootLog("startup-note")).GetProperty("message").GetString());
        else
            Assert.Empty(RootLog("startup-note"));
    }

    [Fact]
    public async Task WithoutTmuxPanes_TheReplKeepsPrintMode_WithAStartupNote()
    {
        string runner = PrintRunner();
        var script = new ClaudeScript();
        var parent = new ScriptedProvider(Agent(), Text("done"));
        await using (var repl = await CreateAsync(parent, script, Terminal("delegate it\n"), Settings(tmux: false),
                         resolveExecutable: name => name == "claude" ? runner : null))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        Assert.Equal("printed", ToolResult(parent.Requests[1], "spawn"));
        Assert.Empty(script.Tmux.Commands);
        Assert.Equal("agents.claude.interactive is on, but neither Herdr nor tmux panes are enabled, so claude sub-agents run in print mode",
            Assert.Single(RootLog("startup-note")).GetProperty("message").GetString());
    }

    // ----- Dialogs -----

    private static DecisionResult DialogPick(string choice, double confidence)
    {
        var answers = new Dictionary<string, DecisionAnswer> { ["option"] = new("choice", Choice: choice, Confidence: confidence) };
        using var raw = JsonDocument.Parse(JsonSerializer.Serialize(answers, TestJson.Options));
        return new DecisionResult("jev-1.13.0", answers, raw.RootElement.Clone());
    }

    [InteractiveRelayFact]
    public async Task ATrustDialog_IsAnsweredByTheDecisionPoint_WithDownThenEnter_BeforeTheTask()
    {
        bool dialog = true;
        var script = new ClaudeScript();
        script.Tmux.Screen = _ => Volatile.Read(ref dialog) ? InteractiveRelayTests.TrustDialog : "";
        script.OnStart = _ => Task.CompletedTask;
        script.OnCommand = args =>
        {
            // Enter on the dialog: the folder is trusted and claude starts.
            if (args is ["send-keys", _, var pane, .., "Enter"] && Volatile.Read(ref dialog) && args.Length > 4)
            {
                Volatile.Write(ref dialog, false);
                _ = script.Claudes.Single(c => c.Pane == pane).SessionStart();
            }
        };
        var engine = new RecordingDecisionEngine((_, questions, _) => questions[0].Id == "option"
            ? Task.FromResult(DialogPick("Yes, I trust this folder", 0.9))
            : Task.FromException<DecisionResult>(new InvalidOperationException("only claude.dialog asks")));
        var parent = new ScriptedProvider(Agent(), Text("root answer"));
        await using (var repl = await CreateAsync(parent, script, Terminal("delegate it\n"), Settings(jev: new JevSettings(ApiKey: "", Enabled: true)),
                         engine: engine))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        var claude = Assert.Single(script.Claudes);
        Assert.Equal("answer", ToolResult(parent.Requests[1], "spawn"));
        var keys = script.Tmux.To(claude.Pane).Where(a => a[0] == "send-keys").ToArray();
        Assert.Equal(["send-keys", "-t", claude.Pane, "Down", "Enter"], keys[0]);
        Assert.True(Array.FindIndex(script.Tmux.Commands.ToArray(), c => c.Args[0] == "load-buffer") >
                    Array.FindIndex(script.Tmux.Commands.ToArray(), c => c.Args.SequenceEqual(keys[0])));

        // One question: the dialog's options, and the screen, the task's description and the mode as the state.
        var (state, questions) = Assert.Single(engine.Requests);
        var choice = Assert.IsType<ChoiceQuestion>(Assert.Single(questions));
        Assert.Equal(["No, exit", "Yes, I trust this folder"], choice.Options.Keys);
        var parsed = JsonDocument.Parse(state).RootElement;
        Assert.Equal(["dialog", "task", "mode"], parsed.EnumerateObject().Select(p => p.Name));
        Assert.Contains("Quick safety check", parsed.GetProperty("dialog").GetString());
        Assert.Equal(("ask claude", "ask"), (parsed.GetProperty("task").GetString(), parsed.GetProperty("mode").GetString()));
        Assert.DoesNotContain("answer Claude Code's dialog", Stderr());
        var jev = SessionFiles.Lines(Path.Combine(Sessions, ParentId + ".1.log.jsonl")).Single(l => l.GetProperty("kind").GetString() == "jev");
        Assert.Equal("claude.dialog", jev.GetProperty("point").GetString());
    }

    [InteractiveRelayFact]
    public async Task WithoutJev_TheDialogIsLeftToTheUser_WithOneStatusLine_AndNoKeys()
    {
        var answered = false;
        var script = new ClaudeScript();
        script.Tmux.Screen = _ => Volatile.Read(ref answered) ? "" : InteractiveRelayTests.TrustDialog;
        // The user answers it in the pane: claude starts once CodeNinja has looked at the screen twice.
        script.OnStart = async claude =>
        {
            await WaitUntil(() => script.Tmux.Named("capture-pane").Length >= 2);
            Volatile.Write(ref answered, true);
            await claude.SessionStart();
        };
        var parent = new ScriptedProvider(Agent(), Text("root answer"));
        await using (var repl = await CreateAsync(parent, script, Terminal("delegate it\n")))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        var claude = Assert.Single(script.Claudes);
        Assert.Equal("answer", ToolResult(parent.Requests[1], "spawn"));
        Assert.Single(Stderr().Split('\n'), l => l == "Agent 1: answer Claude Code's dialog in its pane");
        var beforeTask = script.Tmux.Commands.TakeWhile(c => c.Args[0] != "load-buffer").ToArray();
        Assert.DoesNotContain(beforeTask, c => c.Args[0] == "send-keys");
        Assert.Equal("disabled", SessionFiles.Lines(Path.Combine(Sessions, ParentId + ".1.log.jsonl"))
            .Single(l => l.GetProperty("kind").GetString() == "jev").GetProperty("fallbackReason").GetString());
    }

    // ----- A claude that does not start -----

    [InteractiveRelayFact]
    public async Task AClaudeThatExitsBeforeSessionStart_FailsTheCall_AndItsPaneIsKilled()
    {
        var script = new ClaudeScript();
        script.OnStart = claude =>
        {
            script.Tmux.Exit(claude.Pane, remain: true);
            return Task.CompletedTask;
        };
        var parent = new ScriptedProvider(Agent(), Text("root answer"));
        await using (var repl = await CreateAsync(parent, script, Terminal("delegate it\n")))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        var claude = Assert.Single(script.Claudes);
        Assert.Equal("error: child failed: claude did not start", ToolResult(parent.Requests[1], "spawn"));
        Assert.Contains(script.Tmux.Named("kill-pane"), a => a.SequenceEqual(["kill-pane", "-t", claude.Pane]));
        Assert.Empty(script.Tmux.Named("load-buffer"));
        Assert.Contains("Agent 1: failed (0 tool calls)", Stderr());
    }

    [InteractiveRelayFact]
    public async Task NoSessionStartWithinFiveMinutes_FailsTheCall_AndKillsThePane()
    {
        var time = new ManualTimeProvider();
        var script = new ClaudeScript { OnStart = _ => Task.CompletedTask };
        var parent = new ScriptedProvider(Agent(), Text("root answer"));
        await using (var repl = await CreateAsync(parent, script, Terminal("delegate it\n"), time: time))
        {
            var running = repl.RunAsync();
            await WaitUntil(() => script.Claudes.Length == 1);
            var started = time.GetUtcNow();
            using var timeout = new CancellationTokenSource(Wait);
            while (!running.IsCompleted && !script.Tmux.Named("kill-pane").Any(a => a[2] == script.Claudes[0].Pane))
            {
                time.Advance(TimeSpan.FromSeconds(30));
                await Task.Delay(5, timeout.Token);
            }

            Assert.True(time.GetUtcNow() - started >= TimeSpan.FromMinutes(5));
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        var claude = Assert.Single(script.Claudes);
        Assert.Equal("error: child failed: claude did not start", ToolResult(parent.Requests[1], "spawn"));
        Assert.Single(script.Tmux.Named("kill-pane"), a => a.SequenceEqual(["kill-pane", "-t", claude.Pane]));
    }

    // ----- SubagentStop and Ctrl+C -----

    private sealed class StopExecutor(Func<string> answer) : IHookProcessExecutor
    {
        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new HookProcessOutput(0, answer(), "", false, TimeSpan.Zero));
    }

    [InteractiveRelayFact]
    public async Task ABlockingSubagentStop_IsTheReplyToThatStop_AndTheNextStopAnswers_UpToTheCap()
    {
        int stops = 0;
        var executor = new StopExecutor(() => Interlocked.Increment(ref stops) <= 2 ? "{\"decision\":\"block\",\"reason\":\"R\"}" : "{}");
        string?[] replies = new string?[3];
        var typedTurnDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var script = new ClaudeScript
        {
            OnPaste = async (claude, text, _) =>
            {
                await claude.Prompt(text);
                replies[0] = await claude.Stop("A1");
                replies[1] = await claude.Stop("A2");
                replies[2] = await claude.Stop("A3");
                typedTurnDone.TrySetResult();
            }
        };
        var settings = Settings(hooks: new HookSettings(SubagentStop: [new("*", [new(Command: "stop")])], MaxStopContinuations: 1));
        // The root's answer waits for the late Stop, so it reaches the child while the session is still open.
        var parent = new ScriptedProvider(async (number, _, token) => number == 1
            ? Agent()
            : await typedTurnDone.Task.WaitAsync(Wait, token).ContinueWith(_ => Text("root answer"), token));
        await using (var repl = await CreateAsync(parent, script, Terminal("delegate it\n"), settings, hooks: executor))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        await script.Done.WaitAsync(Wait);
        // The first block continues the turn; the second meets the cap (1), so that Stop ends the run.
        Assert.Equal("{\"decision\":\"block\",\"reason\":\"R\"}", replies[0]);
        Assert.Null(replies[1]);
        Assert.Equal("A2", ToolResult(parent.Requests[1], "spawn"));
        Assert.Equal(2, stops);
        // A3 came after the run: it ends no run, and is recorded as a turn of its own.
        Assert.Null(replies[2]);
        (string, string)[] transcript = [("user", "explain the map"), ("assistant", "A1"), ("user", "R"), ("assistant", "A2"), ("assistant", "A3")];
        Assert.Equal(transcript, Transcript());
    }

    /// <summary>A turn that fails (an API error) ends with StopFailure instead of Stop: the run fails, and nothing waits.</summary>
    [InteractiveRelayFact]
    public async Task AFailedTurn_EndsTheRunWithItsError()
    {
        var script = new ClaudeScript
        {
            OnPaste = async (claude, text, _) =>
            {
                await claude.Prompt(text);
                await claude.StopFailure("authentication_failed", "Not logged in · Please run /login");
            }
        };
        var parent = new ScriptedProvider(Agent(), Text("root answer"));
        await using (var repl = await CreateAsync(parent, script, Terminal("delegate it\n")))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        Assert.Equal("error: child failed: claude: authentication_failed: Not logged in · Please run /login", ToolResult(parent.Requests[1], "spawn"));
        Assert.Contains("Agent 1: failed (0 tool calls)", Stderr());
        (string, string)[] transcript = [("user", "explain the map")];
        Assert.Equal(transcript, Transcript());
    }

    [InteractiveRelayFact]
    public async Task CtrlCDuringARun_SendsEscape_WaitsForNoStop_AndTheChildStaysAMember()
    {
        ConsoleTerminal? terminal = null;
        var script = new ClaudeScript
        {
            OnPaste = async (claude, text, number) =>
            {
                await claude.Prompt(text);
                if (number == 1)
                {
                    terminal!.HandleCancelKey();
                    return;
                }

                await claude.Stop("woken answer");
            }
        };
        var parent = new ScriptedProvider((number, _, _) => Task.FromResult(number switch
        {
            1 => Agent(),
            2 => Call("ChatRead", new { }, "read"),
            _ => Text("root " + number)
        }));
        terminal = Terminal("delegate it\nread the chat\n");
        await using (var repl = await CreateAsync(parent, script, terminal))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        var claude = Assert.Single(script.Claudes);
        Assert.Contains(script.Tmux.To(claude.Pane), a => a.SequenceEqual(["send-keys", "-t", claude.Pane, "Escape"]));
        Assert.Contains("Agent 1: canceled (0 tool calls)", Stderr());
        // The child stays a member, idle.
        string read = ToolResult(parent.Requests.Last(r => r.GetProperty("messages").EnumerateArray().Any(m => m.GetProperty("role").GetString() == "tool")), "read");
        Assert.StartsWith("Agents: main (you, running), agent-1 (idle): ask claude", read);
    }

    // ----- The chat -----

    [InteractiveRelayFact]
    public async Task AMessageForTheChildMidRun_ComesWithItsNextPostToolUse()
    {
        string? delivered = null;
        string? wakePaste = null;
        var script = new ClaudeScript();
        script.OnPaste = async (claude, text, number) =>
        {
            await claude.Prompt(text);
            if (number == 1)
            {
                // The operator posts from the chat pane while the child works.
                File.AppendAllText(Path.Combine(Sessions, ParentId + ".chat.inbox"), "@agent-1 look at the tests\n");
                await WaitUntil(() => File.Exists(SessionChat.PathFor(Chats, ParentId)) &&
                                      LockedFile.Read(SessionChat.PathFor(Chats, ParentId)).Contains("look at the tests"));
                delivered = FakeClaude.Context(await claude.PostTool());
                // Finishes without posting a chat reply: it wakes up to answer the operator.
                await claude.Stop("A");
                return;
            }

            wakePaste = text;
            await claude.Stop("looked at the tests");
        };
        var parent = new ScriptedProvider(Agent(), Text("root answer"));
        await using (var repl = await CreateAsync(parent, script, Terminal("delegate it\n")))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        await script.Done.WaitAsync(Wait);
        Assert.NotNull(delivered);
        Assert.StartsWith("<cn-context kind=\"chat\">\nSession chat messages for agent-1,", delivered);
        Assert.Contains("\"sender\":\"operator\",\"mentions\":[\"agent-1\"],\"text\":\"@agent-1 look at the tests\"", delivered);
        Assert.Contains("Agents: main (running), agent-1 (you, running): ask claude", delivered);
        Assert.NotNull(wakePaste);
        Assert.Contains("@agent-1 look at the tests", wakePaste);
        Assert.Contains("\"sender\":\"agent-1\",\"text\":\"looked at the tests\",\"mentions\":[]", ChatText());
    }

    [InteractiveRelayFact]
    public async Task AMentionWakesTheIdleChild_WithTheWakePromptAndTheMessageAsOnePaste_AndItsPostsReachTheChat()
    {
        var rootServed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? wakeReply = null, post = null, read = null, other = null;
        var script = new ClaudeScript
        {
            OnPaste = async (claude, text, number) =>
            {
                wakeReply = await claude.Prompt(text);
                if (number == 2)
                {
                    await rootServed.Task.WaitAsync(Wait);
                    post = FakeClaude.Context(await claude.Bash("codeninja-chat post --mention main 'hi all'"));
                    read = FakeClaude.Context(await claude.Bash("codeninja-chat read --after 0 --limit 5"));
                    other = await claude.Bash("ls");
                }

                await claude.Stop(number == 1 ? "A" : "W");
            }
        };
        var parent = new ScriptedProvider((number, _, _) => Task.FromResult(number switch
        {
            1 => Agent(),
            2 => Text("root 1"),
            3 => Call("ChatPost", new { text = "please check", mentions = new[] { "agent-1" } }, "ping"),
            4 => Served(rootServed, Text("root 2")),
            _ => Text("root woke")
        }));
        await using (var repl = await CreateAsync(parent, script, Terminal("delegate it\nping it\n")))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        await script.Done.WaitAsync(Wait);
        var claude = Assert.Single(script.Claudes);
        var pastes = script.Tmux.Commands.Where(c => c.Args[0] == "load-buffer").Select(c => c.Input!).ToArray();
        Assert.Equal(2, pastes.Length);
        Assert.StartsWith(Repl.WakePrompt + "\n\n<cn-context kind=\"chat\">\nSession chat messages for agent-1,", pastes[1]);
        Assert.Contains("\"sender\":\"main\",\"mentions\":[\"agent-1\"],\"text\":\"please check\"", pastes[1]);
        Assert.EndsWith("</cn-context>", pastes[1]);
        // The wake prompt's UserPromptSubmit adds nothing.
        Assert.Null(wakeReply);

        Assert.Equal("posted message #2 as agent-1; it is stored, not yet read.", post);
        Assert.StartsWith("Agents: main (", read);
        Assert.Contains("\"sender\":\"agent-1\",\"mentions\":[\"main\"],\"text\":\"hi all\"", read);
        Assert.Null(other);
        var lines = SessionFiles.Lines(SessionChat.PathFor(Chats, ParentId));
        var messages = lines.Where(l => l.GetProperty("t").GetString() == "msg").ToArray();
        Assert.Equal(["main", "agent-1"], messages.Select(m => m.GetProperty("sender").GetString()));
        var lifecycle = lines.Where(l => l.GetProperty("t").GetString() == "lifecycle").ToArray();
        Assert.Equal(["spawn", "completed", "resumed", "completed"], lifecycle.Select(e => e.GetProperty("event").GetString()));
        Assert.All(lifecycle, e => Assert.Equal(ParentId + ".1", e.GetProperty("childId").GetString()));
        Assert.Equal(1, lifecycle[2].GetProperty("wokenBy").GetInt64());

        string stderr = Stderr();
        Assert.Contains("Agent 1: woken by chat message #1 (profile 'claude')", stderr);
        Assert.Contains("chat: main woken by message #2 from agent-1", stderr);
        Assert.Contains("root woke", _stdout.ToString());
        (string, string)[] transcript = [("user", "explain the map"), ("assistant", "A"), ("user", pastes[1]), ("assistant", "W")];
        Assert.Equal(transcript, Transcript());
        // One pane served both runs.
        Assert.Single(script.Tmux.Named("split-window"), a => a.Contains("--settings"));
        Assert.Equal(2, script.Tmux.Named("paste-buffer").Count(a => a[^1] == claude.Pane));
    }

    private static string Served(TaskCompletionSource served, string response)
    {
        served.TrySetResult();
        return response;
    }

    [InteractiveRelayFact]
    public async Task ATypeWithoutBash_GetsBashForTheChatAlone_AndEveryOtherShellCommandIsDenied()
    {
        WriteAgentType("reader", "tools: Read\n");
        string? ls = null, post = null;
        var script = new ClaudeScript
        {
            OnPaste = async (claude, text, _) =>
            {
                await claude.Prompt(text);
                ls = FakeClaude.Context(await claude.Bash("ls -la"));
                post = FakeClaude.Context(await claude.Bash("codeninja-chat post done"));
                await claude.Stop("A");
            }
        };
        var parent = new ScriptedProvider(Agent(type: "reader"), Text("root answer"));
        await using (var repl = await CreateAsync(parent, script, Terminal("delegate it\n")))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        await script.Done.WaitAsync(Wait);
        var split = script.Tmux.Named("split-window").Single(a => a.Contains("--settings"));
        Assert.Equal("Read,Bash", split[Array.IndexOf(split, "--tools") + 1]);
        Assert.Equal(Disallowed + ",ExitPlanMode,mcp__*", split[Array.IndexOf(split, "--disallowed-tools") + 1]);
        Assert.EndsWith(" --chat-only-bash", JsonDocument.Parse(split[Array.IndexOf(split, "--settings") + 1]).RootElement
            .GetProperty("hooks").GetProperty("PreToolUse")[0].GetProperty("hooks")[0].GetProperty("command").GetString());
        Assert.Equal(InteractiveRelayCommand.NoShellReason, ls);
        Assert.Equal("posted message #1 as agent-1; it is stored, not yet read.", post);
    }

    [InteractiveRelayFact]
    public async Task ChatOnlyBash_HandlesClaimsAndRequestsInPreToolUse_WithoutRunningTheShell()
    {
        WriteAgentType("reader", "tools: Read\n");
        var script = new ClaudeScript
        {
            OnPaste = async (claude, text, _) =>
            {
                async Task<string> Chat(string arguments)
                {
                    var reply = await claude.Bash("codeninja-chat " + arguments);
                    Assert.NotNull(reply);
                    var output = JsonElement.Parse(reply).GetProperty("hookSpecificOutput");
                    Assert.Equal("PreToolUse", output.GetProperty("hookEventName").GetString());
                    Assert.Equal("deny", output.GetProperty("permissionDecision").GetString());
                    return output.GetProperty("permissionDecisionReason").GetString()!;
                }

                await claude.Prompt(text);
                try
                {
                    Assert.StartsWith("claimed", await Chat("claim a.cs"));
                    Assert.StartsWith("claimed", await Chat("claim b.cs"));
                    Assert.StartsWith("transferred", await Chat("transfer b.cs main"));
                    Assert.StartsWith("released", await Chat("release a.cs"));
                    Assert.StartsWith("error:", await Chat("release b.cs"));
                    Assert.StartsWith("posted message #1 as agent-1", await Chat("post ordinary"));
                    Assert.StartsWith("posted message #2 as agent-1", await Chat("post --request 'please review'"));

                    var claims = await Chat("read --claims-offset 0 --limit 1");
                    Assert.Contains("\"b.cs\":\"main\"", claims);
                    Assert.DoesNotContain("please review", claims);
                    var requests = await Chat("read --requests-only");
                    Assert.Contains("\"text\":\"please review\"", requests);
                    Assert.Contains("\"mentions\":[\"main\"]", requests);
                    Assert.DoesNotContain("ordinary", requests);
                    Assert.StartsWith("posted message #3 as agent-1", await Chat("post --resolves=2 'review complete'"));
                    Assert.Contains("No open requests", await Chat("read --requests-only"));
                    Assert.StartsWith("posted message #4 as agent-1", await Chat("post --issue open -- 'empty results lost'"));
                    Assert.Contains("empty results lost", await Chat("read --issues open"));
                    Assert.StartsWith("posted message #5 as agent-1", await Chat("post --issue assign --issue-id 4 --assignee self -- 'review'"));
                    Assert.StartsWith("posted message #6 as agent-1", await Chat("post --issue ready --issue-id 4 -- 'reviewed; untested'"));
                    Assert.Contains("ready", await Chat("read --issue-id 4"));
                    Assert.StartsWith("error:", await Chat("post --issue close --issue-id 4 -- 'not main'"));
                }
                finally
                {
                    // Finish the run even on assertion failure so script.Done surfaces it.
                    await claude.Stop("A");
                }
            }
        };
        var parent = new ScriptedProvider(Agent(type: "reader"), Call("ChatRead", new { }, "read"), Text("root answer"));
        await using (var repl = await CreateAsync(parent, script, Terminal("delegate it\n")))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        await script.Done.WaitAsync(Wait);
        var read = ToolResult(parent.Requests[2], "read");
        Assert.Contains("\"b.cs\":\"main\"", read);
        Assert.DoesNotContain("a.cs", read);
        Assert.Contains("\"request\":true", read);
        Assert.Contains("\"resolves\":2", read);
    }

    // ----- Idle, reopen and the end -----

    /// <summary>Input whose first line comes at once and each later one only once <see cref="Give"/> supplies it.</summary>
    private sealed class GatedInput(string first) : TextReader
    {
        private readonly ConcurrentQueue<string?> _lines = new();
        private readonly SemaphoreSlim _given = new(0);
        private int _count;

        public int Reads => Volatile.Read(ref _count);

        public void Give(string? line)
        {
            _lines.Enqueue(line);
            _given.Release();
        }

        public override string? ReadLine()
        {
            if (Interlocked.Increment(ref _count) == 1) return first;
            if (!_given.Wait(Wait)) return null;
            _lines.TryDequeue(out var line);
            return line;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _given.Dispose();
            base.Dispose(disposing);
        }
    }

    [InteractiveRelayFact]
    public async Task AnIdleChild_IsClosedAfterIdleMinutes_ShowsAsClosed_AndAMentionReopensItWithResume()
    {
        var time = new ManualTimeProvider();
        var script = new ClaudeScript
        {
            OnPaste = async (claude, text, number) =>
            {
                await claude.Prompt(text);
                await claude.Stop(number == 1 ? "A" : "W");
            }
        };
        var parent = new ScriptedProvider((number, _, _) => Task.FromResult(number switch
        {
            1 => Agent(),
            2 => Text("root 1"),
            3 => Call("ChatRead", new { }, "read"),
            4 => Text("root 2"),
            5 => Call("ChatPost", new { text = "back again", mentions = new[] { "agent-1" } }, "ping"),
            _ => Text("root " + number)
        }));
        var input = new GatedInput("delegate it");
        await using (var repl = await CreateAsync(parent, script, new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200),
                         Settings(idleMinutes: 1), time: time))
        {
            var running = repl.RunAsync();
            await WaitUntil(() => input.Reads >= 2);
            var first = Assert.Single(script.Claudes);

            // A minute idle: /exit typed, claude closes the pane, and the member shows as closed.
            time.Advance(TimeSpan.FromSeconds(59));
            Assert.DoesNotContain(script.Tmux.To(first.Pane), a => a.Contains("/exit"));
            time.Advance(TimeSpan.FromSeconds(1));
            await WaitUntil(() => !script.Tmux.IsOpen(first.Pane));
            await WaitUntil(() => RootLog("chat").Any(l => l.GetProperty("event").GetString() == "closed"));

            input.Give("read the chat");
            await WaitUntil(() => input.Reads >= 3);
            input.Give("ping it");
            await WaitUntil(() => input.Reads >= 4);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        await script.Done.WaitAsync(Wait);
        Assert.Contains("agent-1 (closed): ask claude", ToolResult(parent.Requests[3], "read"));
        Assert.DoesNotContain(script.Tmux.Named("kill-pane"), a => a[2] == script.Claudes[0].Pane);

        // The mention reopens it in a new pane, resuming its Claude Code session, and then the wake runs.
        Assert.Equal(2, script.Claudes.Length);
        var splits = script.Tmux.Named("split-window").Where(a => a.Contains("--settings")).ToArray();
        string session = SessionFiles.Lines(ChildFile())[0].GetProperty("claudeSessionId").GetString()!;
        Assert.Equal(session, splits[0][Array.IndexOf(splits[0], "--session-id") + 1]);
        Assert.DoesNotContain("--session-id", splits[1]);
        Assert.Equal(session, splits[1][Array.IndexOf(splits[1], "--resume") + 1]);
        string wake = script.Tmux.Commands.Last(c => c.Args[0] == "load-buffer").Input!;
        Assert.StartsWith(Repl.WakePrompt + "\n\n", wake);
        // Open again, and running its wake run.
        Assert.Contains("agent-1 (you, running): ask claude", wake);
        // The first pane is gone, so the reopened one is a column beside CodeNinja's pane again.
        Assert.Equal(["-h", "-f", "-t", "%0"], splits[1][2..Array.IndexOf(splits[1], "-c")]);
        Assert.Contains("Agent 1: woken by chat message #1 (profile 'claude')", Stderr());
    }

    /// <summary>A reopen whose claude does not start ends the wake run with its error and logs one <c>reopenFailed</c>.</summary>
    [InteractiveRelayFact]
    public async Task AReopenThatDoesNotStart_EndsTheWakeRun_WithAReopenFailedDiagnostic()
    {
        var time = new ManualTimeProvider();
        var script = new ClaudeScript();
        // The first claude starts; the reopened one exits as its pane opens, before CodeNinja first looks at it.
        script.OnStart = claude => script.Claudes.Length == 1 ? claude.SessionStart() : Task.CompletedTask;
        script.OnCommand = args =>
        {
            if (args[0] == "split-window" && args.Contains("--resume")) script.Tmux.Exit(script.Claudes[^1].Pane, remain: true);
        };
        var parent = new ScriptedProvider((number, _, _) => Task.FromResult(number switch
        {
            1 => Agent(),
            3 => Call("ChatPost", new { text = "back again", mentions = new[] { "agent-1" } }, "ping"),
            _ => Text("root " + number)
        }));
        var input = new GatedInput("delegate it");
        await using (var repl = await CreateAsync(parent, script, new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200),
                         Settings(idleMinutes: 1), time: time))
        {
            var running = repl.RunAsync();
            await WaitUntil(() => input.Reads >= 2);
            time.Advance(TimeSpan.FromMinutes(1));
            await WaitUntil(() => RootLog("chat").Any(l => l.GetProperty("event").GetString() == "closed"));
            input.Give("ping it");
            await WaitUntil(() => input.Reads >= 3);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Equal(2, script.Claudes.Length);
        var failed = Assert.Single(RootLog("chat"), l => l.GetProperty("event").GetString() == "reopenFailed");
        Assert.Equal(("agent-1", 1, "error: child failed: claude did not start"),
            (failed.GetProperty("agent").GetString(), failed.GetProperty("messageId").GetInt32(), failed.GetProperty("detail").GetString()));
        Assert.Contains("Agent 1: woken by chat message #1 (profile 'claude')", Stderr());
        Assert.Contains(script.Tmux.Named("kill-pane"), a => a[2] == script.Claudes[1].Pane);
        Assert.Single(script.Tmux.Named("load-buffer"));
    }

    [InteractiveRelayFact]
    public async Task ClearingTheSession_TypesExit_AndKillsAPaneStillThereAfterFiveSeconds()
    {
        var time = new ManualTimeProvider();
        var script = new ClaudeScript();
        script.Tmux.KeepOnExit = true;
        DateTimeOffset? exitTyped = null, killed = null;
        script.OnCommand = args =>
        {
            if (args[0] == "send-keys" && args[^1] == "/exit") exitTyped ??= time.GetUtcNow();
            if (args[0] == "kill-pane" && script.Claudes.Any(c => c.Pane == args[2])) killed ??= time.GetUtcNow();
        };
        var parent = new ScriptedProvider(Agent(), Text("root answer"));
        await using (var repl = await CreateAsync(parent, script, Terminal("delegate it\n/clear\n"), time: time))
        {
            var running = repl.RunAsync();
            await WaitUntil(() => exitTyped is not null);
            using var timeout = new CancellationTokenSource(Wait);
            while (killed is null)
            {
                time.Advance(TimeSpan.FromMilliseconds(500));
                await Task.Delay(5, timeout.Token);
            }

            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        var claude = Assert.Single(script.Claudes);
        Assert.Contains(script.Tmux.To(claude.Pane), a => a.SequenceEqual(["send-keys", "-t", claude.Pane, "-l", "/exit"]));
        Assert.Equal(["kill-pane", "-t", claude.Pane], script.Tmux.Named("kill-pane").Single(a => a[2] == claude.Pane));
        Assert.True(killed - exitTyped >= TimeSpan.FromSeconds(5));
    }

    // ----- Review follow-ups -----

    private ConsoleTerminal Gated(GatedInput input) => new(input, _stdout, _stderr, onExit: _ => { }, width: 200);

    private string ChatText() => File.Exists(SessionChat.PathFor(Chats, ParentId)) ? LockedFile.Read(SessionChat.PathFor(Chats, ParentId)) : "";

    /// <summary>
    /// A turn typed into an idle child's pane is no run: its prompt and answer are recorded, a chat message waiting for it
    /// comes with its PostToolUse, it starts no status line or count, and the idle timer firing during it closes nothing;
    /// its Stop starts the idle time again.
    /// </summary>
    [InteractiveRelayFact]
    public async Task ATurnTypedIntoThePane_IsRecorded_GetsTheChat_AndHoldsOffTheIdleClose()
    {
        var time = new ManualTimeProvider();
        var script = new ClaudeScript();
        var parent = new ScriptedProvider(Agent(), Text("root answer"));
        var input = new GatedInput("delegate it");
        string? prompted = "unset", delivered = null, stopped = "unset";
        await using (var repl = await CreateAsync(parent, script, Gated(input), Settings(idleMinutes: 1), time: time))
        {
            var running = repl.RunAsync();
            await WaitUntil(() => input.Reads >= 2);
            var claude = Assert.Single(script.Claudes);

            prompted = await claude.Prompt("typed");
            File.AppendAllText(Path.Combine(Sessions, ParentId + ".chat.inbox"), "a note for the typed turn\n");
            await WaitUntil(() => ChatText().Contains("a note for the typed turn"));

            // The idle time passes during the typed turn: nothing is closed.
            time.Advance(TimeSpan.FromMinutes(1));
            await Task.Delay(300);
            Assert.DoesNotContain(script.Tmux.To(claude.Pane), a => a.Contains("/exit"));
            delivered = FakeClaude.Context(await claude.PostTool());
            stopped = await claude.Stop("typed answer");

            // Its Stop starts the idle time again: a minute later the pane closes.
            time.Advance(TimeSpan.FromMinutes(1));
            await WaitUntil(() => !script.Tmux.IsOpen(claude.Pane));
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Null(prompted);
        Assert.Null(stopped);
        Assert.StartsWith("<cn-context kind=\"chat\">\nSession chat messages for agent-1,", delivered);
        Assert.Contains("a note for the typed turn", delivered);
        (string, string)[] transcript = [("user", "explain the map"), ("assistant", "answer"), ("user", "typed"), ("assistant", "typed answer")];
        Assert.Equal(transcript, Transcript());
        // No run: the only start and finish lines are the Agent run's, its count untouched by the typed turn's call.
        string stderr = Stderr();
        Assert.Single(stderr.Split('\n'), l => l.StartsWith("Agent 1: started", StringComparison.Ordinal));
        Assert.Single(stderr.Split('\n'), l => l == "Agent 1: completed (0 tool calls)");
    }

    private const string CoreClaudeDialogNotice = "Agent 1: answer Claude Code's dialog in Core terminal t1b (Herdr App → Agents, or hc attach t1b on the same Core).";
    private const string CoreClaudeCheckNotice = "Agent 1: check Claude Code in Core terminal t1b (Herdr App → Agents, or hc attach t1b on the same Core).";
    private const string CoreJevSuffix = " Jev can't safely answer on Core.";

    [PlatformFact(Needs.Unix | Needs.Python3)]
    public async Task Core_LeavesDialogsToTheOperator_RetainsAKeptPane_AndNeverPostsAManualAnswerAsTheWake()
    {
        var hc = HerdrCorePanesTests.WriteHc(Path.Combine(_root, "hc"));
        string FileInRoot(string name) => Path.Combine(_root, name);
        File.WriteAllText(FileInRoot("mode"), "relay");
        File.WriteAllText(FileInRoot("screen"), InteractiveRelayTests.TrustDialog);
        var engine = new RecordingDecisionEngine((_, _, _) => Task.FromResult(DialogPick("Yes, I trust this folder", 1)));
        var settings = Settings(tmux: false, idleMinutes: 1, jev: new JevSettings(ApiKey: "", Enabled: true,
            Agy: new JevAgySettings(new JevDecisionPointSettings(Enabled: false)))) with { Herdr = new HerdrSettings(Panes: true) };
        var parent = new ScriptedProvider(Agent(), Text("root answer"));
        var input = new GatedInput("delegate it");
        var time = new ManualTimeProvider();
        using var timeout = new CancellationTokenSource(Wait);
        string wake;
        await using (var repl = await CreateAsync(parent, new ClaudeScript(), Gated(input), settings, engine: engine, time: time,
            resolveExecutable: name => name switch { "hc" => hc, "claude" => ClaudePath, _ => null }))
        {
            var running = repl.RunAsync(timeout.Token);
            await WaitUntil(() => Stderr().Contains(CoreClaudeDialogNotice + CoreJevSuffix));
            await HerdrCorePanesTests.PollScreenAsync(_root, time, timeout.Token);
            File.WriteAllText(FileInRoot("screen"), "private approval prompt\nEnter to confirm");
            await HerdrCorePanesTests.PollScreenAsync(_root, time, timeout.Token);
            await HerdrCorePanesTests.PollScreenAsync(_root, time, timeout.Token);
            Assert.Single(Stderr().Split('\n'), line => line == CoreClaudeDialogNotice + CoreJevSuffix);
            Assert.Single(Stderr().Split('\n'), line => line == CoreClaudeDialogNotice);
            Assert.DoesNotContain("terminal.send", HerdrCorePanesTests.ReadMethods(_root));

            // Startup is authoritative, but a missing capture is not an input prompt or a detected dialog.
            File.WriteAllText(FileInRoot("screen-unavailable"), "");
            var claude = FakeClaude.From(["--settings", File.ReadAllText(FileInRoot("settings"))], "t1b");
            await claude.SessionStart();
            await WaitUntil(() => Stderr().Contains(CoreClaudeCheckNotice));
            await HerdrCorePanesTests.PollScreenAsync(_root, time, timeout.Token);
            File.Delete(FileInRoot("screen-unavailable"));
            await HerdrCorePanesTests.PollScreenAsync(_root, time, timeout.Token);
            await HerdrCorePanesTests.PollScreenAsync(_root, time, timeout.Token);
            Assert.Single(Stderr().Split('\n'), line => line == CoreClaudeCheckNotice);
            Assert.Equal(2, Stderr().Split('\n').Count(line => line == CoreClaudeDialogNotice));
            Assert.DoesNotContain("terminal.send", HerdrCorePanesTests.ReadMethods(_root));
            File.Delete(FileInRoot("screen"));
            await WaitUntil(() => time.NextDueIn is not null);
            time.Advance(Repl.InteractivePoll);
            await WaitUntil(() => File.Exists(FileInRoot("sending")));
            File.Delete(FileInRoot("sending"));
            await claude.Prompt("explain the map");

            // Mid-run delivery still deduplicates by parsed key, not by whether the dialog disappears.
            File.WriteAllText(FileInRoot("screen"), InteractiveRelayTests.TrustDialog);
            await HerdrCorePanesTests.PollScreenAsync(_root, time, timeout.Token);
            await HerdrCorePanesTests.PollScreenAsync(_root, time, timeout.Token);
            Assert.Equal(3, Stderr().Split('\n').Count(line => line == CoreClaudeDialogNotice));
            File.WriteAllText(FileInRoot("screen"), InteractiveRelayTests.TrustDialog.Replace("work2", "different-workspace"));
            await HerdrCorePanesTests.PollScreenAsync(_root, time, timeout.Token);
            Assert.Equal(4, Stderr().Split('\n').Count(line => line == CoreClaudeDialogNotice));
            File.Delete(FileInRoot("screen"));
            await claude.Stop("task answer");
            await WaitUntil(() => input.Reads >= 2);

            // The operator has changed keep; an idle close must not abandon the handle or reopen a duplicate.
            File.WriteAllText(FileInRoot("mode"), "keep");
            time.Advance(TimeSpan.FromMinutes(1));
            await WaitUntil(() => File.Exists(FileInRoot("kept")));
            File.WriteAllText(FileInRoot("mode"), "relay");

            // Core has no tmux chat inbox: send the operator mention through the panel.
            repl.HerdrPanelConnection = () => true;
            Assert.Null(await repl.HandleHerdrPanelAsync(new()
            {
                ["session"] = ParentId, ["action"] = "chat", ["text"] = "@agent-1 report your findings"
            }, timeout.Token));
            await WaitUntil(() => File.Exists(FileInRoot("sending")));
            wake = File.ReadAllText(FileInRoot("prompt"));
            Assert.Contains("report your findings", wake);

            // Core waits for a human draft. These hooks must complete without waiting for the delayed send.
            await claude.Prompt("manual draft");
            await claude.PostTool();
            await claude.Stop("private answer").WaitAsync(timeout.Token);
            await claude.Prompt("other draft");
            await claude.StopFailure("failed", "private failure");
            File.Delete(FileInRoot("sending"));
            await claude.Prompt(wake.ReplaceLineEndings("\r\n"));
            await claude.Stop("wake answer");
            await WaitUntil(() => ChatText().Contains("wake answer"));
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.DoesNotContain("private answer", ChatText());
        Assert.DoesNotContain("private failure", ChatText());
        Assert.Equal(["explain the map", "task answer", "manual draft", "private answer", "other draft", wake, "wake answer"], Transcript().Select(m => m.Text));
        var calls = HerdrCorePanesTests.ReadMethods(_root);
        Assert.Single(calls, method => method == "terminal.run");
        Assert.Equal(2, calls.Count(method => method == "terminal.send"));
        Assert.DoesNotContain("terminal.keys", calls);
        Assert.DoesNotContain("terminal.interrupt", calls);
        Assert.Empty(engine.Requests);
        string stderr = Stderr();
        Assert.Single(stderr.Split('\n'), line => line == CoreClaudeDialogNotice + CoreJevSuffix);
        Assert.DoesNotContain("hc attach t7", stderr);
        Assert.DoesNotContain("private approval prompt", stderr);
        Assert.DoesNotContain("Yes, I trust this folder", stderr);
        Assert.DoesNotContain("different-workspace", stderr);
        Assert.DoesNotContain(SessionFiles.Lines(Path.ChangeExtension(ChildFile(), "log.jsonl")), line => line.GetProperty("kind").GetString() == "jev");
    }

    [PlatformFact(Needs.Unix | Needs.Python3)]
    public Task Core_ParsedDialogDoesNotMentionJev_WhenJevIsOff() => CoreStartupEndsAsync(new JevSettings(ApiKey: "", Enabled: false));

    [PlatformFact(Needs.Unix | Needs.Python3)]
    public Task Core_ParsedDialogDoesNotMentionJev_WhenThePointIsDisabled_AndCtrlCCancelsStartup() => CoreStartupEndsAsync(
        new JevSettings(ApiKey: "", Enabled: true, Claude: new JevClaudeSettings(new JevDecisionPointSettings(Enabled: false))), cancel: true);

    [PlatformFact(Needs.Unix | Needs.Python3)]
    public Task Core_ParsedDialogDoesNotMentionJev_WhenNoEngineIsAvailable() => CoreStartupEndsAsync(new JevSettings(ApiKey: "", Enabled: true), hasEngine: false);

    private async Task CoreStartupEndsAsync(JevSettings jev, bool hasEngine = true, bool cancel = false)
    {
        var hc = HerdrCorePanesTests.WriteHc(Path.Combine(_root, "hc"));
        File.WriteAllText(Path.Combine(_root, "mode"), "relay");
        File.WriteAllText(Path.Combine(_root, "screen"), InteractiveRelayTests.TrustDialog);
        var engine = hasEngine ? new RecordingDecisionEngine((_, _, _) => Task.FromResult(DialogPick("Yes, I trust this folder", 1))) : null;
        var settings = Settings(tmux: false, jev: jev) with { Herdr = new HerdrSettings(Panes: true) };
        var parent = cancel ? new ScriptedProvider(Agent()) : new ScriptedProvider(Agent(), Text("root answer"));
        var terminal = Terminal("delegate it\n");
        var time = new ManualTimeProvider();
        using var timeout = new CancellationTokenSource(Wait);
        await using (var repl = await CreateAsync(parent, new ClaudeScript(), terminal, settings, engine: engine, time: time,
            resolveExecutable: name => name switch { "hc" => hc, "claude" => ClaudePath, _ => null }))
        {
            var running = repl.RunAsync(timeout.Token);
            await WaitUntil(() => Stderr().Contains(CoreClaudeDialogNotice));
            await HerdrCorePanesTests.PollScreenAsync(_root, time, timeout.Token);
            if (cancel) terminal.HandleCancelKey();
            else time.Advance(Repl.InteractiveStartTimeout);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        if (cancel) Assert.Contains("Agent 1: canceled (0 tool calls)", Stderr());
        else Assert.Equal(Repl.ClaudeDidNotStart, ToolResult(parent.Requests[1], "spawn"));
        Assert.Single(Stderr().Split('\n'), line => line == CoreClaudeDialogNotice);
        Assert.DoesNotContain(CoreJevSuffix, Stderr());
        Assert.Empty(engine?.Requests ?? []);
        var calls = HerdrCorePanesTests.ReadMethods(_root);
        Assert.Single(calls, method => method == "terminal.kill");
        Assert.DoesNotContain("terminal.send", calls);
        Assert.DoesNotContain("terminal.keys", calls);
        Assert.DoesNotContain("terminal.interrupt", calls);
        Assert.DoesNotContain(SessionFiles.Lines(Path.ChangeExtension(ChildFile(), "log.jsonl")), line => line.GetProperty("kind").GetString() == "jev");
    }

    [InteractiveRelayTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOperatorMentionWaitsForATypedTurnAndOnlyPostsTheWakeAnswer(bool failTypedTurn)
    {
        var script = new ClaudeScript
        {
            OnPaste = async (claude, text, number) =>
            {
                await claude.Prompt(text);
                await claude.Stop(number == 1 ? "task answer" : "wake answer");
            }
        };
        var input = new GatedInput("delegate it");
        var parent = new ScriptedProvider(Agent(), Text("root answer"));
        await using (var repl = await CreateAsync(parent, script, Gated(input)))
        {
            var running = repl.RunAsync();
            await WaitUntil(() => input.Reads >= 2);
            var claude = Assert.Single(script.Claudes);
            await claude.Prompt("typed");
            File.AppendAllText(Path.Combine(Sessions, ParentId + ".chat.inbox"), "@agent-1 report your findings\n");
            await WaitUntil(() => Stderr().Contains("waiting for the turn in the claude pane") || script.Tmux.Named("load-buffer").Length > 1);
            Assert.Single(script.Tmux.Named("load-buffer"));
            Assert.DoesNotContain("wake answer", ChatText());
            // Its PostToolUse can still read chat: the pending wake hasn't consumed the mention.
            Assert.Contains("report your findings", FakeClaude.Context(await claude.PostTool()));
            if (failTypedTurn)
                await claude.StopFailure("failed", "typed failure");
            else
                await claude.Stop("typed answer");

            await WaitUntil(() => ChatText().Contains("wake answer"));
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        await script.Done.WaitAsync(Wait);
        var wake = script.Tmux.Commands.Last(c => c.Args[0] == "load-buffer").Input!;
        Assert.StartsWith(Repl.WakePrompt, wake);
        Assert.Contains("@agent-1 report your findings", wake);
        Assert.DoesNotContain("typed answer", ChatText());
        Assert.DoesNotContain("typed failure", ChatText());
        string[] typed = failTypedTurn ? ["typed"] : ["typed", "typed answer"];
        Assert.Equal(["explain the map", "task answer", .. typed, wake, "wake answer"], Transcript().Select(m => m.Text));
    }

    [InteractiveRelayTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATypedTurnThatAnswersTheOperatorOrReadsAMainMention_NeedsNoWakePaste(bool fromOperator)
    {
        var script = new ClaudeScript();
        var input = new GatedInput("delegate it");
        var mention = Call("ChatPost", new { text = "report your findings", mentions = new[] { "agent-1" } }, "ping");
        var parent = new ScriptedProvider(Agent(), Text("root answer"), mention, Text("done"));
        await using (var repl = await CreateAsync(parent, script, Gated(input)))
        {
            var running = repl.RunAsync();
            await WaitUntil(() => input.Reads >= 2);
            var claude = Assert.Single(script.Claudes);
            await claude.Prompt("typed");
            if (fromOperator)
                File.AppendAllText(Path.Combine(Sessions, ParentId + ".chat.inbox"), "@agent-1 report your findings\n");
            else
                input.Give("ping it");

            await WaitUntil(() => Stderr().Contains("waiting for the turn in the claude pane"));
            Assert.Contains("report your findings", FakeClaude.Context(await claude.PostTool()));
            if (fromOperator)
                Assert.Contains("posted message", FakeClaude.Context(await claude.Bash("codeninja-chat post 'no issues'")));
            await claude.Stop("typed answer");

            // The REPL drains all scheduled wakes before reading the next prompt.
            if (fromOperator) input.Give("");
            await WaitUntil(() => input.Reads >= 3);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        await script.Done.WaitAsync(Wait);
        Assert.Single(script.Tmux.Named("load-buffer"));
        Assert.Equal(["explain the map", "answer", "typed", "typed answer"], Transcript().Select(m => m.Text));
        var posts = SessionFiles.Lines(SessionChat.PathFor(Chats, ParentId))
            .Where(l => l.GetProperty("t").GetString() == "msg" && l.GetProperty("sender").GetString() == "agent-1");
        Assert.Equal(fromOperator ? ["no issues"] : Array.Empty<string>(), posts.Select(p => p.GetProperty("text").GetString()));
    }

    /// <summary>A child that joins a chat that already holds messages gets the join block on its task's prompt.</summary>
    [InteractiveRelayFact]
    public async Task ATaskJoiningAChatWithMessages_GetsTheJoinBlockOnItsPrompt()
    {
        string? joined = null;
        var script = new ClaudeScript
        {
            OnPaste = async (claude, text, _) =>
            {
                joined = FakeClaude.Context(await claude.Prompt(text));
                await claude.Stop("A");
            }
        };
        var parent = new ScriptedProvider(Call("ChatPost", new { text = "before you came" }, "p1"), Agent(), Text("root answer"));
        await using (var repl = await CreateAsync(parent, script, Terminal("delegate it\n")))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        await script.Done.WaitAsync(Wait);
        Assert.StartsWith("<cn-context kind=\"chat\">\nSession chat messages for agent-1,", joined);
        Assert.Contains("Agents: main (running), agent-1 (you, running): ask claude", joined);
        Assert.EndsWith("You are agent-1. The session chat holds 1 earlier message; ChatRead returns them.\n</cn-context>", joined);
        Assert.DoesNotContain("before you came", joined);
        Assert.Equal("A", ToolResult(parent.Requests[2], "spawn"));
    }

    /// <summary>A claude that exits after its task, with no Stop, fails the run, and the member shows as closed.</summary>
    [InteractiveRelayFact]
    public async Task AClaudeThatExitsDuringARun_FailsIt_AndTheMemberShowsAsClosed()
    {
        var time = new ManualTimeProvider();
        var script = new ClaudeScript();
        script.OnPaste = async (claude, text, _) =>
        {
            await claude.Prompt(text);
            script.Tmux.Exit(claude.Pane);
        };
        var parent = new ScriptedProvider((number, _, _) => Task.FromResult(number switch
        {
            1 => Agent(),
            3 => Call("ChatRead", new { }, "read"),
            _ => Text("root " + number)
        }));
        var input = new GatedInput("delegate it");
        await using (var repl = await CreateAsync(parent, script, Gated(input), time: time))
        {
            var running = repl.RunAsync();
            // The run looks at its pane every 2 s, and finds it gone. The clock moves on the thread pool: the REPL the timer
            // resumes runs on into its next prompt read, which blocks.
            using var timeout = new CancellationTokenSource(Wait);
            while (input.Reads < 2)
            {
                _ = Task.Run(() => time.Advance(TimeSpan.FromSeconds(2)));
                await Task.Delay(10, timeout.Token);
            }

            input.Give("read the chat");
            await WaitUntil(() => input.Reads >= 3);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Equal("error: child failed: claude exited", ToolResult(parent.Requests[1], "spawn"));
        Assert.Contains("agent-1 (closed): ask claude", ToolResult(parent.Requests[3], "read"));
        Assert.Contains("Agent 1: failed (0 tool calls)", Stderr());
    }

    /// <summary>A claude that exits while idle (an /exit typed in its pane) is reopened with --resume by a mention.</summary>
    [InteractiveRelayFact]
    public async Task AClaudeThatExitsWhileIdle_IsReopenedWithResumeByAMention()
    {
        var script = new ClaudeScript
        {
            OnPaste = async (claude, text, number) =>
            {
                await claude.Prompt(text);
                await claude.Stop(number == 1 ? "A" : "W");
            }
        };
        var parent = new ScriptedProvider((number, _, _) => Task.FromResult(number switch
        {
            1 => Agent(),
            3 => Call("ChatPost", new { text = "are you there", mentions = new[] { "agent-1" } }, "ping"),
            _ => Text("root " + number)
        }));
        var input = new GatedInput("delegate it");
        await using (var repl = await CreateAsync(parent, script, Gated(input)))
        {
            var running = repl.RunAsync();
            await WaitUntil(() => input.Reads >= 2);
            script.Tmux.Exit(script.Claudes[0].Pane);
            input.Give("ping it");
            await WaitUntil(() => input.Reads >= 3);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        await script.Done.WaitAsync(Wait);
        Assert.Equal(2, script.Claudes.Length);
        var reopened = script.Tmux.Named("split-window").Where(a => a.Contains("--settings")).ToArray()[1];
        Assert.Equal(SessionFiles.Lines(ChildFile())[0].GetProperty("claudeSessionId").GetString(), reopened[Array.IndexOf(reopened, "--resume") + 1]);
        Assert.Equal(script.Claudes[1].Pane, script.Tmux.Named("paste-buffer")[1][^1]);
        (string, string)[] transcript = [("user", "explain the map"), ("assistant", "A"), ("user", script.Tmux.Commands.Last(c => c.Args[0] == "load-buffer").Input!), ("assistant", "W")];
        Assert.Equal(transcript, Transcript());
    }

    /// <summary>The type's body comes first in the appended system prompt, then a blank line and the chat block.</summary>
    [InteractiveRelayFact]
    public async Task ATypesBody_ComesBeforeTheChatBlock_InTheAppendedSystemPrompt()
    {
        WriteAgentType("brief", "", "Be brief.\n");
        var script = new ClaudeScript();
        var parent = new ScriptedProvider(Agent(type: "brief"), Text("root answer"));
        await using (var repl = await CreateAsync(parent, script, Terminal("delegate it\n")))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        var split = script.Tmux.Named("split-window").Single(a => a.Contains("--settings"));
        Assert.Equal("Be brief.\n\n" + Repl.InteractiveChatPromptBlock("agent-1"), split[Array.IndexOf(split, "--append-system-prompt") + 1]);
    }

    /// <summary>
    /// A task that starts with <c>/</c> (a slash command) or <c>!</c> (a shell command in Claude Code) is pasted after one
    /// space, a plain prompt, and recorded as given.
    /// </summary>
    [InteractiveRelayTheory]
    [InlineData("/compact the map")]
    [InlineData("!rm -rf build")]
    public async Task ATaskThatStartsWithASlashOrABang_IsPastedAfterOneSpace_AndRecordedAsGiven(string task)
    {
        var script = new ClaudeScript();
        var parent = new ScriptedProvider(Agent(prompt: task), Text("root answer"));
        await using (var repl = await CreateAsync(parent, script, Terminal("delegate it\n")))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        Assert.Equal(" " + task, script.Tmux.Commands.Single(c => c.Args[0] == "load-buffer").Input);
        (string, string)[] transcript = [("user", task), ("assistant", "answer")];
        Assert.Equal(transcript, Transcript());
    }

    private const string PermissionDialog = """
                                             Bash command
                                               rm -rf build
                                             Do you want to proceed?
                                             ❯ 1. Yes
                                               2. No, and tell Claude what to do differently
                                             Enter to confirm · Esc to cancel
                                            """;

    /// <summary>
    /// A dialog the pane shows during a run (a permission question) writes one status line, however often the run looks;
    /// one still shown when the session ends gets kill-pane, with no /exit typed, whose Enter would confirm it.
    /// </summary>
    [InteractiveRelayFact]
    public async Task ADialogDuringARun_WritesOneStatusLine_AndADialogAtTheEnd_IsKilledWithoutTypingExit()
    {
        var time = new ManualTimeProvider();
        var dialog = false;
        var script = new ClaudeScript();
        script.Tmux.Screen = _ => Volatile.Read(ref dialog) ? PermissionDialog : "";
        script.OnPaste = async (claude, text, _) =>
        {
            await claude.Prompt(text);
            Volatile.Write(ref dialog, true);
            for (int i = 0; i < 2; i++)
            {
                int captures = script.Tmux.Named("capture-pane").Length;
                time.Advance(Repl.InteractiveRunPoll);
                await WaitUntil(() => script.Tmux.Named("capture-pane").Length > captures);
            }

            await claude.Stop("A");
        };
        var parent = new ScriptedProvider(Agent(), Text("root answer"));
        await using (var repl = await CreateAsync(parent, script, Terminal("delegate it\n"), time: time))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        await script.Done.WaitAsync(Wait);
        var claude = Assert.Single(script.Claudes);
        Assert.Equal("A", ToolResult(parent.Requests[1], "spawn"));
        Assert.Single(Stderr().Split('\n'), l => l == "Agent 1: answer Claude Code's dialog in its pane");
        Assert.Contains(script.Tmux.Named("kill-pane"), a => a.SequenceEqual(["kill-pane", "-t", claude.Pane]));
        Assert.DoesNotContain(script.Tmux.To(claude.Pane), a => a.Contains("/exit"));
    }

    /// <summary>An idle time above what a timer takes is cut to its limit instead of failing the run.</summary>
    [InteractiveRelayFact]
    public async Task AnIdleTimeAboveTheTimersLimit_IsCutToIt()
    {
        var script = new ClaudeScript();
        var parent = new ScriptedProvider(Agent(), Text("root answer"));
        await using (var repl = await CreateAsync(parent, script, Terminal("delegate it\n"), Settings(idleMinutes: int.MaxValue)))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        Assert.Equal("answer", ToolResult(parent.Requests[1], "spawn"));
    }
}
