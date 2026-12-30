using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Utilities;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// Sub-agents in tmux panes (<c>tmux.enabled</c>) through real <c>Agent</c> calls on <see cref="TestRepl"/>, with a fake
/// tmux that records each command's argument list, answers <c>split-window</c> with <c>%N 100</c> and <c>list-panes</c>
/// with every pane it opened as 100 by 60 cells, and snapshots the pane's feed file on <c>kill-pane</c>: the layout (the
/// first pane a full-height column, the next one under it, a finished pane closed before the next opens; the layout
/// itself is in <see cref="TmuxLayoutTests"/>), the feed's content for a CodeNinja and a runner child, the lifetime (open at the prompt, closed when the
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

    private static Settings Settings(bool? tmux = true, bool? statusPane = null) => new(
        DefaultProfile: "parent", Profiles: [
            new("parent", Model: "parent-model", Endpoint: "https://example.com/v1", ApiKey: "key", PromptVariant: "glm")
        ],
        // Hermetic: the default router is Jev; an empty key keeps it offline even when TYPESAFE_API_KEY is set.
        Jev: new JevSettings(ApiKey: ""),
        Tmux: tmux is null && statusPane is null ? null : new TmuxSettings(tmux, statusPane));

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
        return await TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("parent"),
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
                ResolveExecutable = name => name == "tmux" ? Path.Combine(_root, "tmux") : resolveExecutable?.Invoke(name),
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
    /// <c>list-panes</c> lists each of them as 100 by 60 cells (so the next pane stacks under the first), <c>kill-pane</c>
    /// snapshots the pane's feed file first, and <see cref="Answer"/> can replace any answer.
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
                if (args[0] == "list-panes")
                    return Task.FromResult(TmuxResult.Success(string.Concat(_feeds.Keys.Select(id => id + " 100 60\n"))));
                if (args[0] != "split-window")
                    return Task.FromResult(TmuxResult.Success());
                string id = "%" + ++_opened;
                // The feed follows the viewer's name: tmux-pane <feed> <pid>, tmux-chat <feed> <inbox> <pid>, or
                // tmux-status <file> <pid>. An interactive claude child's pane runs claude itself and has none.
                int viewer = Array.FindIndex(args, a => a is "tmux-pane" or "tmux-chat" or "tmux-status");
                if (viewer >= 0)
                    _feeds[id] = args[viewer + 1];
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

    private static string Text(string content) => FakeChatSse.Text(content);
    private static string Call(string name, object arguments, string id = "call", string? content = null, string? reasoning = null) =>
        FakeChatSse.ToolCall(name, arguments, id, content: content, reasoning: reasoning);
    private static string Agent(string description = "inspect repository", string prompt = "independent task", string id = "spawn", string? type = null) =>
        Call("Agent", type is null ? new { description, prompt } : new { description, prompt, subagent_type = type }, id);
    private static string Batch(params (string Name, object Arguments, string Id)[] calls) =>
        FakeChatSse.ToolCalls(calls);

    private string ParentId(string? sessions = null) => SessionFiles.IdOf(SessionFiles.Single(sessions ?? Sessions));
    private string Feed(int child) => Path.Combine(Sessions, ParentId() + "." + child + ".pane");
    private string[] PaneFiles(string? sessions = null) =>
        Directory.Exists(sessions ?? Sessions) ? Directory.GetFiles(sessions ?? Sessions, "*.pane") : [];

    private static JsonElement[] LogLines(string path, string kind) => !File.Exists(path)
        ? []
        : SessionFiles.Lines(path)
            .Where(line => line.GetProperty("kind").GetString() == kind).ToArray();

    private string RootLog() => Path.Combine(Sessions, ParentId() + ".log.jsonl");
    private string ChildLog(int child) => Path.Combine(Sessions, ParentId() + "." + child + ".log.jsonl");

    /// <summary>The first sub-agent split: a full-height column beside the main pane <c>%0</c>.</summary>
    private static readonly string[] Column = ["-h", "-f"];

    private static string[] SplitCommand(string target, string[] flags, string feed) =>
    [
        "split-window", "-d", .. flags, "-t", target, "-P", "-F", "#{pane_id} #{pane_width}", "--",
        .. TmuxPanes.ViewerCommand(Environment.ProcessPath!, Environment.GetCommandLineArgs()[0]),
        "tmux-pane", feed, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)
    ];

    private sealed class QueuingTerminal(TextWriter output, TextWriter error)
        : ConsoleTerminal(new StringReader("delegate\n"), output, error, width: 40, rewritableError: true), ITerminal
    {
        private bool _submitted;

        IAsyncDisposable ITerminal.BeginMidTurnInput(Action<MidTurnInput> onInput, Func<MidTurnInput?> withdraw)
        {
            if (!_submitted)
            {
                _submitted = true;
                onInput(new(MidTurnInputKind.FollowUp, "next task"));
                onInput(new(MidTurnInputKind.Steer, "private steer"));
            }
            return base.BeginMidTurnInput(onInput, withdraw);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QueuedDeliveryStaysOnMainTerminal_EvenIfChildPaneFails(bool splitFails)
    {
        var tmux = new FakeTmux { Answer = args => splitFails && args.Contains("tmux-pane") ? TmuxResult.Failure("no space") : null };
        using var terminal = new QueuingTerminal(_stdout, _stderr);
        var parent = new Handler(Agent(), Text("first answer"), Text("second answer"));
        await using var repl = await CreateAsync([parent, new Handler(Text("child answer"))], tmux, terminal);
        Assert.Equal(0, await repl.RunAsync());

        Assert.Contains(tmux.Named("split-window"), args => args.Contains("tmux-pane"));
        var notices = Screen(_stderr.ToString()).Where(line => line.Contains(" delivered:", StringComparison.Ordinal));
        Assert.Equal(["[#2] steer delivered: private steer", "[#1] follow-up delivered: next task"], notices);
        Assert.DoesNotContain(tmux.Snapshots.Values, feed => feed.Contains("private steer") || feed.Contains("next task"));
    }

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
        Assert.Contains("Agent 1: started: inspect repository (profile 'parent')", outputs[0].Stderr);
        Assert.Contains("Agent 1: completed (1 tool call)", outputs[0].Stderr);
        Assert.DoesNotContain("Agent 1: 1 tool call", outputs[0].Stderr);
        Assert.DoesNotContain("CHILD", outputs[0].Stdout + outputs[0].Stderr);
        Assert.Equal("root answer" + Environment.NewLine, outputs[0].Stdout);
    }

    [Fact]
    public async Task RewritableStderr_GetsOnlyTheChildsStartAndFinishLines_NoCountLine()
    {
        // A stderr that can rewrite its last line is where the running count used to be drawn; it is not any more.
        File.WriteAllText(Path.Combine(Project, "read.txt"), "file text");
        var read = Call("Read", new { file_path = Path.Combine(Project, "read.txt") }, "child-read", "CHILD TEXT");
        await using (var repl = await CreateAsync(
                         [new Handler(Agent()), new Handler(read, Call("Glob", new { pattern = "*.txt" }, "child-glob"), Text("CHILD ANSWER"))],
                         null, new OneShotTerminal(_stdout, _stderr, rewritableError: true)))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        var agentLines = _stderr.ToString().Split('\n').Where(l => l.Contains("Agent 1:", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, agentLines.Count);
        Assert.Contains("Agent 1: started: inspect repository (profile 'parent')", agentLines[0]);
        Assert.Contains("Agent 1: completed (2 tool calls)", agentLines[1]);
        Assert.DoesNotContain("tool call\n", _stderr.ToString().Replace("\r\n", "\n").Replace("tool calls)", "").Replace("tool call)", ""));
    }

    [Fact]
    public async Task FirstPane_IsAFullHeightColumnBesideTheMainPane_TitledByTheChildsNumber_AndDisposeClosesIt()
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
        Assert.Equal(SplitCommand("%0", Column, Path.Combine(Sessions, childId + ".pane")), tmux.Commands[0]);
        Assert.Equal(["select-pane", "-t", "%1", "-T", "Agent 1: inspect repository"], tmux.Commands[1]);
        Assert.Equal(["kill-pane", "-t", "%1"], tmux.Commands[2]);
        Assert.Equal(3, tmux.Commands.Count);
        Assert.Empty(PaneFiles());
        Assert.Empty(LogLines(RootLog(), "tmux"));
        Assert.Empty(LogLines(ChildLog(1), "tmux"));
    }

    [Fact]
    public async Task ParallelChildren_TheSecondPaneSplitsTheLargestListed_StackedWhenItIsNotTwiceAsWideAsHigh()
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
        Assert.Equal(["split-window", "-d", "-h", "-f", "-t", "%0"], splits[0][..6]);
        Assert.Equal(["split-window", "-d", "-v", "-t", "%1"], splits[1][..5]);
        Assert.Equal(["split-window", "select-pane", "list-panes", "split-window"], tmux.Commands.Take(4).Select(c => c[0]));
        Assert.Equal(["list-panes", "-t", "%0", "-F", "#{pane_id} #{pane_width} #{pane_height}"], tmux.Named("list-panes").Single());
        Assert.Equal(["select-pane", "select-pane"], tmux.Commands.Where(c => c[0] == "select-pane").Select(c => c[0]));
        Assert.Equal(new[] { "%1", "%2" }, tmux.Named("kill-pane").Select(c => c[2]).Order());
        Assert.Equal(new[] { ParentId() + ".1.pane", ParentId() + ".2.pane" }, splits.Select(s => Path.GetFileName(s[^2])).Order());
        Assert.Empty(PaneFiles());
    }

    [Fact]
    public async Task SequentialChildren_TheFinishedPaneIsClosedBeforeTheNextOpensTheColumnAgain()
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
        Assert.Equal(SplitCommand("%0", Column, Feed(1)), tmux.Commands[0]);
        Assert.Equal(["kill-pane", "-t", "%1"], tmux.Commands[2]);
        Assert.Equal(SplitCommand("%0", Column, Feed(2)), tmux.Commands[3]);
        Assert.False(firstFeedAtSecondSplit);
        Assert.Equal("Agent 1: completed (0 tool calls)", Screen(tmux.Snapshots["%1"])[^1]);
        Assert.Equal("Agent 2: completed (0 tool calls)", Screen(tmux.Snapshots["%2"])[^1]);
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

        string feed = tmux.Snapshots["%1"];
        var screen = Screen(feed);
        Assert.Equal(["Agent 1: started: inspect_ repository (profile 'parent')", "", "first line", "second_line", ""], screen[..5]);
        Assert.Equal("Agent 1: completed (1 tool call)", screen[^1]);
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
        Assert.Equal(["select-pane", "-t", "%1", "-T", "Agent 1: inspect_ repository"], tmux.Named("select-pane")[0]);
    }

    [Tools.PwshFact]
    public async Task CodeNinjaChildPane_ShowsTheWholePowerShellCommandOnlyInTheChildPane()
    {
        var tmux = new FakeTmux();
        var settings = Settings() with { Tools = new ToolSettings(Shell: Shells.PowerShell) };
        var first = $"Write-Output '{new string('x', 120)}'";
        var child = new Handler(Call("PowerShell", new { command = first + "\r\nWrite-Output 'second line'" }), Text("done"));
        await using (var repl = await CreateAsync([new Handler(Agent()), child], tmux, settings: settings, mode: AgentMode.Edit))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        Assert.Contains($"PowerShell {first}\n  Write-Output 'second line'\n", tmux.Snapshots["%1"]);
        Assert.DoesNotContain("Write-Output", _stdout.ToString() + _stderr.ToString());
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
        string runner = TestScripts.WriteExecutable(Path.Combine(_root, "fake-claude"), """
            #!/usr/bin/env bash
            echo '{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t1","name":"Read","input":{}}]}}'
            echo '{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t2","name":"Grep","input":{}}]}}'
            echo '{"type":"result","subtype":"success","is_error":false,"result":"claude answer\nsecond line","session_id":"s1"}'
            """);
        var tmux = new FakeTmux();
        // The child runs in claude through the shipped harness profile of that name.
        var settings = Settings() with { Profiles = [.. Settings().Profiles!, TestProfiles.Shipped("claude")] };
        var parent = new Handler(Call("Agent", new { description = "ask claude", prompt = "explain the map", model = "claude" }, "spawn"));
        await using (var repl = await CreateAsync([parent], tmux, settings: settings, resolveExecutable: name => name == "claude" ? runner : null))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        string feed = tmux.Snapshots["%1"];
        // The first status uses WriteLine; the terminal's replacement sequence always ends in LF.
        Assert.Contains($"Agent 1: 1 tool call{Environment.NewLine}{Replace}Agent 1: 2 tool calls\n", feed);
        Assert.Equal(
            ["Agent 1: started: ask claude (profile 'claude')", "", "explain the map", "", "claude answer", "second line", "Agent 1: completed (2 tool calls)"],
            Screen(feed));
        Assert.EndsWith($"{Replace}Agent 1: completed (2 tool calls)\n", feed);
        Assert.Equal(["select-pane", "-t", "%1", "-T", "Agent 1: ask claude"], tmux.Named("select-pane")[0]);
        Assert.DoesNotContain("claude answer", _stderr.ToString());

        // The pane keeps its count line; stderr gets only the start and finish lines.
        Assert.DoesNotContain("tool call\n", _stderr.ToString().Replace("\r\n", "\n").Replace("tool calls)", "").Replace("tool call)", ""));
        Assert.Contains("Agent 1: completed (2 tool calls)", _stderr.ToString());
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
        Assert.Equal("Agent 1: completed (0 tool calls)", screen[^1]);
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
            var settings = Settings(setting) with { Tools = new(MaxIterations: 1, MaxRepairs: 0) };
            // Both runs share the project; don't include the previous run's chat log in the second tool result.
            var child = new Handler(Call("Glob", new { pattern = "*.md" }, "first", "CHILD FIRST"), Call("Glob", new { pattern = "*.md" }, "unanswered", "CHILD LAST"));
            await using (var repl = await CreateAsync([new Handler(Agent()), child], tmux,
                             new OneShotTerminal(stdout, stderr, jsonLines: jsonLines), settings, sessions: Run(folder), jsonLines: jsonLines))
            {
                Assert.Equal(0, await repl.RunOneShotAsync("go"));
            }

            Assert.Contains("Agent 1: warning: Tool round limit reached (tools.maxIterations = 1)", stderr.ToString());
            // Session and request IDs vary per run. Match the requests to their ledger entries in order.
            string session = SessionFiles.Single(Run(folder));
            string stream = stdout.ToString().Replace(SessionFiles.IdOf(session), "<id>");
            int number = 0;
            foreach (var call in SessionFiles.Lines(Path.ChangeExtension(session, ".usage")))
            {
                string request = call.GetProperty("requestId").GetGuid().ToString();
                Assert.Contains(request, stream);
                stream = stream.Replace(request, $"<request-{++number}>");
            }
            streams.Add(stream);
        }

        Assert.Equal(streams[0], streams[1]);
        Assert.DoesNotContain("tools.maxIterations", streams[0]);
        Assert.Contains("\"outcome\":\"notExecuted\"", streams[0]);
        Assert.Contains("\"agentId\":\"<id>.1\"", streams[0]);
        var pane = Screen(on!.Snapshots["%1"]);
        Assert.Contains("CHILD FIRST", pane);
        Assert.Single(pane, line => line.Contains("warning: Tool round limit reached (tools.maxIterations = 1)"));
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
        Assert.Contains("Agent 1: completed (0 tool calls)", _stderr.ToString());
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
        Assert.Equal("Agent 1: completed (0 tool calls)", Screen(tmux.Snapshots["%2"])[^1]);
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
        Assert.Equal("Agent 1: canceled (0 tool calls)", screen[^1]);
        Assert.Equal("Turn canceled.", screen[^2]);
        Assert.DoesNotContain("MUST NOT SHOW", string.Join("\n", screen));
        Assert.Empty(PaneFiles());
    }

    [Fact]
    public async Task ChatPane_OpensFirstUnderTheMainPane_TheChildsColumnSpansBoth_TheSweepSparesIt_ClearReplacesIt_AndDisposeKillsIt()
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
            "split-window", "-d", "-v", "-t", "%0", "-P", "-F", "#{pane_id} #{pane_width}", "--", .. viewer,
            "tmux-chat", Path.Combine(Sessions, id + ".chat.pane"), Path.Combine(Sessions, id + ".chat.inbox"), pid
        ];

        // The chat pane (%1) opens before the first prompt, under the main pane; the child's (%2) is a full-height column
        // beside them both.
        Assert.Equal(["split-window", "select-pane", "split-window", "select-pane", "kill-pane", "kill-pane", "split-window", "select-pane", "kill-pane"],
            tmux.Commands.Select(c => c[0]));
        var splits = tmux.Named("split-window");
        Assert.Equal(ChatSplit(firstId!), splits[0]);
        Assert.Equal(SplitCommand("%0", Column, Path.Combine(Sessions, firstId + ".1.pane")), splits[1]);
        Assert.Equal(["select-pane", "-t", "%1", "-T", "Chat"], tmux.Named("select-pane")[0]);

        // The next line's sweep closes only the child's pane; /clear replaces the chat pane (%3), which disposal kills.
        Assert.Equal(["%2", "%1", "%3"], tmux.Named("kill-pane").Select(c => c[2]));
        Assert.Equal(ChatSplit(secondId), splits[2]);
        Assert.Equal(["select-pane", "-t", "%3", "-T", "Chat"], tmux.Named("select-pane")[2]);
        Assert.Contains("* agent-1 joined: inspect repository", tmux.Snapshots["%1"]);
        Assert.Empty(PaneFiles());
        Assert.Empty(Directory.GetFiles(Sessions, "*.inbox"));
    }

    [Fact]
    public async Task ChatPane_ShowsAChildsQuestion_WhenAsked_AndItsLabelledResolution_WhenSettled()
    {
        var tmux = new FakeTmux();
        // The root's requests run one at a time: the spawn, the fork that answers the child's question, the final answer.
        var parent = new Handler(Agent(), Text("ANSWER: use port\n8080"), Text("root answer"));
        var child = new Handler(Call("RequestInput", new { question = "Which port?" }, "ask"), Text("child answer"));
        var terminal = new ConsoleTerminal(new StringReader("delegate it\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([parent, child], tmux, terminal))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        var feed = tmux.Snapshots["%1"].Split('\n');
        int asks = Array.FindIndex(feed, l => System.Text.RegularExpressions.Regex.IsMatch(l, @"^#1 \d\d:\d\d:\d\d agent-1 asks: Which port\?$"));
        Assert.True(asks >= 0, string.Join("\n", feed));
        Assert.Matches(@"^#1 \d\d:\d\d:\d\d main's side answer: use port$", feed[asks + 1]);
        Assert.Equal("  8080", feed[asks + 2]);
        Assert.Single(feed, l => l.Contains("asks: Which port?", StringComparison.Ordinal));
        Assert.Single(feed, l => l.Contains("main's side answer", StringComparison.Ordinal));
    }

    [Fact]
    public void FeedLines_OfAResolvedRecord_AreItsAskLineAndItsResolutionLine_AtTheirOwnTimes()
    {
        var asked = new DateTime(2026, 11, 16, 9, 0, 1, DateTimeKind.Utc);
        var record = new SessionChatMessage("s", 4, "agent-2", asked, "Retry?\nor stop?", [])
        {
            IsQuestion = true, Resolution = new ChatResolution("none", null, asked.AddSeconds(61))
        };

        string Local(DateTime time) => time.ToLocalTime().ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal([$"#4 {Local(asked)} agent-2 asks: Retry?", "  or stop?", $"#4 {Local(asked.AddSeconds(61))} no answer"], Repl.FeedLines(record));
        Assert.Equal([$"#4 {Local(asked)} agent-2 asks: Retry?", "  or stop?"], Repl.FeedLines(record with { Resolution = null }));
        Assert.Equal([$"#4 {Local(asked.AddSeconds(61))} the user's decision: stop"],
            Repl.ResolutionFeedLines(record with { Resolution = new ChatResolution("operator", "stop", asked.AddSeconds(61)) }));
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
        Assert.Contains("Agent 1: completed (0 tool calls)", _stderr.ToString());
        Assert.Empty(tmux.Commands);
        Assert.Empty(PaneFiles());
    }

    // --- The status pane (tmux.statusPane) ---

    private const string ParentStatus = @"  ·  Effort provider default  ·  Profile parent \(parent-model\)";

    private static string Pid => Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
    private string StatusFile(string? sessions = null) => Path.Combine(sessions ?? Sessions, "status-" + Pid + ".pane");

    private static string[] StatusSplit(string file) =>
    [
        "split-window", "-d", "-v", "-f", "-l", "2", "-t", "%0", "-P", "-F", "#{pane_id} #{pane_width}", "--",
        .. TmuxPanes.ViewerCommand(Environment.ProcessPath!, Environment.GetCommandLineArgs()[0]),
        "tmux-status", file, Pid
    ];

    /// <summary>The status file as the viewer would read it now; null when there is none.</summary>
    private string? Status() => File.Exists(StatusFile()) ? ReadShared(StatusFile()) : null;

    /// <summary>A round that answers <paramref name="text"/> and reports <paramref name="promptTokens"/> prompt tokens.</summary>
    private static string TextWithUsage(string text, long promptTokens) => WithUsage(Text(text), promptTokens);

    /// <summary><paramref name="round"/>, followed by a usage chunk that reports <paramref name="promptTokens"/> prompt tokens.</summary>
    private static string WithUsage(string round, long promptTokens) =>
        round + "\n\ndata: " + JsonSerializer.Serialize(new { choices = Array.Empty<object>(), usage = new { prompt_tokens = promptTokens, completion_tokens = 3, total_tokens = promptTokens + 3 } }, TestJson.Options);

    private static Settings WithWindow(Settings settings, int window) =>
        settings with { Profiles = [ (settings.ProfileNamed("parent") with { ContextWindow = window }) with { Name = "parent" } ] };

    [Fact]
    public async Task StatusPaneOnly_OpensAFullWidthStrip_NoChatPane_AChildGetsNoPane_AndDisposeKillsItAndDeletesItsFile()
    {
        var tmux = new FakeTmux();
        var terminal = new ConsoleTerminal(new StringReader("delegate it\n/exit\n"), _stdout, _stderr, width: 200);
        await using (var repl = await CreateAsync([new Handler(Agent(), Text("first answer")), new Handler(Text("child answer"))], tmux, terminal,
                         Settings(tmux: null, statusPane: true)))
        {
            Assert.Equal(0, await repl.RunAsync());
            Assert.True(File.Exists(StatusFile()));
        }

        Assert.Equal(StatusSplit(StatusFile()), tmux.Commands[0]);
        Assert.Equal(["select-pane", "-t", "%1", "-T", "Status"], tmux.Commands[1]);
        Assert.Equal(["kill-pane", "-t", "%1"], tmux.Commands[2]);
        Assert.Equal(3, tmux.Commands.Count);
        Assert.Contains("Agent 1: completed (0 tool calls)", _stderr.ToString());

        // The last frame: /exit was being handled, after one turn and its child.
        var lines = tmux.Snapshots["%1"].Split('\n');
        Assert.Equal(3, lines.Length);
        Assert.Matches(@"^Session \d\d:\d\d:\d\d  ·  Mode ask  ·  Working" + ParentStatus + "$", lines[0]);
        Assert.Matches(@"^Context ~[\d,]+ tokens  ·  Turns 1  ·  Agents 0$", lines[1]);
        Assert.Equal("", lines[2]);
        Assert.False(File.Exists(StatusFile()));
        Assert.False(File.Exists(StatusFile() + ".tmp"));
        Assert.Empty(PaneFiles());
        Assert.Empty(LogLines(RootLog(), "tmux"));
        Assert.Empty(LogLines(RootLog(), "startup-note"));
    }

    [Fact]
    public async Task BothOn_TheStatusPaneOpensBeforeTheChatPane_AChildsColumnSplitsTheMainPane_AndClearReplacesOnlyTheChatPane()
    {
        var tmux = new FakeTmux();
        var parent = new Handler(Agent(), Text("first answer"));
        var terminal = new ConsoleTerminal(new StringReader("delegate it\n/clear\nhi\n"), _stdout, _stderr, width: 200);
        await using (var repl = await CreateAsync([parent, new Handler(Text("child answer")), new Handler(Text("after clear"))], tmux, terminal,
                         Settings(tmux: true, statusPane: true)))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(
            ["split-window", "select-pane", "split-window", "select-pane", "split-window", "select-pane", "kill-pane", "kill-pane", "split-window", "select-pane", "kill-pane", "kill-pane"],
            tmux.Commands.Select(c => c[0]));
        var splits = tmux.Named("split-window");
        Assert.Equal(StatusSplit(StatusFile()), splits[0]);
        Assert.Equal(["split-window", "-d", "-v", "-t", "%0"], splits[1][..5]);
        Assert.Contains("tmux-chat", splits[1]);
        Assert.Equal(["split-window", "-d", "-h", "-f", "-t", "%0"], splits[2][..6]);
        Assert.Contains("tmux-pane", splits[2]);
        Assert.Equal(["split-window", "-d", "-v", "-t", "%0"], splits[3][..5]);
        Assert.Contains("tmux-chat", splits[3]);
        Assert.Equal(["select-pane", "-t", "%1", "-T", "Status"], tmux.Named("select-pane")[0]);

        // The sweep closes the child's pane, /clear the chat pane; disposal the new chat pane, then the status pane.
        Assert.Equal(["%3", "%2", "%4", "%1"], tmux.Named("kill-pane").Select(c => c[2]));
        Assert.Contains("after clear", _stdout.ToString());
        Assert.Empty(PaneFiles());
    }

    [Fact]
    public async Task StatusPane_ShowsGitAtThePrompt_AndRefreshesAfterATurn()
    {
        TestGit.Run(Project, "init", "-q", "-b", "first");
        var parent = new Handler(Text("done"))
        {
            OnRequestAsync = token =>
            {
                TestGit.Run(Project, "symbolic-ref", "HEAD", "refs/heads/next");
                return File.WriteAllTextAsync(Path.Combine(Project, "new.txt"), "new", token);
            }
        };
        using var input = new GatedInput(null);
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using var repl = await CreateAsync([parent], new FakeTmux(), terminal, Settings(tmux: null, statusPane: true));
        var running = Task.Run(() => repl.RunAsync());
        await input.Reading(1).WaitAsync(TimeSpan.FromSeconds(10));
        await Until(() => Status()?.Contains(" first", StringComparison.Ordinal) == true);
        Assert.Contains("Changes 0", Status());

        input.Give("work");
        await input.Reading(2).WaitAsync(TimeSpan.FromSeconds(10));
        await Until(() => Status()?.Contains(" next", StringComparison.Ordinal) == true);
        Assert.Contains("Changes 1", Status());
        input.Give(null);
        Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.DoesNotContain(" next", _stdout.ToString() + _stderr);
    }

    [Fact]
    public async Task AtThePrompt_TheStatusShowsIdle_TheEstimatedContext_NoTurnsAndNoAgents()
    {
        var tmux = new FakeTmux();
        using var input = new GatedInput(null);
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([new Handler()], tmux, terminal, Settings(tmux: null, statusPane: true)))
        {
            var running = Task.Run(() => repl.RunAsync());
            await input.Reading(1).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Matches(@"^Session 00:00:0\d  ·  Mode ask  ·  Idle" + ParentStatus + @"\nContext ~[1-9][\d,]* tokens  ·  Turns 0  ·  Agents 0\n$", Status());
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        Assert.Null(Status());
    }

    [Fact]
    public async Task DuringATurn_TheStatusShowsWorking_TheTurns_AndTheLastReportedContext()
    {
        var tmux = new FakeTmux();
        var atRequest = new List<string?>();
        var parent = new Handler(TextWithUsage("first answer", 43_210), Text("second answer"))
        {
            OnRequestAsync = async _ =>
            {
                // The committed prompt is counted at the next redraw: the ticker's, within a second.
                if (atRequest.Count == 1) await Until(() => Status()?.Contains("Turns 2", StringComparison.Ordinal) == true);
                atRequest.Add(Status());
            }
        };
        using var input = new GatedInput("first prompt");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([parent], tmux, terminal, WithWindow(Settings(tmux: null, statusPane: true), 128_000)))
        {
            var running = Task.Run(() => repl.RunAsync());
            await input.Reading(2).WaitAsync(TimeSpan.FromSeconds(10));

            // Back at the prompt: the reported fill stands, and no estimate replaces it.
            Assert.Matches(@"  ·  Idle" + ParentStatus + @"\nContext 43,210 / 128,000 tokens \(33%\)  ·  Turns 1  ·  Agents 0\n$", Status());
            input.Give("second prompt");
            await input.Reading(3).WaitAsync(TimeSpan.FromSeconds(10));
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        Assert.Equal(2, atRequest.Count);
        Assert.Matches(@"  ·  Mode ask  ·  Working" + ParentStatus + @"\nContext ~[\d,]+ / 128,000 tokens \(~\d+%\)  ·  Turns [01]  ·  Agents 0\n$", atRequest[0]);
        Assert.Matches(@"^Session 00:00:0\d  ·  Mode ask  ·  Working" + ParentStatus + @"\nContext 43,210 / 128,000 tokens \(33%\)  ·  Turns 2  ·  Agents 0\n$", atRequest[1]);
    }

    [Fact]
    public async Task ChildRunning_TheStatusShowsOneAgent_AndNoneOnceItHasFinished()
    {
        var tmux = new FakeTmux();
        string? whileChild = null;
        var child = new Handler(Text("child answer"))
        {
            OnRequestAsync = _ =>
            {
                whileChild = Status();
                return Task.CompletedTask;
            }
        };
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([new Handler(Agent(), Text("done")), child], tmux, terminal, Settings(tmux: null, statusPane: true)))
        {
            var running = Task.Run(() => repl.RunAsync());
            await input.Reading(2).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Matches(@"  ·  Idle" + ParentStatus + @"\nContext ~[\d,]+ tokens  ·  Turns 1  ·  Agents 0\n$", Status());
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        Assert.Matches(@"  ·  Working" + ParentStatus + @"\nContext ~[\d,]+ tokens  ·  Turns 1  ·  Agents 1\n$", whileChild);

        // Status only: the child got no pane.
        Assert.Equal(["split-window", "select-pane", "kill-pane"], tmux.Commands.Select(c => c[0]));
    }

    [Fact]
    public async Task ShiftTab_TheStatusShowsTheNewModeBeforeTheLineIsSubmitted()
    {
        var tmux = new FakeTmux();
        var keys = new BlockingCollection<ConsoleKeyInfo>();
        ConsoleKeyInfo ReadKey() => keys.TryTake(out var key, TimeSpan.FromSeconds(10)) ? key : throw new InvalidOperationException("no key");
        var terminal = new ConsoleTerminal(new StringReader(""), _stdout, _stderr, onExit: _ => { }, width: 200, readKey: ReadKey, keyAvailable: () => keys.Count > 0);
        var parent = new Handler();
        await using (var repl = await CreateAsync([parent], tmux, terminal, Settings(tmux: null, statusPane: true)))
        {
            // The prompt read blocks its thread: the REPL runs on one of its own.
            var running = Task.Run(() => repl.RunAsync());
            await Until(() => Status()?.Contains("Mode ask  ·  Idle", StringComparison.Ordinal) == true);

            keys.Add(new ConsoleKeyInfo('\t', ConsoleKey.Tab, true, false, false));
            await Until(() => Status()?.Contains("Mode plan  ·  Idle", StringComparison.Ordinal) == true);

            keys.Add(new ConsoleKeyInfo('\u0004', ConsoleKey.D, false, false, true));
            Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        Assert.Empty(SessionFiles.All(Sessions));
    }

    [Fact]
    public async Task Clear_RestartsTheClock_AndShowsTheNewSessionsTurnsAndContext()
    {
        var tmux = new FakeTmux();
        // The two turns take long enough for the clock to pass two seconds.
        var parent = new Handler(TextWithUsage("first answer", 43_210), TextWithUsage("second answer", 50_000))
        {
            OnRequestAsync = token => Task.Delay(TimeSpan.FromMilliseconds(1100), token)
        };
        using var input = new GatedInput("first prompt");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        string? beforeClear;
        string? afterClear;
        await using (var repl = await CreateAsync([parent, new Handler()], tmux, terminal, Settings(tmux: null, statusPane: true)))
        {
            var running = Task.Run(() => repl.RunAsync());
            await input.Reading(2).WaitAsync(TimeSpan.FromSeconds(10));
            input.Give("second prompt");
            await input.Reading(3).WaitAsync(TimeSpan.FromSeconds(10));
            beforeClear = Status();
            input.Give("/clear");
            await input.Reading(4).WaitAsync(TimeSpan.FromSeconds(10));
            afterClear = Status();
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        Assert.Matches(@"^Session 00:00:0[2-9]  ·  .*  ·  Idle" + ParentStatus + @"\nContext 50,000 tokens  ·  Turns 2  ·  Agents 0\n$", beforeClear);
        Assert.Matches(@"^Session 00:00:0[01]  ·  Mode ask  ·  Idle" + ParentStatus + @"\nContext ~[\d,]+ tokens  ·  Turns 0  ·  Agents 0\n$", afterClear);
    }

    [Fact]
    public async Task MidTurn_ARequestReportingItsTokens_UpdatesTheContextBeforeTheTurnEnds()
    {
        var tmux = new FakeTmux();
        string? atSecondRound = null;
        int requests = 0;
        // The first round is a tool call that reports its usage; the second request of the same turn sees the strip.
        var parent = new Handler(WithUsage(Call("Glob", new { pattern = "*" }, "glob"), 43_210), Text("done"))
        {
            OnRequestAsync = _ =>
            {
                if (Interlocked.Increment(ref requests) == 2) atSecondRound = Status();
                return Task.CompletedTask;
            }
        };
        using var input = new GatedInput("look around");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([parent], tmux, terminal, Settings(tmux: null, statusPane: true)))
        {
            var running = Task.Run(() => repl.RunAsync());
            await input.Reading(2).WaitAsync(TimeSpan.FromSeconds(10));
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        Assert.Matches(@"  ·  Mode ask  ·  Working" + ParentStatus + @"\nContext 43,210 tokens  ·  Turns 1  ·  Agents 0\n$", atSecondRound);
    }

    [Theory]
    [InlineData(null, "provider default", "high")]
    [InlineData("low|High", "low", "High")]
    public async Task Effort_UpdatesAndResetsAtThePromptWithoutATurn(string? levels, string initial, string selected)
    {
        var settings = Settings(tmux: null, statusPane: true);
        settings = settings with { Profiles = [settings.ProfileNamed("parent") with { Effort = levels }] };
        using var input = new GatedInput(null);
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using var repl = await CreateAsync([new Handler()], new FakeTmux(), terminal, settings);
        var running = Task.Run(() => repl.RunAsync());
        await input.Reading(1).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains($"Effort {initial}  ·  Profile parent (parent-model)", Status());
        input.Give("/effort HIGH");
        await input.Reading(2).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains($"Effort {selected}  ·  Profile parent (parent-model)", Status());
        input.Give("/effort invalid");
        await input.Reading(3).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains($"Effort {selected}  ·  Profile parent (parent-model)", Status());
        input.Give("/effort default");
        await input.Reading(4).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains($"Effort {initial}  ·  Profile parent (parent-model)", Status());
        input.Give(null);
        Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Theory]
    [InlineData("low", "low")]
    [InlineData("private-value", "overridden")]
    public async Task Effort_AnExtraOverridesTheSelectionWithoutExposingArbitraryValues(string extra, string displayed)
    {
        var settings = Settings(tmux: null, statusPane: true);
        var profile = settings.ProfileNamed("parent") with { Effort = "high|max", Extras = new() { ["reasoning_effort"] = JsonValues.FromString(extra) } };
        using var terminal = new ConsoleTerminal(new StringReader("/effort max\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using var repl = await CreateAsync([new Handler()], new FakeTmux(), terminal, settings with { Profiles = [profile] });
        Assert.Equal(0, await repl.RunAsync());
        Assert.Contains($"Effort {displayed}  ·  Profile parent (parent-model)", Status());
        Assert.DoesNotContain("private-value", Status());
    }

    [Fact]
    public async Task ProfileSwitch_TheStatusShowsTheNewProfile_FallbackEffortAndWindow()
    {
        var tmux = new FakeTmux();
        var settings = Settings(tmux: null, statusPane: true);
        var parent = settings.ProfileNamed("parent");
        settings = settings with
        {
            Profiles = [parent, parent with { Name = "second", Model = "second-model", Effort = "low|medium", ContextWindow = 64_000 }]
        };
        using var input = new GatedInput("/effort high");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        string? afterSwitch;
        await using (var repl = await CreateAsync([new Handler(), new Handler()], tmux, terminal, settings))
        {
            var running = Task.Run(() => repl.RunAsync());
            await input.Reading(2).WaitAsync(TimeSpan.FromSeconds(10));
            input.Give("/profile second");
            await input.Reading(3).WaitAsync(TimeSpan.FromSeconds(10));
            afterSwitch = Status();
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        Assert.Contains("Switched to profile 'second'", _stdout.ToString());
        Assert.Matches(@"  ·  Mode ask  ·  Idle  ·  Effort low  ·  Profile second \(second-model\)\nContext ~[\d,]+ / 64,000 tokens \(~\d+%\)  ·  Turns 0  ·  Agents 0\n$", afterSwitch);
    }

    [Fact]
    public async Task PlanOffer_TheStatusShowsIdleWhileTheOfferWaits()
    {
        var tmux = new FakeTmux();
        string plan = Path.Combine(Project, ".agents", "plans", "plan.md");
        var parent = new Handler(Call("Write", new { file_path = plan, content = "# Plan\n" }, "write-plan"), Text("planned"));
        using var input = new GatedInput("plan it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        string? atOffer;
        await using (var repl = await CreateAsync([parent], tmux, terminal, Settings(tmux: null, statusPane: true), mode: AgentMode.Plan))
        {
            var running = Task.Run(() => repl.RunAsync());

            // Read 2 is the plan→edit offer's answer.
            await input.Reading(2).WaitAsync(TimeSpan.FromSeconds(10));
            atOffer = Status();
            Assert.Contains("Implement in edit mode?", _stdout.ToString());
            input.Give("n");
            await input.Reading(3).WaitAsync(TimeSpan.FromSeconds(10));
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        Assert.Matches(@"  ·  Mode plan  ·  Idle" + ParentStatus + @"\nContext ~[\d,]+ tokens  ·  Turns 1  ·  Agents 0\n$", atOffer);
    }

    [Fact]
    public async Task HandoffOffer_TheStatusShowsIdleWhileTheOfferWaits()
    {
        var tmux = new FakeTmux();
        var parent = new Handler(Text("hello"), Text("### Decisions\nnone"));
        using var input = new GatedInput("hi");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        string? atOffer;
        await using (var repl = await CreateAsync([parent], tmux, terminal, Settings(tmux: null, statusPane: true)))
        {
            var running = Task.Run(() => repl.RunAsync());
            await input.Reading(2).WaitAsync(TimeSpan.FromSeconds(10));
            input.Give("/handoff");

            // Read 3 is the fresh-session offer's answer.
            await input.Reading(3).WaitAsync(TimeSpan.FromSeconds(10));
            atOffer = Status();
            Assert.Contains("Start a fresh session from it?", _stdout.ToString());
            input.Give("n");
            await input.Reading(4).WaitAsync(TimeSpan.FromSeconds(10));
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        Assert.Matches(@"  ·  Mode ask  ·  Idle" + ParentStatus + @"\nContext ~[\d,]+ tokens  ·  Turns 2  ·  Agents 0\n$", atOffer);
    }

    [Fact]
    public async Task Resume_RestartsTheClock_AndShowsTheResumedSessionsModeAndTurns()
    {
        // Recorded in ask mode, with one prompt; this REPL starts in edit mode.
        string id = await RecordSessionAsync();
        var tmux = new FakeTmux();
        using var input = new GatedInput(null);
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        string? beforeResume = null;
        string? afterResume;
        await using (var repl = await CreateAsync([new Handler(), new Handler()], tmux, terminal, Settings(tmux: null, statusPane: true), mode: AgentMode.Edit))
        {
            var running = Task.Run(() => repl.RunAsync());
            await input.Reading(1).WaitAsync(TimeSpan.FromSeconds(10));

            // The ticker samples elapsed time, so a delayed tick can skip 00:00:02 entirely. Require an
            // advance while idle and a clock beyond the resumed session's 0–1 second range.
            static TimeSpan Clock(string? frame)
            {
                Assert.StartsWith("Session ", frame);
                return TimeSpan.ParseExact(frame.AsSpan("Session ".Length, 8), "c", System.Globalization.CultureInfo.InvariantCulture);
            }

            var first = Clock(Status());
            await Until(() =>
            {
                beforeResume = Status();
                var elapsed = Clock(beforeResume);
                return elapsed > first && elapsed >= TimeSpan.FromSeconds(2);
            });
            input.Give("/resume " + id);
            await input.Reading(2).WaitAsync(TimeSpan.FromSeconds(10));
            afterResume = Status();
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        Assert.Matches(@"^Session \d\d:\d\d:\d\d  ·  Mode edit  ·  Idle" + ParentStatus + @"\nContext ~[\d,]+ tokens  ·  Turns 0  ·  Agents 0\n$", beforeResume);
        Assert.Matches(@"^Session 00:00:0[01]  ·  Mode ask  ·  Idle" + ParentStatus + @"\nContext ~[\d,]+ tokens  ·  Turns 1  ·  Agents 0\n$", afterResume);
    }

    [Fact]
    public async Task StatusSplitFails_LeavesNoStatusFile_LogsOneTmuxRecord_AndTheSessionAnswers()
    {
        var tmux = new FakeTmux { Answer = args => args.Contains("tmux-status") ? TmuxResult.Failure("no space for new pane") : null };
        var terminal = new ConsoleTerminal(new StringReader("hi\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([new Handler(Text("hello back"))], tmux, terminal, Settings(tmux: null, statusPane: true)))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(["split-window"], tmux.Commands.Select(c => c[0]));
        Assert.False(File.Exists(StatusFile()));
        Assert.Empty(PaneFiles());
        var line = Assert.Single(LogLines(RootLog(), "tmux"));
        Assert.Equal("split-window", line.GetProperty("command").GetString());
        Assert.Equal("no space for new pane", line.GetProperty("error").GetString());
        Assert.Contains("hello back", _stdout.ToString());
    }

    [Fact]
    public async Task StatusPaneClosedByTheUser_TheKillAtDisposeFails_TheFileIsDeletedAnyway_AndOneTmuxRecord()
    {
        var tmux = new FakeTmux { Answer = args => args[0] == "kill-pane" ? TmuxResult.Failure("can't find pane: " + args[2]) : null };
        var terminal = new ConsoleTerminal(new StringReader("hi\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([new Handler(Text("hello back"))], tmux, terminal, Settings(tmux: null, statusPane: true)))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(["split-window", "select-pane", "kill-pane"], tmux.Commands.Select(c => c[0]));
        Assert.False(File.Exists(StatusFile()));
        Assert.False(File.Exists(StatusFile() + ".tmp"));
        var line = Assert.Single(LogLines(RootLog(), "tmux"));
        Assert.Equal("kill-pane", line.GetProperty("command").GetString());
        Assert.Equal("can't find pane: %1", line.GetProperty("error").GetString());
        Assert.Contains("hello back", _stdout.ToString());
    }

    [Theory]
    [InlineData(null, "tmux.statusPane is on, but CodeNinja is not running inside tmux (TMUX is not set), so no status pane opens")]
    [InlineData(true, "tmux.enabled and tmux.statusPane are on, but CodeNinja is not running inside tmux (TMUX is not set), so sub-agents get no tmux panes and no status pane opens")]
    public async Task NotInsideTmux_StatusPaneOn_RunsNoTmuxCommand_AndLogsOneNoteNamingTheKeys(bool? enabled, string note)
    {
        var tmux = new FakeTmux();
        var terminal = new ConsoleTerminal(new StringReader("hi\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([new Handler(Text("hello back"))], tmux, terminal, Settings(tmux: enabled, statusPane: true), environment: _ => null))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Empty(tmux.Commands);
        Assert.False(File.Exists(StatusFile()));
        Assert.Equal(note, Assert.Single(LogLines(RootLog(), "startup-note")).GetProperty("message").GetString());
        Assert.DoesNotContain("tmux", _stderr.ToString());
    }

    [Fact]
    public async Task OneShot_StatusPaneOn_OpensNoStatusPane()
    {
        var tmux = new FakeTmux();
        await using (var repl = await CreateAsync([new Handler(Agent()), new Handler(Text("child answer"))], tmux, settings: Settings(tmux: null, statusPane: true)))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        Assert.Empty(tmux.Commands);
        Assert.False(File.Exists(StatusFile()));
        Assert.Equal("root answer" + Environment.NewLine, _stdout.ToString());
    }

    [Fact]
    public async Task MainTerminal_IsTheSameWithTheStatusPaneOnAndOff()
    {
        // The same interactive session twice, with the status pane off and on; with the ids made equal, the main terminal's
        // stdout and stderr are byte for byte the same.
        string Run(string folder) => Path.Combine(_root, folder);
        var outputs = new List<(string Stdout, string Stderr)>();
        foreach (var (folder, statusPane) in new[] { ("off", (bool?)null), ("on", true) })
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var tmux = new FakeTmux();
            var terminal = new ConsoleTerminal(new StringReader("delegate it\nand now?\n/plan\n/exit\n"), stdout, stderr, onExit: _ => { }, width: 200);
            // Keep the first session's chat log out of the second run's map and context estimate.
            var settings = Settings(tmux: null, statusPane: statusPane) with { Harness = new HarnessSettings(RepoMapTokens: 0) };
            await using (var repl = await CreateAsync([new Handler(Agent(), Text("first answer"), Text("second answer")), new Handler(Text("child answer"))],
                             tmux, terminal, settings, sessions: Run(folder)))
            {
                Assert.Equal(0, await repl.RunAsync());
            }

            string id = ParentId(Run(folder));
            outputs.Add((stdout.ToString().Replace(id, "<id>"), stderr.ToString().Replace(id, "<id>")));
            Assert.Equal(statusPane is null ? 0 : 3, tmux.Commands.Count);
        }

        Assert.Equal(outputs[0].Stdout, outputs[1].Stdout);
        Assert.Equal(outputs[0].Stderr, outputs[1].Stderr);
        Assert.Contains("second answer", outputs[0].Stdout);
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
