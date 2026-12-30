using System.Net;
using System.Text;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using static CodeNinja.Tests.Cli.HerdrReporterTests;

namespace CodeNinja.Tests.Cli;

public sealed class HerdrPanesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-herdr-panes-").FullName;
    private readonly Runner _runner = new();

    public void Dispose() => Directory.Delete(_root, true);

    private sealed class Runner : ITmuxRunner
    {
        private int _next;
        public List<string[]> Calls { get; } = [];
        public Func<string[], TmuxResult?>? Respond { get; set; }

        public Task<TmuxResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            var args = arguments.ToArray();
            Calls.Add(args);
            var result = Respond?.Invoke(args) ?? args switch
            {
                ["pane", "split", ..] => Pane("w1:p" + ++_next),
                ["pane", "get", var id] => Pane(id),
                ["pane", "run", ..] => TmuxResult.Success(),
                ["pane", "layout", "--current"] => TmuxResult.Success("""
                    {"result":{"layout":{"panes":[
                      {"pane_id":"w1:p7","rect":{"width":160,"height":60}},
                      {"pane_id":"w1:p1","rect":{"width":160,"height":45}},
                      {"pane_id":"w1:p2","rect":{"width":50,"height":30}}]}}}
                    """),
                ["split-window", ..] => TmuxResult.Success("%1 100"),
                ["select-pane" or "kill-pane", ..] => TmuxResult.Success(),
                _ => throw new InvalidOperationException(string.Join(' ', args))
            };
            return Task.FromResult(result);
        }
    }

    private static TmuxResult Pane(string id, string terminal = "term_original") =>
        TmuxResult.Success("{\"result\":{\"pane\":{\"pane_id\":\"" + id + "\",\"terminal_id\":\"" + terminal + "\"}}}");

    private HerdrPanes Panes() => new(_runner, "w1:p7", ["/a b/it's $(not a command)\n\x1b/bin/dotnet", "/a b/CodeNinja.dll"], 123);

    private TmuxChatRequest Chat() => new(Path.Combine(_root, "it's $(not a command).chat.pane"), Path.Combine(_root, "file=two words.inbox"));

    private static string[] Viewer(string[] split) => FakeHerdr.Values(split, "--env").Where(s => s.StartsWith("CN_", StringComparison.Ordinal))
        .Select(s => s[(s.IndexOf('=') + 1)..]).ToArray();

    [Fact]
    public async Task ChatAgentAndQuestion_UseNonFocusingSplits_OnlyArgumentReferencesInTheShell_IndependentLifetimes()
    {
        var panes = Panes();
        var chat = (await panes.OpenChatAsync(Chat(), CancellationToken.None)).Pane!;
        var agent = (await panes.OpenAsync(new(Path.Combine(_root, "agent.pane"), "private task", true, _root), CancellationToken.None)).Pane!;
        var question = (await panes.OpenQuestionAsync(new(Path.Combine(_root, "q.pane"), Path.Combine(_root, "q.inbox"), "private question"), CancellationToken.None)).Pane!;
        chat.WriteLine("private chat");
        agent.WriteHeader("Agent 1", "private task");
        question.WriteLine("private question");
        Assert.Contains("private task", ReadFeed(agent.FeedPath));
        Assert.Contains("private chat", ReadFeed(chat.FeedPath));
        Assert.Contains("private question", ReadFeed(question.FeedPath));

        var splits = _runner.Calls.Where(c => c[1] == "split").ToArray();
        Assert.Equal(3, splits.Length);
        Assert.All(splits, c => Assert.Contains("--no-focus", c));
        Assert.Equal("w1:p7", FakeHerdr.Value(splits[0], "--pane"));
        Assert.Equal("w1:p7", FakeHerdr.Value(splits[1], "--pane"));
        Assert.Equal("down", FakeHerdr.Value(splits[0], "--direction"));
        Assert.Equal("right", FakeHerdr.Value(splits[1], "--direction"));
        Assert.Equal("down", FakeHerdr.Value(splits[2], "--direction"));
        Assert.Equal(agent.Id, FakeHerdr.Value(splits[2], "--pane"));
        Assert.Equal(["tmux-chat", chat.FeedPath, chat.InboxPath, "123"], Viewer(splits[0])[2..]);
        Assert.Equal(["tmux-pane", agent.FeedPath, "123"], Viewer(splits[1])[2..]);
        Assert.Equal(["tmux-chat", question.FeedPath, question.InboxPath, "123"], Viewer(splits[2])[2..]);
        var runs = _runner.Calls.Where(c => c[1] == "run").ToArray();
        Assert.Equal([chat.Id, agent.Id, question.Id], runs.Select(c => c[2]));
        Assert.All(runs, c => Assert.Matches("^test -n \"\\$CN_[a-f0-9]+_0\" && exec( \"\\$CN_[a-f0-9]+_[0-9]\")+$", c[3]));
        Assert.DoesNotContain(_runner.Calls.SelectMany(c => c), a => a.Contains("private", StringComparison.Ordinal));

        await panes.CloseAllAsync(CancellationToken.None);
        Assert.False(File.Exists(agent.FeedPath));
        Assert.True(File.Exists(chat.InboxPath));
        Assert.True(File.Exists(question.InboxPath));
        await panes.CloseQuestionAsync(question, CancellationToken.None);
        await panes.CloseChatAsync(CancellationToken.None);
        Assert.Empty(Directory.GetFiles(_root));
        Assert.DoesNotContain(_runner.Calls, c => c[1] == "close");
    }

    [Fact]
    public async Task ReopeningChatQuestionAndWokenChild_NeverRevivesAnOldViewerOrReusesItsInbox()
    {
        var panes = Panes();
        var child = new TmuxPaneRequest(Path.Combine(_root, "agent.pane"), "agent", false, _root);
        var question = new TmuxQuestionRequest(Path.Combine(_root, "q.pane"), Path.Combine(_root, "q.inbox"), "question");
        var firstChat = (await panes.OpenChatAsync(Chat(), CancellationToken.None)).Pane!;
        var firstAgent = (await panes.OpenAsync(child, CancellationToken.None)).Pane!;
        var firstQuestion = (await panes.OpenQuestionAsync(question, CancellationToken.None)).Pane!;
        await panes.CloseQuestionAsync(firstQuestion, CancellationToken.None);
        firstAgent.Finish("done");

        var chat = (await panes.OpenChatAsync(Chat(), CancellationToken.None)).Pane!;
        var agent = (await panes.OpenAsync(child, CancellationToken.None)).Pane!;
        var pending = (await panes.OpenQuestionAsync(question, CancellationToken.None)).Pane!;
        string[] old = [firstAgent.FeedPath, firstChat.FeedPath, firstChat.InboxPath, firstQuestion.FeedPath, firstQuestion.InboxPath];
        Assert.All(old, path => Assert.False(File.Exists(path)));
        string[] current = [agent.FeedPath, chat.FeedPath, chat.InboxPath, pending.FeedPath, pending.InboxPath];
        Assert.All(current, path => Assert.True(File.Exists(path)));

        using var errors = new StringWriter();
        Assert.Equal(0, await TmuxPaneCommand.RunAsync(firstAgent.FeedPath, () => true, Stream.Null, errors, TimeSpan.Zero, CancellationToken.None, watchFeed: true));
        await TmuxChatCommand.ForwardAsync(new StringReader("late line\n"), firstChat.InboxPath, errors, CancellationToken.None);
        Assert.False(File.Exists(firstChat.InboxPath));
        Assert.Equal("", ReadFeed(chat.InboxPath));
        Assert.Equal("", errors.ToString());
        await panes.CloseQuestionAsync(pending, CancellationToken.None);
        await panes.CloseChatAsync(CancellationToken.None);
        await panes.CloseAllAsync(CancellationToken.None);
        Assert.Empty(Directory.GetFiles(_root));
    }

    private static string ReadFeed(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [Fact]
    public async Task RepeatedChatId_DoesNotSubmitInputToOurExistingChat()
    {
        var panes = Panes();
        var chat = await panes.OpenChatAsync(Chat(), CancellationToken.None);
        Assert.Equal("w1:p1", chat.Pane?.Id);
        _runner.Respond = _ => Pane("w1:p1");
        var agent = await panes.OpenAsync(new(Path.Combine(_root, "agent.pane"), "agent", false, _root), CancellationToken.None);
        Assert.Null(agent.Pane);
        Assert.Equal(["split", "get", "run", "split"], _runner.Calls.Select(c => c[1]));
        await panes.CloseChatAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData("bad JSON")]
    [InlineData("{\"result\":null}")]
    [InlineData("{\"result\":{\"pane\":{\"pane_id\":\"w1:p1\"}}}")]
    [InlineData("{\"result\":{\"pane\":{\"pane_id\":\"--current\",\"terminal_id\":\"term_1\"}}}")]
    [InlineData("{\"result\":{\"pane\":{\"pane_id\":\"w1:p7\",\"terminal_id\":\"term_1\"}}}")]
    public async Task InvalidOrParentId_NeverSubmitsInputOrClosesAPane(string output)
    {
        _runner.Respond = _ => TmuxResult.Success(output);
        var opened = await Panes().OpenChatAsync(Chat(), CancellationToken.None);
        Assert.Null(opened.Pane);
        Assert.Equal("pane split", Assert.Single(opened.Failures).Command);
        Assert.Single(_runner.Calls);
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task ReusedPaneIdWithAnotherTerminal_NeverSubmitsInput()
    {
        _runner.Respond = args => args[1] == "get" ? Pane(args[2], "term_reused") : null;
        var opened = await Panes().OpenChatAsync(Chat(), CancellationToken.None);
        Assert.Null(opened.Pane);
        Assert.Equal("pane get", Assert.Single(opened.Failures).Command);
        Assert.Equal(["split", "get"], _runner.Calls.Select(c => c[1]));
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task RunFailure_DeletesFilesWithoutClosingAnUnverifiedPane()
    {
        _runner.Respond = args => args[1] == "run" ? TmuxResult.Failure("stale id") : null;
        var opened = await Panes().OpenChatAsync(Chat(), CancellationToken.None);
        Assert.Null(opened.Pane);
        Assert.Equal(new TmuxFailure("pane run", "stale id"), Assert.Single(opened.Failures));
        Assert.Equal(["split", "get", "run"], _runner.Calls.Select(c => c[1]));
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task CancellationDuringSplit_FinishesSubmittingViewerAndDeletesFeedToStopIt()
    {
        using var cancel = new CancellationTokenSource();
        _runner.Respond = _ => { cancel.Cancel(); return null; };
        var opened = await Panes().OpenChatAsync(Chat(), cancel.Token);
        Assert.Null(opened.Pane);
        Assert.Equal(["split", "get", "run"], _runner.Calls.Select(c => c[1]));
        Assert.Empty(Directory.GetFiles(_root));
    }

    private sealed class Handler(params string[] replies) : HttpMessageHandler
    {
        private readonly Queue<string> _replies = new(replies);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string reply = _replies.TryDequeue(out var round) ? round : FakeChatSse.Text("answer");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + reply + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            });
        }
    }

    [Theory]
    [InlineData("herdr", 2, 0)]
    [InlineData("both", 2, 0)]
    [InlineData("outside", 0, 2)]
    [InlineData("default", 0, 0)]
    [InlineData("disabled", 0, 0)]
    [InlineData("unsupported-shell", 0, 0)]
    [InlineData("restricted", 0, 0)]
    [InlineData("one-shot", 0, 0)]
    public async Task Repl_OnlyInteractiveAndOptedIn_PrefersHerdrAndPreservesTmuxOutside(string mode, int nativeSplits, int tmuxSplits)
    {
        var tmux = new Runner();
        var settings = new Settings(DefaultProfile: "test", Profiles: [new("test", Model: "m", Endpoint: "https://example.com/v1", ApiKey: "key", PromptVariant: "glm")],
            Jev: new JevSettings(ApiKey: ""), Tmux: new TmuxSettings(mode is "both" or "outside"),
            Herdr: new HerdrSettings(Enabled: mode == "disabled" ? false : null, Panes: mode == "default" ? null : true)) { Restricted = mode == "restricted" };
        using var input = new StringReader(mode == "restricted" ? "" : "start\n");
        using var output = new StringWriter();
        using var terminal = new ConsoleTerminal(input, output, output, _ => { }, width: 120);
        var parent = new Handler(FakeChatSse.ToolCall("Agent", new { description = "inspect project", prompt = "inspect files" }, "spawn"));
        var handlers = new Queue<Handler>([parent, new Handler()]);
        var options = new ReplOptions
        {
            SessionClientFactory = (profile, ids) => new ChatCompletionsClient(new HttpClient(handlers.Dequeue()), profile, sessionCallIds: ids, disposeHttpClient: true),
            SessionFolder = Path.Combine(_root, "sessions"), UserHomeOverride = _root, XdgConfigHomeOverride = _root,
            ResolveExecutable = name => name == "tmux" ? Path.Combine(_root, "tmux") : null,
            TmuxEnvironment = name => name == "TMUX_PANE" ? "%0" : "socket", TmuxRunner = tmux,
            HerdrEnvironment = mode == "outside" ? _ => null : key => mode == "unsupported-shell" && key == "SHELL" ? "/usr/bin/nu" : InsideHerdr(key),
            HerdrRunner = new FakeHerdr(), HerdrPaneRunner = _runner
        };
        await using (var repl = await TestRepl.CreateAsync(_root, settings, settings.ProfileNamed("test"), terminal, options))
        {
            Assert.Equal(0, mode == "one-shot" ? await repl.RunOneShotAsync("start") : await repl.RunAsync());
        }

        if (OperatingSystem.IsWindows())
        {
            nativeSplits = 0;
            if (mode == "both") tmuxSplits = 2;
        }

        Assert.Equal(nativeSplits, _runner.Calls.Count(c => c[1] == "split"));
        Assert.Equal(tmuxSplits, tmux.Calls.Count(c => c[0] == "split-window"));
        Assert.Empty(Directory.GetFiles(_root, "*.pane", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(_root, "*.inbox", SearchOption.AllDirectories));
    }
}
