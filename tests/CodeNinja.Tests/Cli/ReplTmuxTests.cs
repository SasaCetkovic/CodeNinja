using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Session;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// Sub-agents in tmux panes (<c>tmux.enabled</c>) through real <c>Agent</c> calls on <see cref="TestRepl"/>, with a fake
/// tmux that records each command's argument list, answers <c>split-window</c> with <c>%N 100</c> and snapshots the
/// pane's feed file on <c>kill-pane</c>: the layout (side by side, stacked, a finished pane closed before the next
/// opens), the feed's content for a CodeNinja and a runner child, the lifetime (open at the prompt, closed when the
/// next line is submitted and at dispose), the startup check, failed tmux commands, and a main terminal that is the same with panes on and off.
/// </summary>
public sealed class ReplTmuxTests : IDisposable
{
    private const string Replace = "\u001b[1A\r\u001b[2K";

    private readonly string _root = Directory.CreateTempSubdirectory("cn-tmux-").FullName;
    private readonly StringWriter _stdout = new();
    private readonly StringWriter _stderr = new();

    private string Project => Path.Combine(_root, "project");
    private string Home => Path.Combine(_root, "home");
    private string Xdg => Path.Combine(_root, "config");
    private string Sessions => Path.Combine(_root, "sessions");

    public ReplTmuxTests()
    {
        Directory.CreateDirectory(Project);
        Directory.CreateDirectory(Home);
        Directory.CreateDirectory(Xdg);
    }

    public void Dispose() => Directory.Delete(_root, true);

    private static Settings Settings(bool? tmux = true) => new(
        DefaultProfile: "parent", Profiles: new(StringComparer.OrdinalIgnoreCase)
        {
            ["parent"] = new(ModelId: "parent-model", Provider: new("https://example.com/v1", "key"), PromptVariant: "glm"),
        },
        // Hermetic: the default router is Jev; an empty key keeps it offline even when TYPESAFE_API_KEY is set.
        Jev: new JevSettings(ApiKey: ""),
        Tmux: tmux is null ? null : new TmuxSettings(tmux));

    /// <summary>Inside tmux, in pane <c>%0</c>.</summary>
    private static string? InsideTmux(string name) => name switch
    {
        "TMUX" => "/tmp/tmux-1000/default,4242,0",
        "TMUX_PANE" => "%0",
        _ => null
    };

    private async Task<Repl> CreateAsync(Handler[] handlers, FakeTmux? tmux, ITerminal? terminal = null, Settings? settings = null,
        Func<string, string?>? environment = null, string? sessions = null, Func<string, string?>? resolveExecutable = null,
        AgentMode mode = AgentMode.Ask, JsonLinesOutput? jsonLines = null)
    {
        settings ??= Settings();
        var queue = new Queue<Handler>(handlers);
        return await TestRepl.CreateAsync(Project, settings, settings.Profiles!["parent"],
            terminal ?? new OneShotTerminal(_stdout, _stderr),
            new ReplOptions
            {
                SessionClientFactory = (profile, ids) =>
                {
                    lock (queue) return new ChatCompletionsClient(new HttpClient(queue.Dequeue()), profile, sessionCallIds: ids, disposeHttpClient: true);
                },
                SessionFolder = sessions ?? Sessions, InitialMode = mode, ProfileName = "parent", JsonLines = jsonLines,
                UserHomeOverride = Home, XdgConfigHomeOverride = Xdg,
                // Hermetic: tmux resolves (the fake runs it), claude and agy only when a test supplies a fake runner.
                ResolveExecutable = name => name == "tmux" ? "/usr/bin/tmux" : resolveExecutable?.Invoke(name),
                TmuxRunner = tmux,
                TmuxEnvironment = environment ?? InsideTmux
            });
    }

    private sealed class Handler(params string[] rounds) : HttpMessageHandler
    {
        private readonly Queue<string> _rounds = new(rounds);
        public Func<CancellationToken, Task>? OnRequestAsync { get; init; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (OnRequestAsync is not null) await OnRequestAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            string response;
            lock (_rounds) response = _rounds.Count > 0 ? _rounds.Dequeue() : Text("root answer");
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + response + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }

    /// <summary>
    /// A tmux that records every command: <c>split-window</c> opens <c>%1</c>, <c>%2</c>, … 100 columns wide,
    /// <c>kill-pane</c> snapshots the pane's feed file first, and <see cref="Answer"/> can replace any answer.
    /// </summary>
    private sealed class FakeTmux : ITmuxRunner
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<string, string> _feeds = new(StringComparer.Ordinal);
        private int _opened;

        public List<string[]> Commands { get; } = [];
        public Dictionary<string, string> Snapshots { get; } = new(StringComparer.Ordinal);
        public Func<string[], TmuxResult?>? Answer { get; init; }
        public Action<string[]>? OnCommand { get; init; }

        public Task<TmuxResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            var args = arguments.ToArray();
            lock (_lock)
            {
                Commands.Add(args);
                OnCommand?.Invoke(args);
                if (args[0] == "kill-pane" && _feeds.TryGetValue(args[2], out var feed))
                    Snapshots[args[2]] = ReadShared(feed);
                if (Answer?.Invoke(args) is { } answer)
                    return Task.FromResult(answer);
                if (args[0] != "split-window")
                    return Task.FromResult(TmuxResult.Success());
                string id = "%" + ++_opened;
                // The feed follows the viewer's name: tmux-pane <feed> <pid>, or tmux-chat <feed> <inbox> <pid>.
                _feeds[id] = args[Array.FindIndex(args, a => a is "tmux-pane" or "tmux-chat") + 1];
                return Task.FromResult(TmuxResult.Success(id + " 100\n"));
            }
        }

        public string[][] Named(string subcommand)
        {
            lock (_lock) return Commands.Where(c => c[0] == subcommand).ToArray();
        }
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>The feed as the pane shows it: each in-place rewrite replaces the line above it.</summary>
    private static List<string> Screen(string feed)
    {
        var screen = new List<string>();
        var segments = feed.Replace("\r\n", "\n").Split(Replace);
        for (int i = 0; i < segments.Length; i++)
        {
            if (i > 0) screen.RemoveAt(screen.Count - 1);
            var lines = segments[i].Split('\n');
            screen.AddRange(lines[..^1]);
            if (lines[^1].Length > 0) screen.Add(lines[^1]);
        }
        return screen;
    }

    private static string Text(string content) => JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content } } } }, TestJson.Options);
    private static string Call(string name, object arguments, string id = "call", string? content = null, string? reasoning = null) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content, reasoning_content = reasoning,
            tool_calls = new[] { new { index = 0, id, type = "function", function = new { name, arguments = JsonSerializer.Serialize(arguments, TestJson.Options) } } } } } } }, TestJson.Options);
    private static string Agent(string description = "inspect repository", string prompt = "independent task", string id = "spawn", string? type = null) =>
        Call("Agent", type is null ? new { description, prompt } : new { description, prompt, subagent_type = type }, id);
    private static string Batch(params (string Name, object Arguments, string Id)[] calls) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new
        {
            tool_calls = calls.Select((call, index) => new
            {
                index, id = call.Id, type = "function",
                function = new { name = call.Name, arguments = JsonSerializer.Serialize(call.Arguments, TestJson.Options) }
            }).ToArray()
        } } } }, TestJson.Options);

    private string ParentId(string? sessions = null) => SessionFiles.IdOf(SessionFiles.Single(sessions ?? Sessions));
    private string Feed(int child) => Path.Combine(Sessions, ParentId() + "." + child + ".pane");
    private string[] PaneFiles(string? sessions = null) =>
        Directory.Exists(sessions ?? Sessions) ? Directory.GetFiles(sessions ?? Sessions, "*.pane") : [];

    private static JsonElement[] LogLines(string path, string kind) => !File.Exists(path)
        ? []
        : File.ReadLines(path).Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .Where(line => line.GetProperty("kind").GetString() == kind).ToArray();

    private string RootLog() => Path.Combine(Sessions, ParentId() + ".log.jsonl");
    private string ChildLog(int child) => Path.Combine(Sessions, ParentId() + "." + child + ".log.jsonl");

    private static string[] SplitCommand(string target, string direction, string feed) =>
    [
        "split-window", "-d", direction, "-t", target, "-P", "-F", "#{pane_id} #{pane_width}", "--",
        .. TmuxPanes.ViewerCommand(Environment.ProcessPath!, Environment.GetCommandLineArgs()[0]),
        "tmux-pane", feed, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)
    ];

    [Fact]
    public async Task Default_SettingUnset_RunsNoTmuxCommand_AndTheMainTerminalIsTheSameAsWithPanesOn()
    {
        // The same one-shot run three times: panes off (unset and false) and on; with the ids made equal, the main
        // terminal's stdout and stderr are byte for byte the same.
        string Run(string folder) => Path.Combine(_root, folder);
        var outputs = new List<(string Stdout, string Stderr)>();
        var tmuxes = new List<FakeTmux>();
        foreach (var (folder, setting) in new[] { ("off", (bool?)null), ("false", false), ("on", true) })
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var tmux = new FakeTmux();
            tmuxes.Add(tmux);
            File.WriteAllText(Path.Combine(Project, "read.txt"), "file text");
            await using (var repl = await CreateAsync(
                             [new Handler(Agent()), new Handler(Call("Read", new { file_path = Path.Combine(Project, "read.txt") }, "child-read", "CHILD TEXT"), Text("CHILD ANSWER"))],
                             tmux, new OneShotTerminal(stdout, stderr), Settings(setting), sessions: Run(folder)))
            {
                Assert.Equal(0, await repl.RunOneShotAsync("go"));
            }

            string id = ParentId(Run(folder));
            outputs.Add((stdout.ToString().Replace(id, "<id>"), stderr.ToString().Replace(id, "<id>")));
            Assert.Empty(PaneFiles(Run(folder)));
        }

        Assert.Empty(tmuxes[0].Commands);
        Assert.Empty(tmuxes[1].Commands);
        Assert.Equal(["split-window", "select-pane", "kill-pane"], tmuxes[2].Commands.Select(c => c[0]));
        Assert.Equal(outputs[0], outputs[1]);
        Assert.Equal(outputs[0], outputs[2]);
        Assert.Contains("Agent <id>.1: started: inspect repository (profile 'parent')", outputs[0].Stderr);
        Assert.Contains("Agent <id>.1: completed (1 tool call)", outputs[0].Stderr);
        Assert.DoesNotContain("CHILD", outputs[0].Stdout + outputs[0].Stderr);
        Assert.Equal("root answer" + Environment.NewLine, outputs[0].Stdout);
    }

    [Fact]
    public async Task FirstPane_SplitsTheMainPaneSideBySide_TitlesIt_AndDisposeClosesIt()
    {
        var tmux = new FakeTmux();
        await using (var repl = await CreateAsync([new Handler(Agent()), new Handler(Text("child answer"))], tmux))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));

            // The finished child's pane stays open until the REPL is disposed.
            Assert.Equal(2, tmux.Commands.Count);
            Assert.True(File.Exists(Feed(1)));
        }

        string childId = ParentId() + ".1";
        Assert.Equal(SplitCommand("%0", "-h", Path.Combine(Sessions, childId + ".pane")), tmux.Commands[0]);
        Assert.Equal(["select-pane", "-t", "%1", "-T", $"Agent {childId}: inspect repository"], tmux.Commands[1]);
        Assert.Equal(["kill-pane", "-t", "%1"], tmux.Commands[2]);
        Assert.Equal(3, tmux.Commands.Count);
        Assert.Empty(PaneFiles());
        Assert.Empty(LogLines(RootLog(), "tmux"));
        Assert.Empty(LogLines(ChildLog(1), "tmux"));
    }

    [Fact]
    public async Task ParallelChildren_TheSecondPaneStacksUnderTheFirst()
    {
        var bothOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tmux = new FakeTmux
        {
            OnCommand = args =>
            {
                if (args[0] == "select-pane" && args[2] == "%2") bothOpen.TrySetResult();
            }
        };
        // Each child answers only once both panes are open, so both are still running when the second one splits.
        Handler Child(string answer) => new(Text(answer)) { OnRequestAsync = token => bothOpen.Task.WaitAsync(TimeSpan.FromSeconds(10), token) };
        var parent = new Handler(Batch(
            ("Agent", new { description = "a", prompt = "task-a" }, "spawn-a"),
            ("Agent", new { description = "b", prompt = "task-b" }, "spawn-b")));
        await using (var repl = await CreateAsync([parent, Child("answer a"), Child("answer b")], tmux))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        var splits = tmux.Named("split-window");
        Assert.Equal(2, splits.Length);
        Assert.Equal(["split-window", "-d", "-h", "-t", "%0"], splits[0][..5]);
        Assert.Equal(["split-window", "-d", "-v", "-t", "%1"], splits[1][..5]);
        Assert.Equal(["select-pane", "select-pane"], tmux.Commands.Where(c => c[0] == "select-pane").Select(c => c[0]));
        Assert.Equal(new[] { "%1", "%2" }, tmux.Named("kill-pane").Select(c => c[2]).Order());
        Assert.Equal(new[] { ParentId() + ".1.pane", ParentId() + ".2.pane" }, splits.Select(s => Path.GetFileName(s[^2])).Order());
        Assert.Empty(PaneFiles());
    }

    [Fact]
    public async Task SequentialChildren_TheFinishedPaneIsClosedBeforeTheNextSplitsTheMainPane()
    {
        bool firstFeedAtSecondSplit = true;
        string? firstFeed = null;
        var tmux = new FakeTmux
        {
            OnCommand = args =>
            {
                if (args[0] != "split-window") return;
                if (firstFeed is null) firstFeed = args[^2];
                else firstFeedAtSecondSplit = File.Exists(firstFeed);
            }
        };
        var parent = new Handler(Agent("first", "task one", "spawn-1"), Agent("second", "task two", "spawn-2"));
        await using (var repl = await CreateAsync([parent, new Handler(Text("one")), new Handler(Text("two"))], tmux))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        Assert.Equal(["split-window", "select-pane", "kill-pane", "split-window", "select-pane", "kill-pane"], tmux.Commands.Select(c => c[0]));
        Assert.Equal(SplitCommand("%0", "-h", Feed(1)), tmux.Commands[0]);
        Assert.Equal(["kill-pane", "-t", "%1"], tmux.Commands[2]);
        Assert.Equal(SplitCommand("%0", "-h", Feed(2)), tmux.Commands[3]);
        Assert.False(firstFeedAtSecondSplit);
        Assert.Equal($"Agent {ParentId()}.1: completed (0 tool calls)", Screen(tmux.Snapshots["%1"])[^1]);
        Assert.Equal($"Agent {ParentId()}.2: completed (0 tool calls)", Screen(tmux.Snapshots["%2"])[^1]);
        Assert.Empty(PaneFiles());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CodeNinjaChildPane_ShowsTheHeader_ItsReasoningWhenTheTerminalDoes_TextActivityAndTheFinishLine(bool reasoningVisible)
    {
        // A path longer than the pane is wide: its activity line is cut to 100 columns.
        string file = Path.Combine(Project, new string('d', 120) + ".txt");
        File.WriteAllText(file, "file text");
        var tmux = new FakeTmux();
        var parent = new Handler(Agent("inspect\u0007 repository", "first line\nsecond\tline"));
        var child = new Handler(Call("Read", new { file_path = file }, "child-read", "CHILD TEXT", "CHILD REASONING"), Text("CHILD ANSWER"));
        await using (var repl = await CreateAsync([parent, child], tmux, new OneShotTerminal(_stdout, _stderr) { ReasoningVisible = reasoningVisible }))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        string id = ParentId() + ".1";
        string feed = tmux.Snapshots["%1"];
        var screen = Screen(feed);
        Assert.Equal([$"Agent {id}: started: inspect_ repository (profile 'parent')", "", "first line", "second_line", ""], screen[..5]);
        Assert.Equal($"Agent {id}: completed (1 tool call)", screen[^1]);
        string activity = Assert.Single(screen, line => line.StartsWith("Read ", StringComparison.Ordinal));
        Assert.Equal("Read " + new string('d', 94) + "…", activity);
        Assert.True(feed.IndexOf("CHILD TEXT", StringComparison.Ordinal) < feed.IndexOf(activity, StringComparison.Ordinal));
        Assert.True(feed.IndexOf(activity, StringComparison.Ordinal) < feed.IndexOf("CHILD ANSWER", StringComparison.Ordinal));
        if (reasoningVisible)
        {
            Assert.Contains("\u001b[2mCHILD REASONING\u001b[0m", feed);
            Assert.Matches("\u001b\\[2mthought for \\d+s\u001b\\[0m", feed);
            Assert.True(feed.IndexOf("CHILD REASONING", StringComparison.Ordinal) < feed.IndexOf("CHILD TEXT", StringComparison.Ordinal));
        }
        else
        {
            Assert.DoesNotContain("REASONING", feed);
            Assert.DoesNotContain("thought for", feed);
        }

        // The main terminal still shows none of the child's text.
        Assert.DoesNotContain("CHILD", _stdout.ToString() + _stderr.ToString());
        Assert.Equal(["select-pane", "-t", "%1", "-T", $"Agent {id}: inspect_ repository"], tmux.Named("select-pane")[0]);
    }

    [Fact]
    public async Task CodeNinjaChildPane_ShowsAnEditsDiff()
    {
        var tmux = new FakeTmux();
        string file = Path.Combine(Project, "notes.txt");
        var parent = new Handler(Agent("write notes", "write the notes"));
        var child = new Handler(Call("Write", new { file_path = file, content = "hello pane\n" }, "child-write"), Text("written"));
        await using (var repl = await CreateAsync([parent, child], tmux, mode: AgentMode.Edit))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        var screen = Screen(tmux.Snapshots["%1"]);
        int call = screen.IndexOf("Write notes.txt");
        Assert.True(call > 0, string.Join("\n", screen));
        Assert.Contains("  +hello pane", screen[(call + 1)..]);
        Assert.Equal("hello pane\n", File.ReadAllText(file));
    }

    [Fact]
    public async Task RunnerChildPane_ShowsTheHeader_ACountLineRewrittenInPlace_TheAnswer_AndTheFinishLineInPlaceOfTheCount()
    {
        if (OperatingSystem.IsWindows()) return;
        string runner = Path.Combine(_root, "fake-claude");
        File.WriteAllText(runner, """
            #!/usr/bin/env bash
            echo '{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t1","name":"Read","input":{}}]}}'
            echo '{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t2","name":"Grep","input":{}}]}}'
            echo '{"type":"result","subtype":"success","is_error":false,"result":"claude answer\nsecond line","session_id":"s1"}'
            """);
        File.SetUnixFileMode(runner, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var tmux = new FakeTmux();
        var parent = new Handler(Agent("ask claude", "explain the map", type: "claude"));
        await using (var repl = await CreateAsync([parent], tmux, resolveExecutable: name => name == "claude" ? runner : null))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        string id = ParentId() + ".1";
        string feed = tmux.Snapshots["%1"];
        Assert.Contains($"Agent {id}: 1 tool call\n{Replace}Agent {id}: 2 tool calls\n", feed);
        Assert.Equal(
            [$"Agent {id}: started: ask claude (runner 'claude')", "", "explain the map", "", "claude answer", "second line", $"Agent {id}: completed (2 tool calls)"],
            Screen(feed));
        Assert.EndsWith($"{Replace}Agent {id}: completed (2 tool calls)\n", feed);
        Assert.Equal(["select-pane", "-t", "%1", "-T", $"Agent {id}: ask claude"], tmux.Named("select-pane")[0]);
        Assert.DoesNotContain("claude answer", _stderr.ToString());
    }

    [Fact]
    public async Task CodeNinjaChildPane_ShowsTheRetryOfARepairedResponse()
    {
        var tmux = new FakeTmux();
        var parent = new Handler(Agent());
        // An unknown tool name is repaired: the attempt is discarded and the next one answers.
        var child = new Handler(Call("NoSuchTool", new { x = 1 }, "bad"), Text("CHILD FIXED"));
        await using (var repl = await CreateAsync([parent, child], tmux))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        var screen = Screen(tmux.Snapshots["%1"]);
        string retry = Assert.Single(screen, line => line.StartsWith("↻ retrying: ", StringComparison.Ordinal));
        Assert.True(screen.IndexOf(retry) < screen.IndexOf("CHILD FIXED"), string.Join("\n", screen));
        Assert.Equal($"Agent {ParentId()}.1: completed (0 tool calls)", screen[^1]);
        Assert.DoesNotContain("retrying", _stdout.ToString() + _stderr.ToString());
    }

    [Fact]
    public async Task SelectPaneFails_ThePaneStillOpensAndCloses_AndTheChildLogHasOneTmuxDiagnostic()
    {
        var tmux = new FakeTmux { Answer = args => args[0] == "select-pane" ? TmuxResult.Failure("can't set the title") : null };
        await using (var repl = await CreateAsync([new Handler(Agent()), new Handler(Text("CHILD ANSWER"))], tmux))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        Assert.Equal(["split-window", "select-pane", "kill-pane"], tmux.Commands.Select(c => c[0]));
        Assert.Contains("CHILD ANSWER", Screen(tmux.Snapshots["%1"]));
        var line = Assert.Single(LogLines(ChildLog(1), "tmux"));
        Assert.Equal("select-pane", line.GetProperty("command").GetString());
        Assert.Equal("can't set the title", line.GetProperty("error").GetString());
        Assert.Empty(LogLines(RootLog(), "tmux"));
        Assert.Empty(PaneFiles());
    }

    [Fact]
    public async Task KillPaneFailsAtTheEndOfAOneShotRun_TheRootLogHasOneTmuxDiagnostic_AndNoFeedIsLeft()
    {
        var tmux = new FakeTmux { Answer = args => args[0] == "kill-pane" ? TmuxResult.Failure("can't find pane: " + args[2]) : null };
        await using (var repl = await CreateAsync([new Handler(Agent()), new Handler(Text("child answer"))], tmux))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        Assert.Equal(["split-window", "select-pane", "kill-pane"], tmux.Commands.Select(c => c[0]));
        var line = Assert.Single(LogLines(RootLog(), "tmux"));
        Assert.Equal("kill-pane", line.GetProperty("command").GetString());
        Assert.Equal("can't find pane: %1", line.GetProperty("error").GetString());
        Assert.Empty(LogLines(ChildLog(1), "tmux"));
        Assert.Empty(PaneFiles());
        Assert.Equal("root answer" + Environment.NewLine, _stdout.ToString());
    }

    [Fact]
    public async Task JsonlOneShot_TheStreamIsTheSameWithPanesOnAndOff()
    {
        // The child reaches tools.maxIterations, so its last call is reported as not executed.
        string Run(string folder) => Path.Combine(_root, folder);
        var streams = new List<string>();
        FakeTmux? on = null;
        foreach (var (folder, setting) in new[] { ("off", (bool?)null), ("on", true) })
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var tmux = new FakeTmux();
            on = tmux;
            var jsonLines = new JsonLinesOutput(stdout);
            var settings = Settings(setting) with { Tools = new(MaxIterations: 1), Providers = new(MaxRepairs: 0) };
            var child = new Handler(Call("Glob", new { pattern = "*" }, "first", "CHILD FIRST"), Call("Glob", new { pattern = "*" }, "unanswered", "CHILD LAST"));
            await using (var repl = await CreateAsync([new Handler(Agent()), child], tmux,
                             new OneShotTerminal(stdout, stderr, jsonLines: jsonLines), settings, sessions: Run(folder), jsonLines: jsonLines))
            {
                Assert.Equal(0, await repl.RunOneShotAsync("go"));
            }

            streams.Add(stdout.ToString().Replace(ParentId(Run(folder)), "<id>"));
        }

        Assert.Equal(streams[0], streams[1]);
        Assert.Contains("\"outcome\":\"notExecuted\"", streams[0]);
        Assert.Contains("\"agentId\":\"<id>.1\"", streams[0]);
        Assert.Contains("CHILD FIRST", Screen(on!.Snapshots["%1"]));
        Assert.Empty(PaneFiles(Run("on")));
    }

    [Fact]
    public async Task NotInsideTmux_RunsNoTmuxCommand_AndLogsOneStartupNote()
    {
        var tmux = new FakeTmux();
        await using (var repl = await CreateAsync([new Handler(Agent()), new Handler(Text("child answer"))], tmux, environment: _ => null))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        Assert.Empty(tmux.Commands);
        Assert.Empty(PaneFiles());
        var note = Assert.Single(LogLines(RootLog(), "startup-note"));
        Assert.Contains("not running inside tmux", note.GetProperty("message").GetString());
        Assert.DoesNotContain("tmux", _stderr.ToString());
        Assert.Empty(LogLines(RootLog(), "tmux"));
    }

    [Fact]
    public async Task SplitFails_TheChildRunsWithoutAPane_AndItsLogHasOneTmuxDiagnostic()
    {
        var tmux = new FakeTmux { Answer = args => args[0] == "split-window" ? TmuxResult.Failure("no space for new pane") : null };
        var parent = new Handler(Agent());
        await using (var repl = await CreateAsync([parent, new Handler(Text("child answer"))], tmux))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        Assert.Equal(["split-window"], tmux.Commands.Select(c => c[0]));
        Assert.Empty(PaneFiles());
        var line = Assert.Single(LogLines(ChildLog(1), "tmux"));
        Assert.Equal("split-window", line.GetProperty("command").GetString());
        Assert.Equal("no space for new pane", line.GetProperty("error").GetString());
        Assert.Empty(LogLines(RootLog(), "tmux"));
        Assert.Contains($"Agent {ParentId()}.1: completed (0 tool calls)", _stderr.ToString());
        Assert.Equal("root answer" + Environment.NewLine, _stdout.ToString());
    }

    [Fact]
    public async Task PaneAlreadyGone_AfterTheInputLine_TheFeedIsStillDeleted_AndTheReplCarriesOn()
    {
        var tmux = new FakeTmux { Answer = args => args[0] == "kill-pane" ? TmuxResult.Failure("can't find pane: " + args[2]) : null };
        var parent = new Handler(Agent(), Text("first answer"), Text("second answer"));
        bool feedAfterRun = true;
        var terminal = new ConsoleTerminal(new StringReader("delegate it\nand now?\n/exit\n"), _stdout, _stderr, width: 200);
        await using (var repl = await CreateAsync([parent, new Handler(Text("child answer"))], tmux, terminal))
        {
            Assert.Equal(0, await repl.RunAsync());
            feedAfterRun = File.Exists(Feed(1));
        }

        // The child's kill-pane ran when the next line was submitted; the REPL disposed with only the chat pane (%1) left to close.
        Assert.False(feedAfterRun);
        Assert.Equal(["split-window", "select-pane", "split-window", "select-pane", "kill-pane", "kill-pane"], tmux.Commands.Select(c => c[0]));
        Assert.Equal(["%2", "%1"], tmux.Named("kill-pane").Select(c => c[2]));
        var lines = LogLines(RootLog(), "tmux");
        Assert.Equal(["kill-pane", "kill-pane"], lines.Select(l => l.GetProperty("command").GetString()));
        Assert.Equal(["can't find pane: %2", "can't find pane: %1"], lines.Select(l => l.GetProperty("error").GetString()));
        Assert.Contains("second answer", _stdout.ToString());
        Assert.Empty(PaneFiles());
    }

    [Fact]
    public async Task FinishedPane_StaysOpenAtThePrompt_AndClosesWhenTheNextLineIsSubmitted_BeforeItRuns()
    {
        var tmux = new FakeTmux();
        // The kill-pane commands run so far, at each of the parent's requests.
        var killsAtRequest = new List<int>();
        var parent = new Handler(Agent(), Text("first answer"), Text("second answer"))
        {
            OnRequestAsync = _ =>
            {
                killsAtRequest.Add(tmux.Named("kill-pane").Length);
                return Task.CompletedTask;
            }
        };
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([parent, new Handler(Text("child answer"))], tmux, terminal))
        {
            var running = repl.RunAsync();

            // The parent has answered and the prompt waits: the finished child's pane (%2, under the chat pane %1) is still open.
            await input.Reading(2).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("first answer", _stdout.ToString());
            Assert.Equal(["split-window", "select-pane", "split-window", "select-pane"], tmux.Commands.Select(c => c[0]));
            Assert.True(File.Exists(Feed(1)));

            // The next line closes it before that line's turn sends its request; the chat pane stays.
            input.Give("and now?");
            await input.Reading(3).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(["split-window", "select-pane", "split-window", "select-pane", "kill-pane"], tmux.Commands.Select(c => c[0]));
            Assert.Equal("%2", tmux.Named("kill-pane")[0][2]);
            Assert.False(File.Exists(Feed(1)));
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        Assert.Equal([0, 0, 1], killsAtRequest);
        Assert.Contains("second answer", _stdout.ToString());
        // Disposal kills the chat pane last.
        Assert.Equal(6, tmux.Commands.Count);
        Assert.Equal(["%2", "%1"], tmux.Named("kill-pane").Select(c => c[2]));
        Assert.Equal($"Agent {ParentId()}.1: completed (0 tool calls)", Screen(tmux.Snapshots["%2"])[^1]);
        Assert.Empty(PaneFiles());
    }

    [Fact]
    public async Task CanceledChild_TheFeedEndsWithTheCanceledLine_AndThePaneStaysOpenAtThePrompt()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var child = new Handler(Text("MUST NOT SHOW"))
        {
            OnRequestAsync = async token =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
        };
        var tmux = new FakeTmux();
        var parent = new Handler(Agent(), Text("after cancel"));
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([parent, child], tmux, terminal))
        {
            var running = repl.RunAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            terminal.HandleCancelKey();

            // Back at the prompt, the canceled child's pane is still open; the end of the input closes it.
            await input.Reading(2).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(["split-window", "select-pane", "split-window", "select-pane"], tmux.Commands.Select(c => c[0]));
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        Assert.Equal(["split-window", "select-pane", "split-window", "select-pane", "kill-pane", "kill-pane"], tmux.Commands.Select(c => c[0]));

        var screen = Screen(tmux.Snapshots["%2"]);
        Assert.Equal($"Agent {ParentId()}.1: canceled (0 tool calls)", screen[^1]);
        Assert.Equal("Turn canceled.", screen[^2]);
        Assert.DoesNotContain("MUST NOT SHOW", string.Join("\n", screen));
        Assert.Empty(PaneFiles());
    }

    [Fact]
    public async Task ChatPane_OpensFirst_ChildPanesStackUnderIt_TheSweepSparesIt_ClearReplacesIt_AndDisposeKillsIt()
    {
        var tmux = new FakeTmux();
        var parent = new Handler(Agent(), Text("first answer"));
        var terminal = new ConsoleTerminal(new StringReader("delegate it\n/clear\nhi\n"), _stdout, _stderr, width: 200);
        string? firstId = null;
        await using (var repl = await CreateAsync([parent, new Handler(Text("child answer")), new Handler(Text("after clear"))], tmux,
                         terminal, settings: Settings()))
        {
            Assert.Equal(0, await repl.RunAsync());
            firstId = SessionFiles.All(Sessions).Select(SessionFiles.IdOf).Order(StringComparer.Ordinal).First();
        }

        string secondId = SessionFiles.All(Sessions).Select(SessionFiles.IdOf).Single(id => id != firstId);
        string pid = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string[] viewer = [.. TmuxPanes.ViewerCommand(Environment.ProcessPath!, Environment.GetCommandLineArgs()[0])];
        string[] ChatSplit(string id) =>
        [
            "split-window", "-d", "-h", "-t", "%0", "-P", "-F", "#{pane_id} #{pane_width}", "--", .. viewer,
            "tmux-chat", Path.Combine(Sessions, id + ".chat.pane"), Path.Combine(Sessions, id + ".chat.inbox"), pid
        ];

        // The chat pane (%1) opens before the first prompt, beside the main pane; the child's (%2) stacks under it.
        Assert.Equal(["split-window", "select-pane", "split-window", "select-pane", "kill-pane", "kill-pane", "split-window", "select-pane", "kill-pane"],
            tmux.Commands.Select(c => c[0]));
        var splits = tmux.Named("split-window");
        Assert.Equal(ChatSplit(firstId!), splits[0]);
        Assert.Equal(SplitCommand("%1", "-v", Path.Combine(Sessions, firstId + ".1.pane")), splits[1]);
        Assert.Equal(["select-pane", "-t", "%1", "-T", "Chat"], tmux.Named("select-pane")[0]);

        // The next line's sweep closes only the child's pane; /clear replaces the chat pane (%3), which disposal kills.
        Assert.Equal(["%2", "%1", "%3"], tmux.Named("kill-pane").Select(c => c[2]));
        Assert.Equal(ChatSplit(secondId), splits[2]);
        Assert.Equal(["select-pane", "-t", "%3", "-T", "Chat"], tmux.Named("select-pane")[2]);
        Assert.Contains("* agent-1 joined: inspect repository", tmux.Snapshots["%1"]);
        Assert.Empty(PaneFiles());
        Assert.Empty(Directory.GetFiles(Sessions, "*.inbox"));
    }

    /// <summary>Records a session with a one-shot run, panes off, and returns its id.</summary>
    private async Task<string> RecordSessionAsync()
    {
        await using (var first = await CreateAsync([new Handler(Text("hi"))], null, settings: Settings(false)))
        {
            Assert.Equal(0, await first.RunOneShotAsync("hello"));
        }

        return ParentId();
    }

    private static async Task Until(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(20, deadline.Token);
    }

    [Fact]
    public async Task ChatPane_OfAResumedSession_OpensOverTheStaleFilesAKilledRunLeft()
    {
        string id = await RecordSessionAsync();
        string feed = Path.Combine(Sessions, id + ".chat.pane");
        string inbox = Path.Combine(Sessions, id + ".chat.inbox");
        File.WriteAllText(feed, "STALE FEED\n");
        File.WriteAllText(inbox, "STALE INBOX\n");
        var tmux = new FakeTmux();
        // The prompt read ends only after the inbox has been read a few times.
        var terminal = new ConsoleTerminal(new SlowEndOfInput(TimeSpan.FromMilliseconds(700)), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([new Handler(), new Handler()], tmux, terminal))
        {
            Assert.True(await repl.ResumeAsync(id, null));
            Assert.Equal(0, await repl.RunAsync());
        }

        var split = Assert.Single(tmux.Named("split-window"));
        Assert.Equal([feed, inbox], split[^3..^1]);
        Assert.Equal("", tmux.Snapshots["%1"]);
        Assert.False(File.Exists(SessionChat.PathFor(SessionChat.FolderFor(Project), id)));
        Assert.False(File.Exists(feed));
        Assert.False(File.Exists(inbox));
    }

    [Fact]
    public async Task Resume_ReplacesTheChatPane_AndAnInboxLinePostsToTheResumedChat()
    {
        string id = await RecordSessionAsync();
        string inbox = Path.Combine(Sessions, id + ".chat.inbox");
        string chat = SessionChat.PathFor(SessionChat.FolderFor(Project), id);
        var tmux = new FakeTmux();
        using var input = new GatedInput("/resume " + id);
        var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([new Handler(), new Handler()], tmux, terminal))
        {
            var running = Task.Run(() => repl.RunAsync());
            await input.Reading(2).WaitAsync(TimeSpan.FromSeconds(10));
            var splits = tmux.Named("split-window");
            Assert.Equal(2, splits.Length);
            Assert.Equal([Path.Combine(Sessions, id + ".chat.pane"), inbox], splits[1][^3..^1]);

            File.AppendAllText(inbox, "hello resumed\n");
            await Until(() => File.Exists(chat) && LockedFile.Read(chat).Contains("hello resumed", StringComparison.Ordinal));
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        // The startup session's pane (%1) closes at the switch; the resumed session's (%2) at the end.
        Assert.Equal(["split-window", "select-pane", "kill-pane", "split-window", "select-pane", "kill-pane"], tmux.Commands.Select(c => c[0]));
        Assert.Equal(["%1", "%2"], tmux.Named("kill-pane").Select(c => c[2]));
        Assert.Equal(["select-pane", "-t", "%2", "-T", "Chat"], tmux.Named("select-pane")[1]);
        Assert.Contains("\"sender\":\"operator\"", LockedFile.Read(chat));
    }

    [Fact]
    public async Task ChatPaneSplitFailure_LeavesNoChatFiles_LogsOneTmuxRecord_AndTheSessionRuns()
    {
        var tmux = new FakeTmux { Answer = args => args.Contains("tmux-chat") ? TmuxResult.Failure("no space for new pane") : null };
        var terminal = new ConsoleTerminal(new StringReader("hi\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([new Handler(Text("hello back"))], tmux, terminal))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(["split-window"], tmux.Commands.Select(c => c[0]));
        Assert.Empty(Directory.GetFiles(Sessions, "*.chat.*"));
        var line = Assert.Single(LogLines(RootLog(), "tmux"));
        Assert.Equal("split-window", line.GetProperty("command").GetString());
        Assert.Equal("no space for new pane", line.GetProperty("error").GetString());
        Assert.Contains("hello back", _stdout.ToString());
    }

    /// <summary>Input that ends after a pause, so the REPL waits at its first prompt for that long.</summary>
    private sealed class SlowEndOfInput(TimeSpan pause) : TextReader
    {
        public override string? ReadLine()
        {
            Thread.Sleep(pause);
            return null;
        }
    }

    [Fact]
    public async Task ConfigTmuxEnabled_AppliesFromTheNextStart_AndTheRunningSessionOpensNoPanes()
    {
        var tmux = new FakeTmux();
        var terminal = new ConsoleTerminal(new StringReader("/config tmux.enabled true\ndelegate it\n/exit\n"), _stdout, _stderr, width: 200);
        await using (var repl = await CreateAsync([new Handler(Agent(), Text("root answer")), new Handler(Text("child answer"))], tmux, terminal, Settings(null)))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        string userPath = Path.Combine(Xdg, "codeninja", "settings.json");
        Assert.Contains(_stdout.ToString().Replace("\r\n", "\n").Split('\n').Select(Prompts.StripAll),
            line => line == $"Set tmux.enabled = true in {userPath}. Applies from the next start.");
        Assert.True(SettingsLoader.LoadAndValidateSettingsFile(userPath).Tmux!.Enabled);
        Assert.Contains($"Agent {ParentId()}.1: completed (0 tool calls)", _stderr.ToString());
        Assert.Empty(tmux.Commands);
        Assert.Empty(PaneFiles());
    }

    /// <summary>
    /// Input that gives its first line at once and each later one only once <see cref="Give"/> supplies it (null for the
    /// end of input). <see cref="Reading"/> of n completes when read n (counting from 1) begins, which is once the line
    /// before it has been handled.
    /// </summary>
    private sealed class GatedInput(string first) : TextReader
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
            if (read == 1) return first;
            if (!_given.Wait(TimeSpan.FromSeconds(10))) return null;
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
