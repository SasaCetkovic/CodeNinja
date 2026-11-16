using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// Where <see cref="TmuxPanes"/> puts its panes: the chat pane under the main pane, the first sub-agent pane a
/// full-height column on the right (<c>-h -f</c>), each later one a split of the largest open sub-agent pane that
/// <c>list-panes</c> reports (side by side when it is at least twice as wide as high), under the pane opened last when
/// <c>list-panes</c> fails, and where the first one goes when it lists none of them. With a window that sizes its panes as tmux does
/// (<see cref="TmuxWindowFake"/>), ten parallel <c>Agent</c> calls in a 160×48 window all get a pane in the right half,
/// while the main, chat and status panes keep the left.
/// </summary>
public sealed class TmuxLayoutTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-tmux-layout-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    private TmuxPaneRequest Request(int child) =>
        new(Path.Combine(_root, $"p.{child}.pane"), $"Agent {child}: task {child}", false, _root);

    private static TmuxPanes Panes(ITmuxRunner runner) => new(runner, "%0", ["/usr/local/bin/codeninja"], 42);

    private static string[] SplitFlags(string[] split) => split[2..Array.IndexOf(split, "-P")];

    /// <summary>A tmux that answers <c>split-window</c> with <c>%1</c>, <c>%2</c>, … and <c>list-panes</c> with <see cref="List"/>.</summary>
    private sealed class ScriptedTmux : ITmuxRunner
    {
        private int _opened;

        public List<string[]> Commands { get; } = [];
        public Func<TmuxResult> List { get; set; } = () => TmuxResult.Success();

        public Task<TmuxResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            Commands.Add(arguments.ToArray());
            return Task.FromResult(arguments[0] switch
            {
                "split-window" => TmuxResult.Success("%" + ++_opened + " 80\n"),
                "list-panes" => List(),
                _ => TmuxResult.Success()
            });
        }

        public string[][] Splits => Commands.Where(c => c[0] == "split-window").ToArray();
    }

    [Fact]
    public async Task ChatPane_GoesUnderTheMainPane()
    {
        var tmux = new ScriptedTmux();
        var panes = Panes(tmux);

        var chat = await panes.OpenChatAsync(new TmuxChatRequest(Path.Combine(_root, "s.chat.pane"), Path.Combine(_root, "s.chat.inbox")), CancellationToken.None);

        Assert.NotNull(chat.Pane);
        Assert.Equal(["-v", "-t", "%0"], SplitFlags(tmux.Commands[0]));
        await panes.CloseChatAsync(CancellationToken.None);
    }

    [Fact]
    public async Task FirstChildPane_IsAFullHeightColumnSplitFromTheMainPane_WithoutAListing_AlsoBesideTheChatPane()
    {
        var tmux = new ScriptedTmux();
        var panes = Panes(tmux);
        await panes.OpenChatAsync(new TmuxChatRequest(Path.Combine(_root, "s.chat.pane"), Path.Combine(_root, "s.chat.inbox")), CancellationToken.None);

        var opening = await panes.OpenAsync(Request(1), CancellationToken.None);

        Assert.NotNull(opening.Pane);
        Assert.Empty(opening.Failures);
        Assert.Equal(["-h", "-f", "-t", "%0"], SplitFlags(tmux.Splits[1]));
        Assert.DoesNotContain(tmux.Commands, c => c[0] == "list-panes");
        await panes.CloseAllAsync(CancellationToken.None);
        await panes.CloseChatAsync(CancellationToken.None);
    }

    [Theory]
    // A tie goes to the pane opened first; at twice as wide as high or wider it splits side by side.
    [InlineData("%1 50 20\n%2 50 20\n", "%1", "-h")]
    [InlineData("%1 30 20\n%2 50 20\n", "%2", "-h")]
    // 39 is less than twice 20: stacked.
    [InlineData("%1 30 20\n%2 39 20\n", "%2", "-v")]
    [InlineData("%2 80 10\n%1 79 10\n", "%2", "-h")]
    // Panes that are not sub-agent panes (the main, chat and status panes, the user's own) are never split.
    [InlineData("%0 160 48\n%1 20 10\n%9 100 40\n%2 20 12\n", "%2", "-v")]
    public async Task NextChildPane_SplitsTheLargestListedSubAgentPane_SideBySideWhenAtLeastTwiceAsWideAsHigh(string listing, string target, string direction)
    {
        var tmux = new ScriptedTmux();
        var panes = Panes(tmux);
        await panes.OpenAsync(Request(1), CancellationToken.None);
        await panes.OpenAsync(Request(2), CancellationToken.None);
        tmux.List = () => TmuxResult.Success(listing);

        var opening = await panes.OpenAsync(Request(3), CancellationToken.None);

        Assert.NotNull(opening.Pane);
        Assert.Empty(opening.Failures);
        Assert.Equal(["list-panes", "-t", "%0", "-F", "#{pane_id} #{pane_width} #{pane_height}"], tmux.Commands[^3]);
        Assert.Equal([direction, "-t", target], SplitFlags(tmux.Splits[2]));
        await panes.CloseAllAsync(CancellationToken.None);
    }

    /// <summary>
    /// A failed <c>list-panes</c> stacks the next pane under the one opened last; one that lists none of them (they are all
    /// gone) puts it where the first pane goes, a column beside the main pane. Either is returned as a failure.
    /// </summary>
    [Theory]
    [InlineData(false, "list-panes", "server exited unexpectedly")]
    [InlineData(true, "list-panes", "it listed none of the sub-agent panes")]
    public async Task ListPanesFailsOrListsNone_TheNextPaneStacksUnderTheOneOpenedLastOrOpensAColumn_AndTheFailureIsReturned(bool succeeds, string command, string error)
    {
        var tmux = new ScriptedTmux();
        var panes = Panes(tmux);
        await panes.OpenAsync(Request(1), CancellationToken.None);
        await panes.OpenAsync(Request(2), CancellationToken.None);
        tmux.List = () => succeeds ? TmuxResult.Success("%0 160 48\n") : TmuxResult.Failure("server exited unexpectedly");

        var opening = await panes.OpenAsync(Request(3), CancellationToken.None);

        Assert.NotNull(opening.Pane);
        Assert.Equal([new TmuxFailure(command, error)], opening.Failures);
        Assert.Equal(succeeds ? ["-h", "-f", "-t", "%0"] : ["-v", "-t", "%2"], SplitFlags(tmux.Splits[2]));
        await panes.CloseAllAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ListPanesCanceled_OpensNoPane_AndLeavesNoFeed()
    {
        using var cancel = new CancellationTokenSource();
        var tmux = new ScriptedTmux();
        var panes = Panes(tmux);
        await panes.OpenAsync(Request(1), CancellationToken.None);
        tmux.List = () =>
        {
            cancel.Cancel();
            throw new OperationCanceledException(cancel.Token);
        };

        var opening = await panes.OpenAsync(Request(2), cancel.Token);

        Assert.Null(opening.Pane);
        Assert.Empty(opening.Failures);
        Assert.Single(tmux.Splits);
        Assert.False(File.Exists(Request(2).FeedPath));
        await panes.CloseAllAsync(CancellationToken.None);
    }

    [Fact]
    public async Task OnceTheLastChildPaneClosed_TheNextOneOpensTheColumnAgain()
    {
        var tmux = new ScriptedTmux();
        var panes = Panes(tmux);
        var first = await panes.OpenAsync(Request(1), CancellationToken.None);
        first.Pane!.Finish("Agent 1: completed (0 tool calls)");

        // Opening closes the finished pane first, so no sub-agent pane is open when the next one splits.
        var second = await panes.OpenAsync(Request(2), CancellationToken.None);

        Assert.NotNull(second.Pane);
        Assert.Equal(["split-window", "select-pane", "kill-pane", "split-window", "select-pane"], tmux.Commands.Select(c => c[0]));
        Assert.Equal(["-h", "-f", "-t", "%0"], SplitFlags(tmux.Splits[1]));
        await panes.CloseAllAsync(CancellationToken.None);
    }

    private TmuxQuestionRequest Question(int k) =>
        new(Path.Combine(_root, $"s.question-{k}.pane"), Path.Combine(_root, $"s.question-{k}.inbox"), $"Question #{k}: agent-1");

    [Fact]
    public async Task AQuestionPane_WithNoneOpen_IsTheColumn_RunsTheChatViewer_AndIsTitledWithItsHashesDoubled()
    {
        var tmux = new ScriptedTmux();
        var panes = Panes(tmux);

        var opening = await panes.OpenQuestionAsync(Question(1), CancellationToken.None);

        Assert.NotNull(opening.Pane);
        Assert.Empty(opening.Failures);
        Assert.Equal(["split-window", "-d", "-h", "-f", "-t", "%0", "-P", "-F", "#{pane_id} #{pane_width}", "--", "/usr/local/bin/codeninja",
            "tmux-chat", Question(1).FeedPath, Question(1).InboxPath, "42"], tmux.Commands[0]);
        Assert.Equal(["select-pane", "-t", "%1", "-T", "Question ##1: agent-1"], tmux.Commands[1]);
        Assert.True(File.Exists(Question(1).FeedPath));
        Assert.True(File.Exists(Question(1).InboxPath));
        await panes.CloseQuestionAsync(opening.Pane, CancellationToken.None);
    }

    [Fact]
    public async Task AQuestionPane_SplitsAnOpenChildPane_AndALaterChildPaneMaySplitIt()
    {
        var tmux = new ScriptedTmux();
        var panes = Panes(tmux);
        await panes.OpenAsync(Request(1), CancellationToken.None);
        tmux.List = () => TmuxResult.Success("%1 100 60\n");

        var question = await panes.OpenQuestionAsync(Question(1), CancellationToken.None);

        Assert.NotNull(question.Pane);
        Assert.Equal(["-v", "-t", "%1"], SplitFlags(tmux.Splits[1]));

        // The question pane is now the largest listed one, so the next child's pane splits it.
        tmux.List = () => TmuxResult.Success("%1 50 30\n%2 50 40\n");
        await panes.OpenAsync(Request(2), CancellationToken.None);
        Assert.Equal(["-v", "-t", "%2"], SplitFlags(tmux.Splits[2]));
        await panes.CloseAllAsync(CancellationToken.None);
        await panes.CloseQuestionAsync(question.Pane, CancellationToken.None);
    }

    [Fact]
    public async Task AQuestionPane_SplitSideBySideFromAChildPane_NarrowsThatPanesView()
    {
        var tmux = new ScriptedTmux();
        var panes = Panes(tmux);
        var child = await panes.OpenAsync(Request(1), CancellationToken.None);
        tmux.List = () => TmuxResult.Success("%1 200 50\n");

        var question = await panes.OpenQuestionAsync(Question(1), CancellationToken.None);

        // %1 was 200 wide; the question pane took 80 and the border 1.
        Assert.Equal(["-h", "-t", "%1"], SplitFlags(tmux.Splits[1]));
        Assert.Equal(119, child.Pane!.View.Width);
        await panes.CloseQuestionAsync(question.Pane!, CancellationToken.None);
        await panes.CloseAllAsync(CancellationToken.None);
    }

    [Fact]
    public async Task NeitherTheFinishedSweepNorCloseAll_ClosesAQuestionPane_ItsCloseKillsItAndDeletesBothFiles()
    {
        var tmux = new ScriptedTmux();
        var panes = Panes(tmux);
        var child = await panes.OpenAsync(Request(1), CancellationToken.None);
        tmux.List = () => TmuxResult.Success("%1 100 60\n%2 100 60\n");
        var question = await panes.OpenQuestionAsync(Question(1), CancellationToken.None);
        child.Pane!.Finish("Agent 1: completed (0 tool calls)");

        // The next pane's sweep closes the finished child's pane only, and CloseAllAsync closes the rest of the feed panes.
        await panes.OpenAsync(Request(2), CancellationToken.None);
        await panes.CloseAllAsync(CancellationToken.None);

        Assert.Equal(["%1", "%3"], tmux.Commands.Where(c => c[0] == "kill-pane").Select(c => c[2]));
        Assert.True(File.Exists(Question(1).FeedPath));
        Assert.True(File.Exists(Question(1).InboxPath));

        var failures = await panes.CloseQuestionAsync(question.Pane!, CancellationToken.None);

        Assert.Empty(failures);
        Assert.Equal(["kill-pane", "-t", "%2"], tmux.Commands[^1]);
        Assert.False(File.Exists(Question(1).FeedPath));
        Assert.False(File.Exists(Question(1).InboxPath));

        // With the column empty again, the next pane opens it.
        await panes.OpenAsync(Request(3), CancellationToken.None);
        Assert.Equal(["-h", "-f", "-t", "%0"], SplitFlags(tmux.Splits[^1]));
        await panes.CloseAllAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AQuestionPaneWhoseSplitFails_OpensNoPane_AndLeavesNoFile()
    {
        var tmux = new FailingSplitTmux();
        var panes = Panes(tmux);

        var opening = await panes.OpenQuestionAsync(Question(1), CancellationToken.None);

        Assert.Null(opening.Pane);
        Assert.Equal(new TmuxFailure("split-window", "no space for new pane"), Assert.Single(opening.Failures));
        Assert.False(File.Exists(Question(1).FeedPath));
        Assert.False(File.Exists(Question(1).InboxPath));
    }

    private sealed class FailingSplitTmux : ITmuxRunner
    {
        public Task<TmuxResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
            Task.FromResult(arguments[0] == "split-window" ? TmuxResult.Failure("no space for new pane") : TmuxResult.Success());
    }

    [Fact]
    public async Task TenChildren_InA160By48Window_AllGetAPaneInTheRightHalf_AsTmuxLaysThemOut()
    {
        var window = new TmuxWindowFake(160, 48);
        var panes = Panes(window);
        await panes.OpenStatusAsync(new TmuxStatusRequest(Path.Combine(_root, "status-42.pane")), CancellationToken.None);
        await panes.OpenChatAsync(new TmuxChatRequest(Path.Combine(_root, "s.chat.pane"), Path.Combine(_root, "s.chat.inbox")), CancellationToken.None);

        var opened = new List<TmuxPane>();
        for (int child = 1; child <= 10; child++)
        {
            var opening = await panes.OpenAsync(Request(child), CancellationToken.None);
            Assert.NotNull(opening.Pane);
            Assert.Empty(opening.Failures);
            opened.Add(opening.Pane);
        }

        // What tmux 3.6 shows after the same commands: the main pane top left, the chat pane under it, the status strip
        // at the bottom of that half, and the ten sub-agent panes tiling the right half.
        var expected = new Dictionary<string, (int, int, int, int)>
        {
            ["%0"] = (0, 0, 80, 22), ["%2"] = (0, 23, 80, 22), ["%1"] = (0, 46, 80, 2),
            ["%3"] = (81, 0, 19, 12), ["%11"] = (101, 0, 19, 12), ["%7"] = (81, 13, 39, 11),
            ["%5"] = (121, 0, 19, 12), ["%12"] = (141, 0, 19, 12), ["%8"] = (121, 13, 39, 11),
            ["%4"] = (81, 25, 39, 11), ["%9"] = (81, 37, 39, 11), ["%6"] = (121, 25, 39, 11), ["%10"] = (121, 37, 39, 11)
        };
        Assert.Equal(expected.OrderBy(p => p.Key), window.Panes.OrderBy(p => p.Key));

        // A pane split side by side is narrower since: its lines are cut to the width it has now, not the one it opened with.
        Assert.All(opened, pane => Assert.Equal(window.Panes[pane.Id].W, pane.View.Width));
        Assert.Equal(19, opened[0].View.Width);
        await panes.CloseAllAsync(CancellationToken.None);
        await panes.CloseChatAsync(CancellationToken.None);
        await panes.CloseStatusAsync(CancellationToken.None);
    }

    [Fact]
    public async Task TheOldStackingLayout_RanOutOfSpace_WhichThisWindowReproduces()
    {
        // Each pane halving the one opened last: the window answers as tmux did once the panes got too small.
        var window = new TmuxWindowFake(160, 48);
        string target = "%0";
        int opened = 0;
        string? failure = null;
        for (int child = 1; child <= 10 && failure is null; child++)
        {
            var split = await window.RunAsync(["split-window", "-d", child == 1 ? "-h" : "-v", "-t", target, "-P", "-F", "#{pane_id} #{pane_width}", "--", "x"], CancellationToken.None);
            if (!split.Succeeded) failure = split.Error;
            else (target, opened) = (split.Output.Split(' ')[0], opened + 1);
        }

        Assert.Equal("no space for new pane", failure);
        Assert.True(opened < 10, $"{opened} panes opened");
    }

    // --- Through the REPL ---

    private sealed class Handler(Func<CancellationToken, Task<string>> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = await respond(cancellationToken);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + body + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private static string Text(string content) => JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content } } } }, TestJson.Options);

    private static string TenAgentCalls() => JsonSerializer.Serialize(new { choices = new[] { new { delta = new
    {
        tool_calls = Enumerable.Range(1, 10).Select(i => new
        {
            index = i - 1, id = "spawn-" + i, type = "function",
            function = new { name = "Agent", arguments = JsonSerializer.Serialize(new { description = "child " + i, prompt = "task " + i }, TestJson.Options) }
        }).ToArray()
    } } } }, TestJson.Options);

    [Fact]
    public async Task TenParallelAgentCalls_WithTheStatusAndChatPanes_EachChildGetsAPaneInTheRightHalf_AndTheStripKeepsTwoRows()
    {
        var allOpen = new TaskCompletionSource<IReadOnlyDictionary<string, (int X, int Y, int W, int H)>>(TaskCreationOptions.RunContinuationsAsynchronously);
        int titles = 0;
        TmuxWindowFake? window = null;
        window = new TmuxWindowFake(160, 48)
        {
            OnCommand = args =>
            {
                if (args[0] == "select-pane" && args[^1].StartsWith("Agent ", StringComparison.Ordinal) && Interlocked.Increment(ref titles) == 10)
                    allOpen.TrySetResult(window!.Panes);
            }
        };

        // The root asks for ten children in one batch, then answers; each child answers once all ten panes are open.
        int rootRequests = 0;
        var settings = new Settings(
            DefaultProfile: "parent",
            Profiles: [new("parent", Model: "parent-model", Endpoint: "https://example.com/v1", ApiKey: "key", PromptVariant: "glm")],
            Jev: new JevSettings(ApiKey: ""),
            Tmux: new TmuxSettings(Enabled: true, StatusPane: true));
        string sessions = Path.Combine(_root, "sessions");
        Directory.CreateDirectory(Path.Combine(_root, "project"));
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        int clients = 0;
        await using (var repl = await TestRepl.CreateAsync(Path.Combine(_root, "project"), settings, settings.ProfileNamed("parent"),
                         new ConsoleTerminal(new StringReader("delegate\n"), stdout, stderr, onExit: _ => { }, width: 200),
                         new ReplOptions
                         {
                             SessionClientFactory = (profile, ids) => new ChatCompletionsClient(new HttpClient(Interlocked.Increment(ref clients) == 1
                                 ? new Handler(_ => Task.FromResult(Interlocked.Increment(ref rootRequests) == 1 ? TenAgentCalls() : Text("all done")))
                                 : new Handler(async token =>
                                 {
                                     await allOpen.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
                                     return Text("child done");
                                 })), profile, sessionCallIds: ids, disposeHttpClient: true),
                             SessionFolder = sessions, ProfileName = "parent",
                             UserHomeOverride = Path.Combine(_root, "home"), XdgConfigHomeOverride = Path.Combine(_root, "config"),
                             ResolveExecutable = name => name == "tmux" ? "/usr/bin/tmux" : null,
                             TmuxRunner = window,
                             TmuxEnvironment = name => name switch { "TMUX" => "/tmp/tmux-1000/default,1,0", "TMUX_PANE" => "%0", _ => null }
                         }))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        var layout = await allOpen.Task.WaitAsync(TimeSpan.FromSeconds(1));
        var splits = window.Commands.Where(c => c[0] == "split-window").ToArray();
        string[] childPanes = [.. window.Commands.Where(c => c[0] == "select-pane" && c[^1].StartsWith("Agent ", StringComparison.Ordinal)).Select(c => c[2])];
        Assert.Equal(12, splits.Length);
        Assert.Equal(10, childPanes.Length);
        Assert.Equal(Enumerable.Range(1, 10).Select(i => $"Agent {i}: child {i}").Order(), window.Commands
            .Where(c => c[0] == "select-pane" && c[^1].StartsWith("Agent ", StringComparison.Ordinal)).Select(c => c[^1]).Order());

        // The status strip (%1, opened first) and the chat pane (%2) share the left half with the main pane.
        Assert.Equal((0, 0), (layout["%0"].X, layout["%0"].Y));
        Assert.Equal(0, layout["%2"].X);
        Assert.True(layout["%2"].Y > layout["%0"].Y);
        Assert.Equal((0, 2), (layout["%1"].X, layout["%1"].H));
        Assert.Equal(48, layout["%1"].Y + layout["%1"].H);
        Assert.All(childPanes, id => Assert.True(layout[id].X >= 81, $"{id} at {layout[id]}"));
        Assert.Equal(10, childPanes.Distinct().Count());

        string root = SessionFiles.IdOf(SessionFiles.Single(sessions));
        foreach (var log in Directory.GetFiles(sessions, "*.log.jsonl"))
            Assert.DoesNotContain("\"kind\":\"tmux\"", File.ReadAllText(log));
        Assert.Contains("all done", stdout.ToString());
        Assert.Equal(10, stderr.ToString().Split('\n').Count(l => l.StartsWith("Agent ", StringComparison.Ordinal) && l.EndsWith(": completed (0 tool calls)", StringComparison.Ordinal)));
        Assert.DoesNotContain(root + ".", stderr.ToString());
    }
}
