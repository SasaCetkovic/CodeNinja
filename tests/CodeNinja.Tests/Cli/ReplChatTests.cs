using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Providers;
using CodeNinja.Session;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The session chat through <see cref="TestRepl"/>, with a scripted provider per session and child: delivery between
/// siblings in tool results (and the jsonl <c>toolResult</c>), a child's mention reaching <c>main</c> in its
/// <c>Agent</c> result, the new child's note, a finished child's wake run and the root's wake turn before the prompt, a
/// fresh chat after <c>/clear</c>, the chat carried by <c>/handoff</c> and the automatic handoff, the chat restored by a
/// resume, a one-shot run that ends only after its wake runs, and an operator line from the chat pane's inbox preempting
/// a prompt read, whose draft comes back.
/// </summary>
public sealed class ReplChatTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private readonly string _root = ProjectTrust.Canonical(Directory.CreateTempSubdirectory("cn-chat-repl-").FullName);
    private readonly StringWriter _stdout = new() { NewLine = "\n" };
    private readonly StringWriter _stderr = new() { NewLine = "\n" };

    private string Project => Path.Combine(_root, "project");
    private string Home => Path.Combine(_root, "home");
    private string Sessions => Path.Combine(_root, "sessions");
    private string Chats => SessionChat.FolderFor(Project);

    public ReplChatTests()
    {
        Directory.CreateDirectory(Project);
        Directory.CreateDirectory(Home);
    }

    public void Dispose() => TestGit.DeleteTempTree(_root);

    private const string TooLongBody = "{\"error\":{\"message\":\"This model's maximum context length is 1000 tokens\"}}";

    /// <summary>A response that the provider rejects as too long (HTTP 400), for an automatic handoff.</summary>
    private const string Reject = "REJECT";

    private static Settings Settings(int maxWakeRuns = 10, bool? tmux = null, ChatSettings? chat = null, HookSettings? hooks = null) => new(
        DefaultProfile: "parent", Profiles: [
            new("parent", Model: "parent-model", Endpoint: "https://example.com/v1", ApiKey: "key", PromptVariant: "glm")
        ],
        // Hermetic: the default router is Jev; an empty key keeps it offline even when TYPESAFE_API_KEY is set.
        Jev: new JevSettings(ApiKey: ""),
        Tmux: tmux is null ? null : new TmuxSettings(tmux),
        Chat: chat ?? new ChatSettings(MaxWakeRuns: maxWakeRuns),
        Hooks: hooks);

    private async Task<Repl> CreateAsync(
        Handler[] handlers,
        ITerminal? terminal = null,
        JsonLinesOutput? jsonLines = null,
        Settings? settings = null,
        FakeTmux? tmux = null,
        AgentMode mode = AgentMode.Ask,
        IHookProcessExecutor? hooks = null,
        string? systemPrompt = null)
    {
        settings ??= Settings();
        var queue = new Queue<Handler>(handlers);
        return await TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("parent"),
            terminal ?? new OneShotTerminal(_stdout, _stderr, jsonLines: jsonLines),
            new ReplOptions
            {
                SessionClientFactory = (profile, ids) =>
                {
                    lock (queue) return new ChatCompletionsClient(new HttpClient(queue.Dequeue()), profile, sessionCallIds: ids, disposeHttpClient: true);
                },
                SessionFolder = Sessions, ProfileName = "parent", JsonLines = jsonLines, UserHomeOverride = Home, InitialMode = mode,
                HookExecutor = hooks, SystemPromptOverride = systemPrompt,
                XdgConfigHomeOverride = Path.Combine(_root, "config"),
                ResolveExecutable = name => tmux is not null && name == "tmux" ? "/usr/bin/tmux" : null,
                TmuxRunner = tmux,
                TmuxEnvironment = name => tmux is null ? null : name switch { "TMUX" => "/tmp/tmux-1/default,1,0", "TMUX_PANE" => "%0", _ => null }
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

        public bool Disposed { get; private set; }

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
            if (response == Reject)
            {
                return new(HttpStatusCode.BadRequest) { Content = new StringContent(TooLongBody, Encoding.UTF8, "application/json") };
            }

            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + response + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private static string Text(string content) => FakeChatSse.Text(content);

    private static string Call(string name, object arguments, string id) => FakeChatSse.ToolCall(name, arguments, id);

    private static string Batch(params (string Name, object Arguments, string Id)[] calls) => FakeChatSse.ToolCalls(calls);

    private static string Agent(string prompt = "independent task", string id = "spawn", string description = "inspect repository") =>
        Call("Agent", new { description, prompt }, id);

    private static string[] Contents(JsonElement request, string role) => request.GetProperty("messages").EnumerateArray()
        .Where(m => m.GetProperty("role").GetString() == role).Select(m => m.GetProperty("content").GetString() ?? "").ToArray();

    private static string LastUser(JsonElement request) => Contents(request, "user")[^1];

    private static (string Name, string Value)[] RequestSettings(JsonElement request) => request.EnumerateObject()
        .Where(p => p.Name != "messages").Select(p => (p.Name, p.Value.GetRawText())).ToArray();

    private static void AssertForkPrefix(JsonElement main, JsonElement fork)
    {
        Assert.Equal(RequestSettings(main), RequestSettings(fork));
        var messages = main.GetProperty("messages").EnumerateArray().Select(m => m.GetRawText()).ToArray();
        var forkMessages = fork.GetProperty("messages").EnumerateArray().Select(m => m.GetRawText()).ToArray();
        Assert.Equal(messages.Length + 1, forkMessages.Length);
        Assert.Equal(messages, forkMessages[..^1]);
    }

    private static string ToolResult(JsonElement request, string callId) => request.GetProperty("messages").EnumerateArray()
        .Single(m => m.GetProperty("role").GetString() == "tool" && m.GetProperty("tool_call_id").GetString() == callId)
        .GetProperty("content").GetString()!;

    private string ParentId => SessionFiles.IdOf(SessionFiles.Latest(Sessions));

    [Fact]
    public async Task ASiblingsPost_ReachesTheRunningSibling_AtTheEndOfItsNextToolResult_InTheJsonlToo_AndWakesNoOne()
    {
        File.WriteAllText(Path.Combine(Project, "notes.md"), "x");
        var bJoined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aPosted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? bResult = null;

        // Both children run concurrently, so each learns its role from its task. A posts once B runs; B's tool call
        // finishes after A's post.
        async Task<string> Child(int number, JsonElement request, CancellationToken token)
        {
            bool isA = Contents(request, "user")[0].EndsWith("TASK-A", StringComparison.Ordinal);
            switch (isA, number)
            {
                case (true, 1):
                    await bJoined.Task.WaitAsync(Wait, token);
                    // A mentions both siblings: its own id wakes nothing, the other's sets a wakeup.
                    return Call("ChatPost", new { text = "A to B", mentions = new[] { "agent-1", "@agent-2" } }, "post-a");
                case (true, _):
                    aPosted.TrySetResult();
                    return Text("A done");
                case (false, 1):
                    bJoined.TrySetResult();
                    await aPosted.Task.WaitAsync(Wait, token);
                    return Call("Glob", new { pattern = "*.md" }, "glob-b");
                default:
                    bResult = ToolResult(request, "glob-b");
                    return Text("B done");
            }
        }

        var parent = new Handler(Batch(("Agent", new { description = "a", prompt = "TASK-A" }, "spawn-a"), ("Agent", new { description = "b", prompt = "TASK-B" }, "spawn-b")),
            Text("root answer"));
        var jsonLines = new JsonLinesOutput(_stdout);
        await using (var repl = await CreateAsync([parent, new Handler(Child), new Handler(Child)], jsonLines: jsonLines))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        Assert.NotNull(bResult);
        Assert.Contains("notes.md", bResult);
        Assert.Contains("\n<cn-context kind=\"chat\">\nSession chat messages for agent-", bResult);
        Assert.Contains("\"text\":\"A to B\"", bResult);
        Assert.EndsWith("</cn-context>", bResult);
        var events = _stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement).ToList();
        var globResult = events.Single(e => e.GetProperty("type").GetString() == "toolResult" && e.GetProperty("id").GetString() == "glob-b");
        Assert.Contains("\"text\":\"A to B\"", globResult.GetProperty("result").GetString());
        var postResult = events.Single(e => e.GetProperty("type").GetString() == "toolResult" && e.GetProperty("id").GetString() == "post-a");
        Assert.Matches(@"^posted message #1 as agent-[12]; it is stored, not yet read\.$", postResult.GetProperty("result").GetString());
        // B read it at its boundary: no wake run followed its Agent run.
        Assert.DoesNotContain("woken by", _stderr.ToString());
        Assert.Equal(2, events.Count(e => e.GetProperty("type").GetString() == "subagentStart"));
        Assert.Equal("result", events[^1].GetProperty("type").GetString());
    }

    [Theory]
    [InlineData("Glob", false, false)]
    [InlineData("Glob, ChatPost", true, false)]
    [InlineData("Glob, ChatRead", false, true)]
    public async Task NamedChildChatHintsFollowItsToolGrantsOnJoinDeliveryAndWake(string tools, bool canPost, bool canRead)
    {
        var types = Directory.CreateDirectory(Path.Combine(Project, ".agents", "agents")).FullName;
        File.WriteAllText(Path.Combine(types, "limited.md"), $"---\nname: limited\ndescription: Limited tool grants\ntools: [{tools}]\n---\nInspect the repository.");
        File.WriteAllText(Path.Combine(Project, "notes.md"), "file content");
        var parent = new Handler(
            Call("ChatPost", new { text = "before joining" }, "history"),
            Call("Agent", new { description = "inspect", prompt = "independent task", subagent_type = "limited" }, "spawn"),
            Call("ChatPost", new { text = "routine update" }, "routine"),
            Call("ChatPost", new { text = "follow up", mentions = new[] { "agent-1" } }, "wake"),
            Text("root done"));
        var child = new Handler(Text("ready"), Call("Glob", new { pattern = "*.md" }, "glob"), Text("child done"));
        await using (var repl = await CreateAsync([parent, child], settings: Settings(chat: new ChatSettings(MaxDeliveryMessages: 1))))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        var task = LastUser(child.Requests[0]);
        Assert.Contains("agent-1 (you, running): inspect", task);
        Assert.Contains("The session chat holds 1 earlier message", task);
        Assert.Equal(canPost, task.Contains("Answer with ChatPost", StringComparison.Ordinal));
        Assert.Equal(canRead, task.Contains("ChatRead returns them", StringComparison.Ordinal));
        Assert.Equal(canPost || canRead, task.Contains(ReviewWorkflowTag, StringComparison.Ordinal));
        Assert.Equal(canPost, task.Contains("issue_action=ready", StringComparison.Ordinal));
        Assert.Equal(canRead, task.Contains("ChatRead {\"issues\":\"open\"}", StringComparison.Ordinal));

        var wake = LastUser(child.Requests[1]);
        Assert.DoesNotContain(ReviewWorkflowTag, wake, StringComparison.Ordinal);
        Assert.Contains("routine update", wake);
        Assert.Contains("1 more unread", wake);
        Assert.Equal(canRead, wake.Contains("call ChatRead with after_id 2", StringComparison.Ordinal));
        Assert.Equal(canPost, wake.Contains("Answer with ChatPost", StringComparison.Ordinal));
        Assert.Equal(canPost, wake.EndsWith(Repl.WakePrompt, StringComparison.Ordinal));
        Assert.Contains("You were mentioned in the session chat.", wake);

        var delivery = ToolResult(child.Requests[2], "glob");
        Assert.Contains("follow up", delivery);
        Assert.DoesNotContain(ReviewWorkflowTag, delivery, StringComparison.Ordinal);
        Assert.Equal(canPost, delivery.Contains("Answer with ChatPost", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeliveredMentionAndUnrelatedUnreadPostDoNotSpendAChildWake()
    {
        using var chat = new SessionChat(Chats, "test", new SessionChatLimits(1000, 100, 1));
        var room = new ChatRoom(chat, 1, CancellationToken.None);
        var wakes = new List<long>();
        chat.AddMember("agent-1", "reviewer");
        room.Scheduler.AddChild("agent-1", (id, _) =>
        {
            wakes.Add(id);
            return Task.CompletedTask;
        });

        room.Post("main", "check this", ["agent-1"]);
        room.Post("main", "ordinary update", null);
        Assert.Contains("check this", room.TakeDeliveryBlock("agent-1"));
        room.Scheduler.EndRun("agent-1");
        await room.Scheduler.WaitForChildWakesAsync().WaitAsync(Wait);
        Assert.Empty(wakes);
        Assert.Contains("ordinary update", room.TakeDeliveryBlock("agent-1"));

        // The next explicit mention still has the window's one wake slot.
        room.Post("main", "another question", ["agent-1"]);
        await room.Scheduler.WaitForChildWakesAsync().WaitAsync(Wait);
        Assert.Equal([3L], wakes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InteractiveFirstDeliveryWithARacingPostUsesOneBoundedRoster(bool hasEarlierPost)
    {
        using var chat = new SessionChat(Chats, "test", new SessionChatLimits(1000, 100, 1));
        var room = new ChatRoom(chat, 0, CancellationToken.None);
        var longDescription = new string('x', 500);
        for (var i = 1; i <= 12; i++) chat.AddMember($"agent-{i}", longDescription);
        if (hasEarlierPost) Assert.NotNull(chat.Post("main", "older message", mentions: null).Message);
        var earlier = chat.AddMember("agent-13", "new child");
        Assert.NotNull(chat.Post("main", "arrived after join", mentions: null).Message);

        var block = room.TakeInitialDeliveryBlock("agent-13", earlier);
        var roster = Assert.Single(block.Split('\n'), line => line.StartsWith("Agents: ", StringComparison.Ordinal));
        Assert.Contains("agent-13 (you, idle): new child", roster);
        Assert.Contains("2 more agents; see ChatRead for the full roster", roster);
        Assert.DoesNotContain("agent-12 (", roster);
        Assert.DoesNotContain(longDescription, roster);
        Assert.Contains(hasEarlierPost ? "1 earlier message; ChatRead returns them" : "0 earlier messages", block);
        Assert.DoesNotContain("older message", block);
        Assert.Contains("arrived after join", block);
        Assert.Null(room.TakeDeliveryBlock("agent-13"));
    }

    private static string PostedThen(TaskCompletionSource posted, string answer)
    {
        posted.TrySetResult();
        return answer;
    }

    [Fact]
    public async Task ANewChild_GetsTheJoinNote_ReadsTheEarlierMessages_AndItsMentionReachesMainInTheAgentResult()
    {
        var parent = new Handler(
            Call("ChatPost", new { text = "first note" }, "p1"),
            Call("ChatPost", new { text = "second note" }, "p2"),
            Agent(),
            Text("root answer"));
        var child = new Handler(Call("ChatRead", new { }, "read"), Call("ChatPost", new { text = "for main", mentions = new[] { "main" } }, "post"),
            Text("child answer"));
        await using (var repl = await CreateAsync([parent, child]))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        string task = LastUser(child.Requests[0]);
        Assert.Contains("<cn-context kind=\"chat\">\nSession chat messages for agent-1,", task);
        Assert.Contains("Agents: main (running), agent-1 (you, running): inspect repository", task);
        Assert.Contains("You are agent-1. The session chat holds 2 earlier messages; ChatRead returns them.", task);
        Assert.EndsWith("independent task", task);

        string read = ToolResult(child.Requests[1], "read");
        Assert.StartsWith("Agents: main (running), agent-1 (you, running): inspect repository\n{\"id\":1,", read);
        Assert.Contains("\"text\":\"first note\"", read);
        Assert.Contains("\"text\":\"second note\"", read);

        string agentResult = ToolResult(parent.Requests[3], "spawn");
        Assert.StartsWith("child answer\n<cn-context kind=\"chat\">\nSession chat messages for main,", agentResult);
        Assert.Contains("\"sender\":\"agent-1\",\"mentions\":[\"main\"],\"text\":\"for main\"", agentResult);
        // A one-shot run never wakes the root.
        Assert.DoesNotContain("chat: main woken", _stderr.ToString());

        var lines = SessionFiles.Lines(SessionChat.PathFor(Chats, ParentId));
        Assert.Equal(["header", "msg", "msg", "lifecycle", "msg", "lifecycle", "cursor"], lines.Select(l => l.GetProperty("t").GetString()));
        Assert.Equal("*\n", File.ReadAllText(Path.Combine(Chats, ".gitignore")));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("1.0")]
    [InlineData("1e0")]
    public async Task ChatTools_ResolveWireNumber(string number)
    {
        var parent = new Handler(Agent(), Call("ChatPost", JsonElement.Parse("{\"text\":\"done\",\"resolves\":" + number + "}"), "resolve"), Text("done"));
        var child = new Handler(Call("ChatPost", new { text = "docs", request = true }, "request"), Text("done"));
        await using var repl = await CreateAsync([parent, child], settings: Settings(maxWakeRuns: 0));
        Assert.Equal(0, await repl.RunOneShotAsync("go"));
        Assert.StartsWith("posted message #2", ToolResult(parent.Requests[2], "resolve"));
    }

    [Fact]
    public async Task MainChatPost_DistinguishesStoredMessagesFromFileClaimsAndRejectedPosts()
    {
        var parent = new Handler(
            Call("ChatPost", new { text = "starting" }, "start"),
            Call("ChatPost", new { file_action = "claim", path = "README.md" }, "claim"),
            Call("ChatPost", new { integration = "passed" }, "empty"),
            Call("ChatPost", new { text = "not sent", mentions = new[] { "agent-9" } }, "unknown"),
            Call("ChatPost", new { text = "build passed\n12 tests passed", integration = "passed" }, "report"),
            Text("done"));
        var tmux = new FakeTmux();
        using var input = new GatedInput("go");
        var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 120);
        string feed;
        await using (var repl = await CreateAsync([parent], terminal, settings: Settings(tmux: true), tmux: tmux))
        {
            var running = Task.Run(() => repl.RunAsync());
            var split = await tmux.ChatSplit().WaitAsync(Wait);
            await input.Reading(2).WaitAsync(Wait);
            feed = ReadShared(split[Array.IndexOf(split, "tmux-chat") + 1]);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Matches(@"^#1 \d\d:\d\d:\d\d main: starting\n#2 \d\d:\d\d:\d\d main: build passed\n  12 tests passed\n$", feed.ReplaceLineEndings("\n"));
        var lines = SessionFiles.Lines(SessionChat.PathFor(Chats, ParentId));
        Assert.Equal(["header", "msg", "msg", "integration"], lines.Select(l => l.GetProperty("t").GetString()));
        Assert.Equal(2, lines[^1].GetProperty("id").GetInt64());

        var activity = _stdout.ToString();
        Assert.Contains("ChatPost starting\n  posted message #1 as main", activity);
        Assert.Contains("ChatPost [no message] claim README.md", activity);
        Assert.Contains("ChatPost integration=passed [empty text]\n  error: the message text is empty", activity);
        Assert.Contains("ChatPost @agent-9 not sent\n  error: unknown mention", activity);
        Assert.Contains("ChatPost integration=passed build passed\n  posted message #2 as main", activity);
    }

    [Fact]
    public async Task ChatTools_CoordinateAFileAndTrackAnExplicitDependencyUntilMainReportsTheOutcome()
    {
        var parent = new Handler(Agent(),
            Call("ChatRead", new { requests_only = true }, "open"),
            Call("ChatPost", new { file_action = "release", path = "README.md" }, "release"),
            Call("ChatPost", new { text = "README updated; all 230 tests passed", resolves = 1, integration = "passed" }, "report"),
            Call("ChatRead", new { requests_only = true }, "closed"), Text("done"));
        var child = new Handler(
            Call("ChatPost", new { file_action = "claim", path = "README.md" }, "claim"),
            Call("ChatPost", new { file_action = "transfer", path = "README.md", to = "main" }, "transfer"),
            Call("ChatPost", new { text = "Update README for the architecture test", request = true }, "request"),
            Call("ChatPost", new { text = "status", mentions = new[] { "main" } }, "status"),
            Call("ChatPost", new { text = "failed", integration = "failed" }, "forged"), Text("child done"));
        await using (var repl = await CreateAsync([parent, child], settings: Settings(maxWakeRuns: 0)))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        Assert.StartsWith("claimed", ToolResult(child.Requests[1], "claim"));
        Assert.StartsWith("transferred", ToolResult(child.Requests[2], "transfer"));
        Assert.Contains("only main", ToolResult(child.Requests[5], "forged"));
        Assert.Contains("Open requests for main: #1.", ToolResult(parent.Requests[1], "spawn"));
        var open = ToolResult(parent.Requests[2], "open");
        Assert.Contains("\"README.md\":\"main\"", open);
        Assert.Contains("\"mentions\":[\"main\"],\"text\":\"Update README for the architecture test\",\"request\":true", open);
        Assert.DoesNotContain("status", open);
        Assert.StartsWith("released", ToolResult(parent.Requests[3], "release"));
        var closed = ToolResult(parent.Requests[5], "closed");
        Assert.DoesNotContain("File claims", closed);
        Assert.Contains("No open requests", closed);
        var lines = SessionFiles.Lines(SessionChat.PathFor(Chats, ParentId));
        var report = Assert.Single(lines, l => l.GetProperty("t").GetString() == "integration");
        Assert.Equal(3, report.GetProperty("id").GetInt64());
        Assert.Equal("passed", report.GetProperty("result").GetString());
    }

    [Fact]
    public async Task ChatTools_OpenRequestsRemindMainOnLaterTurnsAndAfterResumeAndHandoffUntilResolved()
    {
        var parent = new Handler(Agent(), Text("delegated"));
        var child = new Handler(Call("ChatPost", new { text = "Update README", request = true }, "request"), Text("done"));
        await using (var first = await CreateAsync([parent, child]))
        {
            Assert.Equal(0, await first.RunOneShotAsync("delegate"));
        }
        Assert.Contains("Update README", ToolResult(parent.Requests[1], "spawn"));

        var resumed = new Handler(Call("ChatRead", new { requests_only = true }, "open"), Text("pending"), Text("still pending"), Text("## Notes\ncontinue"));
        var fresh = new Handler(Call("ChatRead", new { requests_only = true }, "carried"),
            Call("ChatPost", new { text = "README updated", resolves = 1 }, "resolve"), Text("done"), Text("all clear"));
        var input = new StringReader($"/resume {ParentId}\nstatus\ncheck again\n/handoff\ny\nfinish\nverify\n");
        var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([new Handler(), resumed, fresh], terminal))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        // The Agent result already advanced main's cursor. Only the reminder, not the message, should recur.
        foreach (var request in new[] { resumed.Requests[0], resumed.Requests[2], fresh.Requests[0] })
        {
            Assert.Contains("Open requests for main: #1.", LastUser(request));
            Assert.DoesNotContain("Update README", LastUser(request));
        }
        Assert.Contains("Update README", ToolResult(resumed.Requests[1], "open"));
        Assert.Contains("Update README", ToolResult(fresh.Requests[1], "carried"));
        Assert.StartsWith("posted message #2", ToolResult(fresh.Requests[2], "resolve"));
        Assert.EndsWith("verify", LastUser(fresh.Requests[3]));
        Assert.DoesNotContain("Open requests", LastUser(fresh.Requests[3]));
    }

    [Fact]
    public async Task ChatTools_ASideReplyLeavesTheRequestOpenAndWakesNeitherParticipant()
    {
        var parent = new Handler(Agent(), Text("agent-1: use port 8080"), Text("delegated"),
            Call("ChatRead", new { requests_only = true }, "open"), Text("pending"));
        var child = new Handler(async (number, _, _) =>
        {
            if (number == 1) return Call("ChatPost", new { text = "Which port?", request = true }, "ask");
            // Finish without reading the reply. Its attribution must not schedule another child run.
            await Until(() => ReadShared(SessionChat.PathFor(Chats, ParentId)).Contains("use port 8080", StringComparison.Ordinal));
            return Text("child done");
        });
        // Main gets the request in its Agent result but the side reply stays unread until the next typed prompt.
        var settings = Settings(chat: new ChatSettings(MaxDeliveryMessages: 1));
        var terminal = new ConsoleTerminal(new StringReader("delegate\nstatus\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([parent, child], terminal, settings: settings))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        Assert.Equal(2, child.Requests.Length);
        Assert.Equal(5, parent.Requests.Length);
        AssertForkPrefix(parent.Requests[0], parent.Requests[1]);
        Assert.Contains("\"request\":true", LastUser(parent.Requests[1]));
        Assert.Contains("Which port?", ToolResult(parent.Requests[2], "spawn"));
        var status = LastUser(parent.Requests[3]);
        Assert.EndsWith("status", status);
        Assert.Contains("\"mentions\":[\"agent-1\"]", status);
        Assert.Contains("use port 8080", status);
        Assert.Contains("\"replyToIds\":[1]", status);
        Assert.Contains("Open requests for main: #1.", status);
        Assert.Contains("Which port?", ToolResult(parent.Requests[4], "open"));
    }

    [Fact]
    public async Task AMentionDuringDelegation_GetsASideReplyBeforeTheAgentReturns_AndMainSeesBoth()
    {
        var sawUpdates = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parent = new Handler((number, _, _) => Task.FromResult(number switch
        {
            1 => Agent(),
            2 => PostedThen(sawUpdates, Text("NO_REPLY")),
            3 => Text("agent-1: use port 8080"),
            _ => Text("root done")
        }));
        var child = new Handler(async (number, _, token) =>
        {
            switch (number)
            {
                case 1:
                    return Batch(("ChatPost", new { text = "Started", mentions = new[] { "main" } }, "start"),
                        ("ChatPost", new { text = "Found the server", mentions = new[] { "main" } }, "update"));
                case 2:
                    await sawUpdates.Task.WaitAsync(Wait, token);
                    return Call("ChatPost", new { text = "Which port?", mentions = new[] { "@main" } }, "ask");
                case 3:
                    // The parent cannot resume its turn until this child finishes.
                    await Until(() => ReadShared(SessionChat.PathFor(Chats, ParentId)).Contains("use port 8080", StringComparison.Ordinal));
                    return Call("Glob", new { pattern = "*.md" }, "check");
                default:
                    return Text("child done");
            }
        });
        var terminal = new ConsoleTerminal(new StringReader("delegate\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([parent, child], terminal, settings: Settings(maxWakeRuns: 2)))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        Assert.Equal(4, parent.Requests.Length);
        AssertForkPrefix(parent.Requests[0], parent.Requests[1]);
        AssertForkPrefix(parent.Requests[0], parent.Requests[2]);
        Assert.Contains("Started", LastUser(parent.Requests[1]));
        Assert.Contains("Found the server", LastUser(parent.Requests[1]));
        Assert.Contains("Which port?", LastUser(parent.Requests[2]));
        Assert.Contains("use port 8080", ToolResult(child.Requests[3], "check"));
        var result = ToolResult(parent.Requests[3], "spawn");
        Assert.DoesNotContain("NO_REPLY", result);
        Assert.Contains("Which port?", result);
        Assert.Contains("use port 8080", result);
        Assert.Contains("Use ChatPost to answer outstanding questions", result);
        Assert.DoesNotContain("chat: main woken", _stderr.ToString());
    }

    [Fact]
    public async Task FinishingTheLastAsker_CancelsItsForkBeforeMainCanWaitOnAnotherQuestion()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parent = new Handler(async (number, _, token) =>
        {
            if (number == 1) return Agent();
            if (number == 2)
            {
                started.SetResult();
                using var watched = token.Register(() => canceled.TrySetResult());
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            // The token must be canceled by EndAgentRun, not by disposing the REPL.
            await canceled.Task.WaitAsync(Wait, token);
            return Text("done");
        });
        var child = new Handler(async (number, _, token) =>
        {
            if (number == 1) return Call("ChatPost", new { text = "Port?", mentions = new[] { "main" } }, "ask");
            await started.Task.WaitAsync(Wait, token);
            return Text("found it");
        });
        var terminal = new ConsoleTerminal(new StringReader("delegate\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using var repl = await CreateAsync([parent, child], terminal);
        Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        Assert.True(canceled.Task.IsCompletedSuccessfully);
        Assert.Equal(3, parent.Requests.Length);
        Assert.Contains("Port?", ToolResult(parent.Requests[2], "spawn"));
        Assert.DoesNotContain("chat: main woken", _stderr.ToString());
    }

    [Theory]
    [InlineData(true, 10)]
    [InlineData(false, 0)]
    public async Task DisabledMainForks_LeaveMentionsForNormalDelivery(bool oneShot, int budget)
    {
        var parent = new Handler(Agent(), Text("done"));
        var child = new Handler(async (number, _, token) =>
        {
            if (number == 1) return Call("ChatPost", new { text = "Port?", mentions = new[] { "main" } }, "ask");
            await Task.Delay(TimeSpan.FromMilliseconds(1300), token); // Stay active past the batching window.
            return Text("child done");
        });
        var terminal = oneShot ? null : new ConsoleTerminal(new StringReader("delegate\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using var repl = await CreateAsync([parent, child], terminal, settings: Settings(maxWakeRuns: budget));
        Assert.Equal(0, await (oneShot ? repl.RunOneShotAsync("delegate") : repl.RunAsync()).WaitAsync(Wait));
        Assert.Equal(2, parent.Requests.Length);
        Assert.Contains("Port?", ToolResult(parent.Requests[1], "spawn"));
        Assert.DoesNotContain("wake budget used up", _stderr.ToString());
    }

    [Fact]
    public async Task AgentBatch_OnlyTargetsChildrenStillRunning_WhenAnotherChildHasAlreadyFinished()
    {
        var firstPosted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parent = new Handler(Batch(("Agent", new { description = "server", prompt = "SERVER" }, "server"),
            ("Agent", new { description = "db", prompt = "DB" }, "db")), Text("port is 8080"), Text("done"));
        async Task<string> Child(int number, JsonElement request, CancellationToken token)
        {
            var server = Contents(request, "user")[0].EndsWith("SERVER", StringComparison.Ordinal);
            if (number == 1)
            {
                if (!server) await firstPosted.Task.WaitAsync(Wait, token);
                return Call("ChatPost", new { text = server ? "Which port?" : "Which table?", mentions = new[] { "main" } }, "ask");
            }
            if (server)
            {
                firstPosted.SetResult();
                await Until(() => ReadShared(SessionChat.PathFor(Chats, ParentId)).Contains("port is 8080", StringComparison.Ordinal));
            }
            return Text("done");
        }
        var terminal = new ConsoleTerminal(new StringReader("delegate\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using var repl = await CreateAsync([parent, new Handler(Child), new Handler(Child)], terminal);
        Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        Assert.Equal(3, parent.Requests.Length);
        var prompt = LastUser(parent.Requests[1]);
        Assert.Contains("Which table?", prompt); // Still part of history, not a question to answer.
        Assert.Contains("Agents mentioned you in #1 while", prompt);
        var lines = SessionFiles.Lines(SessionChat.PathFor(Chats, ParentId));
        var reply = Assert.Single(lines, line => line.TryGetProperty("agentReply", out _));
        var asker = lines.Single(line => line.TryGetProperty("text", out var text) && text.GetString() == "Which port?");
        Assert.Equal([asker.GetProperty("sender").GetString()], reply.GetProperty("mentions").EnumerateArray().Select(i => i.GetString()));
        Assert.Equal([1L], reply.GetProperty("replyToIds").EnumerateArray().Select(i => i.GetInt64()));
    }

    [Fact]
    public async Task OperatorPostDuringAgentBatch_GetsItsOwnReply_AndResetsTheBudget()
    {
        var tmux = new FakeTmux();
        var parent = new Handler(Agent(), Text("first answer"), Text("second answer"), Text("operator answer"), Text("done"));
        var child = new Handler(async (number, _, token) =>
        {
            var split = await tmux.ChatSplit().WaitAsync(Wait, token);
            var feed = split[Array.IndexOf(split, "tmux-chat") + 1];
            var inbox = split[Array.IndexOf(split, "tmux-chat") + 2];
            switch (number)
            {
                case 1:
                    return Call("ChatPost", new { text = "First?", mentions = new[] { "main" } }, "first");
                case 2:
                    await Until(() => ReadShared(feed).Contains("first answer", StringComparison.Ordinal));
                    return Call("ChatPost", new { text = "Over budget?", mentions = new[] { "main" } }, "over");
                case 3:
                    await Until(() => _stderr.ToString().Contains("wake budget used up", StringComparison.Ordinal));
                    return Call("ChatPost", new { text = "Second?", mentions = new[] { "main" } }, "second");
                default:
                    File.AppendAllText(inbox, "@main status?\n");
                    await Until(() => ReadShared(feed).Contains("operator answer", StringComparison.Ordinal));
                    return Text("child done");
            }
        });
        var terminal = new ConsoleTerminal(new StringReader("delegate\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using var repl = await CreateAsync([parent, child], terminal, settings: Settings(maxWakeRuns: 1, tmux: true), tmux: tmux);
        Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        Assert.Equal(5, parent.Requests.Length);
        Assert.Contains("Second?", LastUser(parent.Requests[2]));
        Assert.DoesNotContain("@main status?", LastUser(parent.Requests[2]));
        Assert.Contains("@main status?", LastUser(parent.Requests[3]));
        Assert.Contains("Over budget?", ToolResult(parent.Requests[4], "spawn"));
        Assert.Single(_stderr.ToString().Split('\n'), line => line.Contains("wake budget used up", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CtrlC_CancelsAnActiveAgentFork_WithoutAPostOrAnExtraWake()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parent = new Handler(async (number, _, token) =>
        {
            if (number == 1) return Agent();
            using var registration = token.Register(() => canceled.TrySetResult());
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Text("late reply");
        });
        var child = new Handler(async (number, _, token) =>
        {
            if (number == 1) return Call("ChatPost", new { text = "Port?", mentions = new[] { "main" } }, "ask");
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Text("done");
        });
        var exits = new List<int>();
        var terminal = new ConsoleTerminal(new StringReader("delegate\n"), _stdout, _stderr, onExit: exits.Add, width: 200);
        await using var repl = await CreateAsync([parent, child], terminal);
        var running = repl.RunAsync();
        await entered.Task.WaitAsync(Wait);
        terminal.HandleCancelKey();
        await canceled.Task.WaitAsync(Wait);
        Assert.Equal(0, await running.WaitAsync(Wait));
        Assert.Empty(exits);
        Assert.Equal(2, parent.Requests.Length);
        Assert.DoesNotContain("late reply", ReadShared(SessionChat.PathFor(Chats, ParentId)));
        terminal.HandleCancelKey();
        Assert.Equal([1], exits);
    }

    [Fact]
    public async Task AFinishedChild_IsWokenByAMention_RepliesWithChatPost_AndTheRootIsWokenBeforeThePrompt()
    {
        var rootServed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parent = new Handler((number, _, _) => Task.FromResult(number switch
        {
            1 => Agent(),
            2 => Text("root 1"),
            3 => Call("ChatPost", new { text = "please check", mentions = new[] { "@agent-1" } }, "ping"),
            4 => PostedThen(rootServed, Text("root 2")),
            _ => Text("root woke")
        }));
        var child = new Handler(async (number, _, token) => number switch
        {
            1 => Text("child done"),
            2 => await rootServed.Task.WaitAsync(Wait, token).ContinueWith(_ => Call("ChatPost", new { text = "done checking", mentions = new[] { "main" } }, "reply"), token),
            _ => Text("child wake done")
        });

        var terminal = new ConsoleTerminal(new StringReader("delegate\nping it\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([parent, child], terminal))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        string id = ParentId;
        string stderr = _stderr.ToString();
        Assert.Contains("Agent 1: woken by chat message #1 (profile 'parent')", stderr);
        Assert.Contains("Agent 1: completed (1 tool call)", stderr);
        Assert.Contains("chat: main woken by message #2 from agent-1", stderr);
        Assert.True(stderr.IndexOf("woken by chat message #1", StringComparison.Ordinal) < stderr.IndexOf("chat: main woken", StringComparison.Ordinal));

        Assert.Equal(3, child.Requests.Length);
        string wake = LastUser(child.Requests[1]);
        Assert.StartsWith("<cn-context kind=\"chat\">\nSession chat messages for agent-1,", wake);
        Assert.Contains("\"sender\":\"main\",\"mentions\":[\"agent-1\"],\"text\":\"please check\"", wake);
        Assert.EndsWith("</cn-context>\n" + Repl.WakePrompt, wake);
        // The wake run is a turn on the child's own session file.
        Assert.Contains(SessionFiles.Transcript(Path.Combine(Sessions, id + ".1.jsonl")), m => m.Text.EndsWith(Repl.WakePrompt, StringComparison.Ordinal));

        Assert.Equal(5, parent.Requests.Length);
        string rootWake = LastUser(parent.Requests[4]);
        Assert.Contains("\"sender\":\"agent-1\",\"mentions\":[\"main\"],\"text\":\"done checking\"", rootWake);
        Assert.EndsWith(Repl.WakePrompt, rootWake);
        Assert.Contains("root woke", _stdout.ToString());
        Assert.Equal("posted message #1 as main; it is stored, not yet read.", ToolResult(parent.Requests[3], "ping"));

        var log = SessionFiles.Lines(Path.Combine(Sessions, id + ".log.jsonl")).Where(l => l.GetProperty("kind").GetString() == "chat").ToList();
        Assert.Contains(log, l => l.GetProperty("event").GetString() == "wake" && l.GetProperty("agent").GetString() == "agent-1" && l.GetProperty("messageId").GetInt64() == 1);
        Assert.Contains(log, l => l.GetProperty("event").GetString() == "wake" && l.GetProperty("agent").GetString() == "main" && l.GetProperty("messageId").GetInt64() == 2);

        // The child lived until the session ended.
        Assert.True(child.Disposed);
    }

    [Fact]
    public async Task TheWakeBudget_StopsAgentsThatKeepMentioningEachOther_WithOneLine()
    {
        var rootDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parent = new Handler((number, _, _) => Task.FromResult(number switch
        {
            1 => Agent(),
            2 => Call("ChatPost", new { text = "go", mentions = new[] { "agent-1" } }, "go"),
            _ => PostedThen(rootDone, Text("root done"))
        }));
        // The child's wake run, the window's one, mentions main back once the root's turn has answered.
        var child = new Handler(async (number, _, token) => number switch
        {
            1 => Text("child done"),
            2 => await rootDone.Task.WaitAsync(Wait, token).ContinueWith(_ => Call("ChatPost", new { text = "back to main", mentions = new[] { "main" } }, "back"), token),
            _ => Text("child replied")
        });

        var terminal = new ConsoleTerminal(new StringReader("start\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([parent, child], terminal, settings: Settings(maxWakeRuns: 1)))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        string stderr = _stderr.ToString();
        Assert.Single(stderr.Split('\n'), l => l.Contains("woken by chat message", StringComparison.Ordinal));
        Assert.DoesNotContain("chat: main woken", stderr);
        Assert.Single(stderr.Split('\n'), l => l == "chat: wake budget used up (chat.maxWakeRuns = 1); mentions wake no agent until the next prompt or operator post");
        var log = SessionFiles.Lines(Path.Combine(Sessions, ParentId + ".log.jsonl")).Where(l => l.GetProperty("kind").GetString() == "chat");
        Assert.Contains(log, l => l.GetProperty("event").GetString() == "wakeBudget" && l.GetProperty("agent").GetString() == "main");
    }

    [Theory]
    [InlineData("/clear")]
    [InlineData("/resume")]
    [InlineData("/handoff")]
    public async Task ChatTools_FileClaimsExpireWhenTheLiveChatCloses(string command)
    {
        var claim = new { file_action = "claim", path = "README.md" };
        if (command == "/resume")
        {
            // Neither the saved session's own claims nor those of the session it replaces should survive.
            var saved = new Handler(Call("ChatPost", claim, "saved"), Text("done"));
            await using var first = await CreateAsync([saved]);
            Assert.Equal(0, await first.RunOneShotAsync("reserve"));
            Assert.StartsWith("claimed", ToolResult(saved.Requests[1], "saved"));
            command += " " + ParentId;
        }
        else if (command == "/handoff")
        {
            command += "\ny";
        }

        var parent = new Handler(Agent(), Call("ChatRead", new { }, "before"), Text("delegated"), Text("## Notes\ncontinue"));
        var child = new Handler(Call("ChatPost", claim, "reserve"), Call("ChatPost", new { text = "working" }, "post"), Text("done"));
        var fresh = new Handler(Call("ChatRead", new { }, "after"), Call("ChatPost", claim, "take"), Text("done"));
        var terminal = new ConsoleTerminal(new StringReader($"delegate\n{command}\ncheck\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([parent, child, fresh], terminal))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        Assert.Contains("\"README.md\":\"agent-1\"", ToolResult(parent.Requests[2], "before"));
        var after = ToolResult(fresh.Requests[1], "after");
        Assert.StartsWith("Agents: main", after);
        Assert.DoesNotContain("README.md", after);
        Assert.StartsWith("claimed", ToolResult(fresh.Requests[2], "take"));
    }

    [Fact]
    public async Task Clear_StartsAFreshChat_WithNoFileUntilAPost_AndDisposesTheOldChildren()
    {
        var parent = new Handler(Call("ChatPost", new { text = "before" }, "p1"), Text("ok"), Agent(), Text("ok 2"));
        var child = new Handler(Text("child answer"));
        var fresh = new Handler(Call("ChatRead", new { }, "read"), Text("read done"));
        var terminal = new ConsoleTerminal(new StringReader("post\ndelegate\n/clear\nread it\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        string oldId;
        bool childDisposedBeforeTheEnd;
        await using (var repl = await CreateAsync([parent, child, fresh], terminal))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
            childDisposedBeforeTheEnd = child.Disposed;
            oldId = SessionFiles.All(Sessions).Select(SessionFiles.IdOf).Order(StringComparer.Ordinal).First();
        }

        Assert.True(childDisposedBeforeTheEnd);
        string read = ToolResult(fresh.Requests[1], "read");
        Assert.Equal("Agents: main (you, running)\nThe session chat has no messages yet.", read);
        Assert.DoesNotContain("You are main.", LastUser(fresh.Requests[0]));
        string freshId = SessionFiles.All(Sessions).Select(SessionFiles.IdOf).Single(id => id != oldId);
        Assert.False(File.Exists(SessionChat.PathFor(Chats, freshId)));
        Assert.True(File.Exists(SessionChat.PathFor(Chats, oldId)));
    }

    [Fact]
    public async Task Handoff_CarriesTheChat_IntoTheFreshSessionsOwnFile_NumbersNewChildrenAboveIt_AndLeavesTheOldFileAsItWas()
    {
        var parent = new Handler(Call("ChatPost", new { text = "before" }, "p1"), Text("ok"), Agent(), Text("ok 2"), Text("## Notes\nnothing"));
        var child = new Handler(Call("ChatPost", new { text = "child note" }, "cp"), Text("child answer"));
        var fresh = new Handler(Call("ChatRead", new { }, "read"), Call("ChatPost", new { text = "after" }, "after"), Agent(id: "spawn-2"), Text("fresh done"));
        var freshChild = new Handler(Text("child 2 answer"));
        var cleared = new Handler(Call("ChatRead", new { }, "read-cleared"), Text("cleared done"));
        string? oldId = null;
        string? freshId = null;
        byte[]? oldBytes = null;
        var freshFileAtSwitch = false;
        var childReleasedAtSwitch = false;
        var input = new ScriptedInput(["post", "delegate", "/handoff", "y", "read it", "/clear", "read again"], line =>
        {
            if (line == "/handoff")
            {
                oldId = SessionFiles.IdOf(SessionFiles.Single(Sessions));
                oldBytes = ReadBytesShared(SessionChat.PathFor(Chats, oldId));
            }
            else if (line == "read it")
            {
                freshId = SessionFiles.All(Sessions).Select(SessionFiles.IdOf).Single(id => id != oldId);
                freshFileAtSwitch = File.Exists(SessionChat.PathFor(Chats, freshId));
                childReleasedAtSwitch = child.Disposed;
            }
        });
        var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([parent, child, fresh, freshChild, cleared], terminal))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        Assert.NotNull(oldId);
        Assert.NotNull(freshId);
        Assert.True(freshFileAtSwitch);
        Assert.True(childReleasedAtSwitch);
        Assert.Equal(oldBytes, File.ReadAllBytes(SessionChat.PathFor(Chats, oldId)));

        // The fresh session's first prompt tells main of the carried messages, and delivers none of them.
        string first = LastUser(fresh.Requests[0]);
        Assert.Contains("<cn-context kind=\"chat\">\nSession chat messages for main,", first);
        Assert.Contains("\nAgents: main (you, running)\nYou are main. The session chat holds 2 earlier messages; ChatRead returns them.\n</cn-context>", first);
        Assert.Single(first.Split("<cn-context kind=\"chat\">").Skip(1));
        Assert.True(first.IndexOf("<cn-context kind=\"handoff\">", StringComparison.Ordinal) < first.IndexOf("<cn-context kind=\"chat\">", StringComparison.Ordinal), first);
        Assert.DoesNotContain("\"text\":\"child note\"", first);
        Assert.EndsWith("read it", first);

        string read = ToolResult(fresh.Requests[1], "read");
        Assert.StartsWith("Agents: main (you, running)\n{\"id\":1,", read);
        Assert.Contains("\"sender\":\"main\",\"mentions\":[],\"text\":\"before\"", read);
        Assert.Contains("{\"id\":2,", read);
        Assert.Contains("\"sender\":\"agent-1\",\"mentions\":[],\"text\":\"child note\"", read);
        Assert.Equal("posted message #3 as main; it is stored, not yet read.", ToolResult(fresh.Requests[2], "after"));

        // The new child counts on from the carried agent-1.
        Assert.True(File.Exists(Path.Combine(Sessions, freshId + ".2.jsonl")));
        Assert.False(File.Exists(Path.Combine(Sessions, freshId + ".1.jsonl")));
        Assert.Contains("You are agent-2. The session chat holds 3 earlier messages; ChatRead returns them.", LastUser(freshChild.Requests[0]));

        // The fresh file carries identities and messages, not the previous session's lifecycle events.
        var lines = SessionFiles.Lines(SessionChat.PathFor(Chats, freshId));
        Assert.Equal(["header", "msg", "msg", "cursor", "msg"], lines.Select(l => l.GetProperty("t").GetString()).Take(5));
        Assert.Equal(SessionChat.Version, lines[0].GetProperty("version").GetInt32());
        Assert.Equal("agent-1", lines[0].GetProperty("inheritedAgents")[0].GetString());
        Assert.All(lines.Where(l => l.TryGetProperty("sessionId", out _)), l => Assert.Equal(freshId, l.GetProperty("sessionId").GetString()));
        Assert.Equal(2, lines[3].GetProperty("id").GetInt64());

        // /clear afterwards: an empty chat with no file, and no join block.
        string clearedId = SessionFiles.All(Sessions).Select(SessionFiles.IdOf).Single(id => id != oldId && id != freshId);
        Assert.Equal("Agents: main (you, running)\nThe session chat has no messages yet.", ToolResult(cleared.Requests[1], "read-cleared"));
        Assert.DoesNotContain("You are main.", LastUser(cleared.Requests[0]));
        Assert.False(File.Exists(SessionChat.PathFor(Chats, clearedId)));

        // The old session resumes with its own messages only.
        var resumed = new Handler(Call("ChatRead", new { }, "read-old"), Text("done"));
        await using (var second = await CreateAsync([new Handler(), resumed]))
        {
            Assert.True(await second.ResumeAsync(oldId, null));
            Assert.Equal(0, await second.RunOneShotAsync("check"));
        }

        string old = ToolResult(resumed.Requests[1], "read-old");
        Assert.Equal([1L, 2L], old.Split('\n').Skip(1).Select(l => JsonDocument.Parse(l).RootElement.GetProperty("id").GetInt64()));
        Assert.DoesNotContain("\"text\":\"after\"", old);
        Assert.Equal(oldBytes, File.ReadAllBytes(SessionChat.PathFor(Chats, oldId)));
    }

    [Fact]
    public async Task AResumeBeforeTheFirstPrompt_DropsTheCarriedChatsJoinBlock()
    {
        await using (var first = await CreateAsync([new Handler(Text("hi"))]))
        {
            Assert.Equal(0, await first.RunOneShotAsync("hello"));
        }

        string recorded = ParentId;
        var parent = new Handler(Call("ChatPost", new { text = "before" }, "p1"), Text("ok"), Text("## Notes\nnothing"));
        var resumed = new Handler(Text("resumed"));
        var terminal = new ConsoleTerminal(new StringReader($"post\n/handoff\ny\n/resume {recorded}\ncheck\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([parent, new Handler(), resumed], terminal))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        Assert.Single(resumed.Requests);
        string prompt = LastUser(resumed.Requests[0]);
        Assert.EndsWith("check", prompt);
        Assert.DoesNotContain("You are main.", prompt);
    }

    [Fact]
    public async Task ResumingAHandoffsFreshSession_RestoresTheCarriedChatAndMainsCursor_AndNumbersChildrenAboveIt()
    {
        var parent = new Handler(Agent(), Text("ok"), Text("## Notes\nnothing"));
        var child = new Handler(Call("ChatPost", new { text = "child note" }, "cp"), Text("child answer"));
        var fresh = new Handler(Call("ChatPost", new { text = "later" }, "later"), Text("posted"));
        string? oldId = null;
        var input = new ScriptedInput(["delegate", "/handoff", "y", "post it"], line =>
        {
            if (line == "/handoff") oldId = SessionFiles.IdOf(SessionFiles.Single(Sessions));
        });
        var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([parent, child, fresh], terminal))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        string freshId = SessionFiles.All(Sessions).Select(SessionFiles.IdOf).Single(id => id != oldId);
        Assert.Equal("posted message #2 as main; it is stored, not yet read.", ToolResult(fresh.Requests[1], "later"));

        var resumed = new Handler(Call("ChatRead", new { }, "read"), Agent(id: "spawn-2"), Text("done"));
        var resumedChild = new Handler(Text("child 2 answer"));
        await using (var second = await CreateAsync([new Handler(), resumed, resumedChild]))
        {
            Assert.True(await second.ResumeAsync(freshId, null));
            Assert.Equal(0, await second.RunOneShotAsync("check"));
        }

        // main's cursor came back past the carried agent-1 message: nothing is delivered, and no join block either.
        string prompt = LastUser(resumed.Requests[0]);
        Assert.DoesNotContain("<cn-context kind=\"chat\">", prompt);
        Assert.EndsWith("check", prompt);
        string read = ToolResult(resumed.Requests[1], "read");
        Assert.Equal([1L, 2L], read.Split('\n').Skip(1).Select(l => JsonDocument.Parse(l).RootElement.GetProperty("id").GetInt64()));
        Assert.Contains("\"sender\":\"agent-1\",\"mentions\":[],\"text\":\"child note\"", read);
        Assert.Contains("\"sender\":\"main\",\"mentions\":[],\"text\":\"later\"", read);
        // No child of the fresh session is on disk: the loaded chat's agent-1 makes the next one .2.
        Assert.True(File.Exists(Path.Combine(Sessions, freshId + ".2.jsonl")));
        Assert.False(File.Exists(Path.Combine(Sessions, freshId + ".1.jsonl")));
    }

    [Fact]
    public async Task AHandoffFromAnEmptyChat_CarriesNothing_NoFileAndNoJoinBlock()
    {
        var parent = new Handler(Text("hi"), Text("## Notes\nnothing"));
        var fresh = new Handler(Call("ChatRead", new { }, "read"), Text("done"));
        var terminal = new ConsoleTerminal(new StringReader("hello\n/handoff\ny\nread it\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([parent, fresh], terminal))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        Assert.Equal(2, SessionFiles.All(Sessions).Count);
        Assert.DoesNotContain("<cn-context kind=\"chat\">", LastUser(fresh.Requests[0]));
        Assert.Equal("Agents: main (you, running)\nThe session chat has no messages yet.", ToolResult(fresh.Requests[1], "read"));
        Assert.False(Directory.Exists(Chats) && Directory.EnumerateFiles(Chats, "*.jsonl").Any());
    }

    [Session.PlatformFact(Session.Needs.Unprivileged)]
    public async Task AHandoffWhoseChatCannotBeSaved_StillSwitches_KeepsTheChat_AndTheNextPostWritesIt()
    {
        var parent = new Handler(Call("ChatPost", new { text = "before" }, "p1"), Text("ok"), Text("## Notes\nnothing"));
        var fresh = new Handler(Call("ChatRead", new { }, "read"), Call("ChatPost", new { text = "after" }, "after"), Text("done"));
        string? oldId = null;
        string? freshId = null;
        // From /handoff until the fresh session's first prompt, no new file can be created in the chat folder.
        using var probe = new FolderProbe(Chats);
        var input = new ScriptedInput(["post", "/handoff", "y", "read it"], line =>
        {
            if (line == "/handoff")
            {
                oldId = SessionFiles.IdOf(SessionFiles.Single(Sessions));
                probe.BlockCreation();
            }
            else if (line == "read it")
            {
                freshId = SessionFiles.All(Sessions).Select(SessionFiles.IdOf).Single(id => id != oldId);
                Assert.False(File.Exists(SessionChat.PathFor(Chats, freshId)));
                probe.Dispose();
            }
        });
        var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([parent, fresh], terminal))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        Assert.NotNull(freshId);
        string path = SessionChat.PathFor(Chats, freshId);
        Assert.Single(_stderr.ToString().Split('\n'), l => l.StartsWith($"warning: chat {path}: cannot save the carried chat: ", StringComparison.Ordinal));
        var log = SessionFiles.Lines(Path.Combine(Sessions, freshId + ".log.jsonl")).Where(l => l.GetProperty("kind").GetString() == "chat");
        Assert.Contains(log, l => l.GetProperty("event").GetString() == "writeFailed" &&
                                  (!l.TryGetProperty("agent", out var agent) || agent.ValueKind == JsonValueKind.Null));

        Assert.StartsWith("Agents: main (you, running)\n{\"id\":1,", ToolResult(fresh.Requests[1], "read"));
        Assert.Equal("posted message #2 as main; it is stored, not yet read.", ToolResult(fresh.Requests[2], "after"));
        var lines = SessionFiles.Lines(path);
        Assert.Equal(["header", "msg", "cursor", "msg"], lines.Select(l => l.GetProperty("t").GetString()));
        Assert.Equal([1L, 2L], lines.Where(l => l.GetProperty("t").GetString() == "msg").Select(l => l.GetProperty("id").GetInt64()));
    }

    [Fact]
    public async Task Resume_LoadsTheChat_DeliversWhatMainHadNotRead_AndChatReadReturnsTheHistory()
    {
        await using (var first = await CreateAsync([new Handler(Text("hi"))]))
        {
            Assert.Equal(0, await first.RunOneShotAsync("hello"));
        }

        string id = ParentId;
        Directory.CreateDirectory(Chats);
        var file = new StringBuilder("{\"t\":\"header\",\"ts\":\"2026-10-21T10:40:00.000Z\",\"schema\":\"codeninja.chat\",\"version\":1,\"sessionId\":\"" + id + "\"}\n");
        for (int i = 1; i <= 8; i++)
        {
            file.Append("{\"t\":\"msg\",\"ts\":\"2026-10-21T10:42:0" + i + ".000Z\",\"sessionId\":\"" + id + "\",\"id\":" + i +
                        ",\"sender\":\"agent-1\",\"text\":\"m" + i + "\",\"mentions\":[]}\n");
            if (i == 5) file.Append("{\"t\":\"cursor\",\"ts\":\"2026-10-21T10:42:09.000Z\",\"agent\":\"main\",\"id\":5}\n");
            if (i == 6) file.Append("garbage\n");
        }

        File.WriteAllText(SessionChat.PathFor(Chats, id), file + "{\"t\":\"msg\",\"id\":9,");

        var parent = new Handler(Call("ChatRead", new { }, "read"), Text("done"));
        await using (var second = await CreateAsync([new Handler(), parent]))
        {
            Assert.True(await second.ResumeAsync(id, null));
            Assert.Equal(0, await second.RunOneShotAsync("check"));
        }

        Assert.Contains($"warning: chat {SessionChat.PathFor(Chats, id)}: skipped 1 unreadable lines", _stderr.ToString());
        string prompt = LastUser(parent.Requests[0]);
        Assert.Contains("Agents: main (you, running)\n{\"id\":6,", prompt);
        Assert.DoesNotContain("\"text\":\"m5\"", prompt);
        Assert.Contains("\"text\":\"m8\"", prompt);
        Assert.EndsWith("check", prompt);
        string read = ToolResult(parent.Requests[1], "read");
        Assert.StartsWith("Agents: main (you, running)\n{\"id\":1,", read);
        Assert.Equal(Enumerable.Range(1, 8).Select(i => (long)i),
            read.Split('\n').Skip(1).Select(l => JsonDocument.Parse(l).RootElement.GetProperty("id").GetInt64()));
    }

    [Fact]
    public async Task OneShot_EndsOnlyAfterTheWakeRuns_AndNeverWakesTheRoot()
    {
        var parentFinal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parent = new Handler((number, _, _) => Task.FromResult(number switch
        {
            1 => Agent(),
            2 => Call("ChatPost", new { text = "wake up", mentions = new[] { "agent-1" } }, "wake"),
            _ => PostedThen(parentFinal, Text("final"))
        }));
        var child = new Handler(async (number, _, token) => number switch
        {
            1 => Text("first answer"),
            2 => await parentFinal.Task.WaitAsync(Wait, token).ContinueWith(_ => Call("ChatPost", new { text = "awake", mentions = new[] { "main" } }, "awake"), token),
            _ => await Task.Delay(200, token).ContinueWith(_ => Text("woke"), token)
        });
        var jsonLines = new JsonLinesOutput(_stdout);
        await using (var repl = await CreateAsync([parent, child], jsonLines: jsonLines))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go").WaitAsync(Wait));
        }

        var events = _stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement).ToList();
        var types = events.Select(e => e.GetProperty("type").GetString()).ToList();
        Assert.Equal("result", types[^1]);
        Assert.Equal("final", events[^1].GetProperty("text").GetString());
        var starts = events.Where(e => e.GetProperty("type").GetString() == "subagentStart").ToList();
        Assert.Equal(2, starts.Count);
        Assert.Equal("spawn", starts[0].GetProperty("parentCallId").GetString());
        Assert.False(starts[0].TryGetProperty("wokenBy", out _));
        Assert.Equal(JsonValueKind.Null, starts[1].GetProperty("parentCallId").ValueKind);
        Assert.Equal(1, starts[1].GetProperty("wokenBy").GetInt64());
        Assert.Equal(types.Count - 2, types.LastIndexOf("subagentFinish"));
        Assert.Contains(events, e => e.GetProperty("type").GetString() == "toolResult" && e.GetProperty("id").GetString() == "awake");
        Assert.DoesNotContain("chat: main woken", _stderr.ToString());
        Assert.Equal(3, parent.Requests.Length);
    }

    [Fact]
    public async Task OneShot_CtrlC_WhileItWaitsForAWakeRun_CancelsIt_AndEndsWithACanceledError()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parent = new Handler(Agent(), Call("ChatPost", new { text = "wake up", mentions = new[] { "agent-1" } }, "wake"), Text("final"));
        var child = new Handler(async (number, _, token) =>
        {
            if (number == 1) return Text("first answer");
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Text("MUST NOT SHOW");
        });
        var jsonLines = new JsonLinesOutput(_stdout);
        var exits = new List<int>();
        using var terminal = new OneShotTerminal(_stdout, _stderr, onExit: exits.Add, jsonLines: jsonLines);
        await using (var repl = await CreateAsync([parent, child], terminal, jsonLines))
        {
            var running = repl.RunOneShotAsync("go");
            await entered.Task.WaitAsync(Wait);
            // The root's last response is committed; the run now waits for the child's wake run.
            await Until(() => _stdout.ToString().Contains("\"text\":\"final\"", StringComparison.Ordinal));
            await Task.Delay(300);
            Assert.False(running.IsCompleted);

            terminal.HandleCancelKey();
            Assert.Equal(1, await running.WaitAsync(Wait));
            Assert.Empty(exits);
        }

        var events = _stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement).ToList();
        Assert.Equal("error", events[^1].GetProperty("type").GetString());
        Assert.True(events[^1].GetProperty("canceled").GetBoolean());
        Assert.DoesNotContain(events, e => e.GetProperty("type").GetString() == "result");
        var finish = events.Last(e => e.GetProperty("type").GetString() == "subagentFinish");
        Assert.Equal("canceled", finish.GetProperty("outcome").GetString());
        var lifecycle = SessionFiles.Lines(SessionChat.PathFor(Chats, ParentId)).Where(l => l.GetProperty("t").GetString() == "lifecycle").ToArray();
        Assert.Equal(["spawn", "completed", "resumed", "completed"], lifecycle.Select(l => l.GetProperty("event").GetString()));
        Assert.Equal("canceled", lifecycle[^1].GetProperty("outcome").GetString());
        Assert.DoesNotContain("MUST NOT SHOW", _stdout.ToString() + _stderr.ToString());
    }

    [Fact]
    public async Task APostWhoseChatFileCannotBeWritten_Fails_StoresNothing_AndLogsWriteFailed()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Chats)!);
        File.WriteAllText(Chats, "a file where the chats folder should be");
        var parent = new Handler(Call("ChatPost", new { text = "lost" }, "post"), Call("ChatRead", new { }, "read"), Text("done"));
        await using (var repl = await CreateAsync([parent]))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        Assert.StartsWith("error: cannot save the chat message: ", ToolResult(parent.Requests[1], "post"));
        Assert.Equal("Agents: main (you, running)\nThe session chat has no messages yet.", ToolResult(parent.Requests[2], "read"));
        var log = SessionFiles.Lines(Path.Combine(Sessions, ParentId + ".log.jsonl")).Where(l => l.GetProperty("kind").GetString() == "chat");
        Assert.Contains(log, l => l.GetProperty("event").GetString() == "writeFailed" && l.GetProperty("agent").GetString() == "main"
                                  && l.GetProperty("detail").GetString()!.StartsWith("error: cannot save the chat message: ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CtrlC_WhileOnlyAWakeRunRuns_CancelsIt_AndTheNextPressExitsWithCode1()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parent = new Handler(Agent(), Text("root 1"), Call("ChatPost", new { text = "wake", mentions = new[] { "agent-1" } }, "w"), Text("root 2"));
        var child = new Handler(async (number, _, token) =>
        {
            if (number == 1) return Text("child done");
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Text("MUST NOT SHOW");
        });
        var exits = new List<int>();
        var terminal = new ConsoleTerminal(new StringReader("delegate\nping\n"), _stdout, _stderr, onExit: exits.Add, width: 200);
        await using (var repl = await CreateAsync([parent, child], terminal))
        {
            var running = repl.RunAsync();
            await entered.Task.WaitAsync(Wait);
            await Until(() => _stdout.ToString().Contains("root 2", StringComparison.Ordinal));

            // The first press cancels the wake run (and the root turn, were one running); the REPL goes on to its prompt.
            terminal.HandleCancelKey();
            Assert.Equal(0, await running.WaitAsync(Wait));
            Assert.Empty(exits);

            // Nothing is left to cancel: the next press exits.
            terminal.HandleCancelKey();
            Assert.Equal([1], exits);
        }

        Assert.Contains("Agent 1: canceled (0 tool calls)", _stderr.ToString());
        Assert.DoesNotContain("MUST NOT SHOW", _stdout.ToString() + _stderr.ToString());
    }

    [Fact]
    public async Task ClearAfterChatOnlyActivityStartsFreshWithoutOfferingResumeOfAnAbsentTranscript()
    {
        using var input = new GatedInput("/help");
        var tmux = new FakeTmux();
        var parent = new Handler((_, _, _) => Task.FromResult(Text("side reply")));
        var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using var repl = await CreateAsync([parent, parent], terminal, settings: Settings(tmux: true), tmux: tmux);
        var running = Task.Run(() => repl.RunAsync());
        await input.Reading(2).WaitAsync(Wait);
        var split = await tmux.ChatSplit().WaitAsync(Wait);
        var feed = split[Array.IndexOf(split, "tmux-chat") + 1];
        var inbox = split[Array.IndexOf(split, "tmux-chat") + 2];
        File.AppendAllText(inbox, "@main first question\n");
        await Until(() => ReadShared(feed).Contains("side reply", StringComparison.Ordinal));
        var before = repl.AcpSessionId;
        input.Give("/clear");
        await input.Reading(3).WaitAsync(Wait);
        input.Give(null);
        Assert.Equal(0, await running.WaitAsync(Wait));
        Assert.NotEqual(before, repl.AcpSessionId);
        Assert.Contains("/context reset", _stdout.ToString());
        Assert.DoesNotContain("/resume " + before, _stdout.ToString());
        Assert.False(File.Exists(Path.Combine(Sessions, before + ".jsonl")));
        Assert.Equal(2, tmux.Commands.Count(c => c.Contains("tmux-chat")));
    }

    [Fact]
    public async Task AnOperatorLineInTheChatPane_WithMentionOfMainOrNoMention_AnswersViaSideForkInChat_WithoutTouchingMainConversation()
    {
        var keys = new LiveKeys();
        var tmux = new FakeTmux();
        var parent = new Handler((number, _, _) => Task.FromResult(number switch
        {
            1 => Text("Foo uses port 8080"),
            2 => Text("Bar uses 9090 too"),
            _ => Text("fixed")
        }));
        var terminal = new ConsoleTerminal(new StringReader(""), _stdout, _stderr, onExit: _ => { }, width: 200, readKey: keys.Read, keyAvailable: keys.Available);
        await using (var repl = await CreateAsync([parent], terminal, settings: Settings(tmux: true), tmux: tmux))
        {
            var running = Task.Run(() => repl.RunAsync());
            keys.Type("fix the");
            await keys.Drained().WaitAsync(Wait);
            var split = await tmux.ChatSplit().WaitAsync(Wait);
            string feed = split[Array.IndexOf(split, "tmux-chat") + 1];
            string inbox = split[Array.IndexOf(split, "tmux-chat") + 2];

            // A rejected line is no post: its notice shows in the pane, and no fork runs.
            File.AppendAllText(inbox, "@nobody hi\n");
            await Until(() => ReadShared(feed).Contains("! not posted:", StringComparison.Ordinal));
            Assert.Contains("! not posted: unknown mention '@nobody'; the session's agents are: main", ReadShared(feed));
            Assert.Empty(parent.Requests);

            // @main is answered directly in the chat by an ephemeral side fork, never touching the main conversation or prompt.
            File.AppendAllText(inbox, "@main look at Foo\n");
            await Until(() => ReadShared(feed).Contains("Foo uses port 8080", StringComparison.Ordinal));

            // A message with no @mention also defaults to main and sees the earlier chat exchange.
            File.AppendAllText(inbox, "what about Bar?\n");
            await Until(() => ReadShared(feed).Contains("Bar uses 9090 too", StringComparison.Ordinal));

            string feedText = ReadShared(feed);
            Assert.Matches(@"#1 \d\d:\d\d:\d\d operator → @main: @main look at Foo", feedText);
            Assert.Matches(@"#2 \d\d:\d\d:\d\d main: Foo uses port 8080", feedText);
            Assert.Matches(@"#3 \d\d:\d\d:\d\d operator: what about Bar\?", feedText);
            Assert.Matches(@"#4 \d\d:\d\d:\d\d main: Bar uses 9090 too", feedText);

            // Submitting the untouched draft still works, and main does not get the already-answered operator posts delivered.
            keys.Press(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
            await Until(() => parent.Requests.Length == 3);
            keys.Press(new ConsoleKeyInfo('\u0004', ConsoleKey.D, false, false, true));
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.DoesNotContain("chat: main woken", _stderr.ToString());
        Assert.DoesNotContain("Foo uses port 8080", _stdout.ToString());
        Assert.DoesNotContain("Bar uses 9090 too", _stdout.ToString());
        Assert.Equal(RequestSettings(parent.Requests[2]), RequestSettings(parent.Requests[0]));
        Assert.Equal(RequestSettings(parent.Requests[2]), RequestSettings(parent.Requests[1]));
        Assert.Contains("\"text\":\"@main look at Foo\"", LastUser(parent.Requests[0]));
        Assert.Contains("\"text\":\"Foo uses port 8080\"", LastUser(parent.Requests[1]));
        Assert.Contains("\"text\":\"what about Bar?\"", LastUser(parent.Requests[1]));

        // The main turn sees only the draft (plus its initial mode block), with neither the fork replies nor the skipped operator posts in its transcript.
        Assert.EndsWith("fix the", LastUser(parent.Requests[2]));
        Assert.DoesNotContain("<cn-context kind=\"chat\">", LastUser(parent.Requests[2]));
        var transcript = SessionFiles.Transcript(Path.Combine(Sessions, ParentId + ".jsonl"));
        var onlyUser = Assert.Single(transcript, m => m.Role == Microsoft.Extensions.AI.ChatRole.User);
        Assert.EndsWith("fix the", onlyUser.Text);
        Assert.Equal(["fixed"], transcript.Where(m => m.Role == Microsoft.Extensions.AI.ChatRole.Assistant).Select(m => m.Text));
        var log = SessionFiles.Lines(Path.Combine(Sessions, ParentId + ".log.jsonl")).Where(l => l.GetProperty("kind").GetString() == "chat").ToList();
        Assert.Contains(log, l => l.GetProperty("event").GetString() == "forkReply" && l.GetProperty("agent").GetString() == "main" && l.GetProperty("messageId").GetInt64() == 1);
        Assert.Contains(log, l => l.GetProperty("event").GetString() == "forkReply" && l.GetProperty("agent").GetString() == "main" && l.GetProperty("messageId").GetInt64() == 3);
        Assert.Equal(["kill-pane"], tmux.Commands.Where(c => c[0] == "kill-pane").Select(c => c[0]));
    }

    [Fact]
    public async Task AnOperatorMentionOfMain_WhileMainIsRunning_AnswersInChatWithoutDistractingMain()
    {
        File.WriteAllText(Path.Combine(Project, "notes.md"), "x");
        var tmux = new FakeTmux();
        var mainInTool = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var forkReplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parent = new Handler(async (number, request, token) =>
        {
            if (LastUser(request).StartsWith("<cn-context kind=\"chat\">", StringComparison.Ordinal))
            {
                forkReplied.TrySetResult();
                return Text("just checking files");
            }

            if (number == 1)
            {
                mainInTool.TrySetResult();
                await forkReplied.Task.WaitAsync(Wait, token);
                return Call("Glob", new { pattern = "*.md" }, "glob-main");
            }

            return Text("main done");
        });

        using var input = new GatedInput("check files");
        var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([parent], terminal, settings: Settings(tmux: true), tmux: tmux))
        {
            var running = repl.RunAsync();
            var split = await tmux.ChatSplit().WaitAsync(Wait);
            string feed = split[Array.IndexOf(split, "tmux-chat") + 1];
            string inbox = split[Array.IndexOf(split, "tmux-chat") + 2];

            await mainInTool.Task.WaitAsync(Wait);
            File.AppendAllText(inbox, "@main what are you doing?\n");
            await Until(() => ReadShared(feed).Contains("just checking files", StringComparison.Ordinal));
            await input.Reading(2).WaitAsync(Wait);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        // The running main turn's Glob tool result did NOT receive the operator's @main side question.
        var mainAfterTool = parent.Requests.Single(r =>
            r.GetProperty("messages").EnumerateArray().Any(m => m.GetProperty("role").GetString() == "tool" && m.GetProperty("tool_call_id").GetString() == "glob-main"));
        string globResult = ToolResult(mainAfterTool, "glob-main");
        Assert.DoesNotContain("what are you doing?", globResult);
        Assert.DoesNotContain("just checking files", _stdout.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOperatorChatFork_WithAnEmptyOrToolReply_ShowsNoticeWithoutPosting(bool toolCall)
    {
        var tmux = new FakeTmux();
        var reply = toolCall ? FakeChatSse.ToolCall("ChatPost", new { text = "forbidden" }, "side-call", content: "partial") : Text("   ");
        var parent = new Handler(Text("hi"), reply);
        using var input = new GatedInput("hello");
        var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([parent], terminal, settings: Settings(tmux: true), tmux: tmux))
        {
            var running = repl.RunAsync();
            var split = await tmux.ChatSplit().WaitAsync(Wait);
            string feed = split[Array.IndexOf(split, "tmux-chat") + 1];
            string inbox = split[Array.IndexOf(split, "tmux-chat") + 2];
            await input.Reading(2).WaitAsync(Wait);

            File.AppendAllText(inbox, "hello?\n");
            await Until(() => ReadShared(feed).Contains("! main could not reply", StringComparison.Ordinal));
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        var log = SessionFiles.Lines(Path.Combine(Sessions, ParentId + ".log.jsonl")).Where(l => l.GetProperty("kind").GetString() == "chat").ToList();
        var failure = Assert.Single(log, l => l.GetProperty("event").GetString() == "forkReply");
        Assert.Contains(toolCall ? "requested a tool" : "empty reply", failure.GetProperty("detail").GetString());
        Assert.DoesNotContain(SessionFiles.Lines(SessionChat.PathFor(Chats, ParentId)),
            l => l.TryGetProperty("sender", out var sender) && sender.GetString() == "main");
        Assert.Equal(2, parent.Requests.Length);
    }

    [Fact]
    public async Task AnOperatorMentionOfARunningChild_WhoReadsItMidRunWithoutPosting_StillWakesAndPostsReplyInChat()
    {
        File.WriteAllText(Path.Combine(Project, "notes.md"), "x");
        var tmux = new FakeTmux();
        var firstGlobDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operatorPosted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parent = new Handler(Agent(), Text("root done"));
        var child = new Handler(async (number, _, token) =>
        {
            if (number == 1) return Call("Glob", new { pattern = "*.md" }, "glob-1");
            if (number == 2)
            {
                // Posting before glob-1 returns can deliver the mention on that result instead of glob-2.
                firstGlobDelivered.SetResult();
                await operatorPosted.Task.WaitAsync(Wait, token);
                return Call("Glob", new { pattern = "*.md" }, "glob-2");
            }
            return Text(number == 3 ? "finished initial task without posting" : "almost done with the search");
        });
        using var input = new GatedInput("delegate");
        var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([parent, child], terminal, settings: Settings(tmux: true), tmux: tmux))
        {
            var running = repl.RunAsync();
            var split = await tmux.ChatSplit().WaitAsync(Wait);
            string feed = split[Array.IndexOf(split, "tmux-chat") + 1];
            string inbox = split[Array.IndexOf(split, "tmux-chat") + 2];

            await firstGlobDelivered.Task.WaitAsync(Wait);
            File.AppendAllText(inbox, "@agent-1 status?\n");
            await Until(() => ReadShared(feed).Contains("@agent-1 status?", StringComparison.Ordinal));
            operatorPosted.TrySetResult();

            // Even though agent-1 read #1 in glob-2's result without calling ChatPost, it wakes and its answer lands in chat.
            await Until(() => ReadShared(feed).Contains("almost done with the search", StringComparison.Ordinal));
            await input.Reading(2).WaitAsync(Wait);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        // glob-2 delivered #1 mid-run, and the wake run STILL received #1 in its wake block and auto-posted the answer.
        Assert.Contains("@agent-1 status?", ToolResult(child.Requests[2], "glob-2"));
        Assert.Contains("@agent-1 status?", LastUser(child.Requests[3]));
        Assert.Contains("Agent 1: woken by chat message #1 (profile 'parent')", _stderr.ToString());
    }

    [Fact]
    public async Task AnOperatorMentionOfAChild_WhoPostsViaChatPost_DoesNotDoublePost()
    {
        var tmux = new FakeTmux();
        var parent = new Handler(Agent(), Text("root done"));
        var child = new Handler(
            Text("ready"),
            Call("ChatPost", new { text = "explicit chat reply" }, "cp"),
            Text("internal final summary"));
        using var input = new GatedInput("delegate");
        var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        string feedText;
        await using (var repl = await CreateAsync([parent, child], terminal, settings: Settings(tmux: true), tmux: tmux))
        {
            var running = repl.RunAsync();
            var split = await tmux.ChatSplit().WaitAsync(Wait);
            string feed = split[Array.IndexOf(split, "tmux-chat") + 1];
            string inbox = split[Array.IndexOf(split, "tmux-chat") + 2];
            await input.Reading(2).WaitAsync(Wait);

            File.AppendAllText(inbox, "@agent-1 status?\n");
            await Until(() => _stderr.ToString().Split('\n').Count(l => l.Contains("Agent 1: completed", StringComparison.Ordinal)) == 2);
            feedText = ReadShared(feed);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Contains("explicit chat reply", feedText);
        Assert.DoesNotContain("internal final summary", feedText);
    }

    [Fact]
    public async Task AnOperatorMentionOfAFinishedChild_AtThePrompt_ClearsThePromptRowBeforeTheChildsStatusLines()
    {
        var keys = new LiveKeys();
        var tmux = new FakeTmux();
        var parent = new Handler(Agent(), Text("done"), Text("submitted"));
        var childWoken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var child = new Handler((number, _, _) => Task.FromResult(number == 1 ? Text("ready") : PostedThen(childWoken, Text("pong"))));
        // One writer for stdout and stderr, so their order shows as on a screen.
        var screen = new StringWriter();
        var terminal = new ConsoleTerminal(new StringReader(""), screen, screen, onExit: _ => { }, width: 200, readKey: keys.Read, keyAvailable: keys.Available);
        await using (var repl = await CreateAsync([parent, child], terminal, settings: Settings(tmux: true), tmux: tmux))
        {
            var running = Task.Run(() => repl.RunAsync());
            keys.Type("delegate");
            keys.Press(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
            await Until(() => parent.Requests.Length == 2 && screen.ToString().Contains("done", StringComparison.Ordinal));
            keys.Type("draft");
            await keys.Drained().WaitAsync(Wait);
            var split = await tmux.ChatSplit().WaitAsync(Wait);
            File.AppendAllText(split[Array.IndexOf(split, "tmux-chat") + 2], "@agent-1 ping\n");

            await childWoken.Task.WaitAsync(Wait);
            await Until(() => screen.ToString().Contains("completed (0 tool calls)", StringComparison.Ordinal)
                              && screen.ToString().LastIndexOf("woken by chat message", StringComparison.Ordinal) > 0);
            keys.Press(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
            await Until(() => parent.Requests.Length == 3);
            keys.Press(new ConsoleKeyInfo('\u0004', ConsoleKey.D, false, false, true));
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        string output = screen.ToString();
        int cleared = output.IndexOf("\r\u001b[J", StringComparison.Ordinal);
        int woken = output.IndexOf("Agent 1: woken by chat message #1 (profile 'parent')", StringComparison.Ordinal);
        Assert.True(cleared > 0 && woken > cleared, output);
        Assert.EndsWith("draft", LastUser(parent.Requests[2]));
        Assert.Contains("\"text\":\"@agent-1 ping\"", LastUser(child.Requests[1]));
    }

    [Fact]
    public async Task AWakeRun_TakesTheParentsCurrentMode_SoAChildSpawnedInEditCannotWriteAfterAsk()
    {
        string target = Path.Combine(Project, "woken.txt");
        var parent = new Handler(Agent(), Text("spawned"), Call("ChatPost", new { text = "write it", mentions = new[] { "agent-1" } }, "ping"), Text("pinged"));
        var child = new Handler(Text("ready"), Call("Write", new { file_path = target, content = "x" }, "write"), Text("could not"));
        var terminal = new ConsoleTerminal(new StringReader("spawn\n/ask\nping\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([parent, child], terminal, mode: AgentMode.Edit))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        string childPath = Path.Combine(Sessions, ParentId + ".1.jsonl");
        Assert.StartsWith("<cn-context kind=\"mode\">edit", LastUser(child.Requests[0]));
        string wake = LastUser(child.Requests[1]);
        Assert.StartsWith("<cn-context kind=\"mode\">ask", wake);
        Assert.Contains("</cn-context>\n<cn-context kind=\"chat\">", wake);
        Assert.EndsWith(Repl.WakePrompt, wake);
        Assert.StartsWith("tool call blocked: not available in ask mode", ToolResult(child.Requests[2], "write"));
        Assert.False(File.Exists(target));
        Assert.Equal(["edit", "ask"], SessionFiles.Events(childPath, "mode").Select(e => e.GetProperty("mode").GetString()));
    }

    [Theory]
    [InlineData(false, true, AgentMode.Ask)]
    [InlineData(true, false, AgentMode.Ask)]
    [InlineData(true, false, AgentMode.Edit)]
    [InlineData(true, true, AgentMode.Ask)]
    public async Task APlanChildWakingAfterEdit_CanOnlyEnterPlanIfWriteIsAvailable(bool harnessWrite, bool typeWrite, AgentMode initialMode)
    {
        var agents = Directory.CreateDirectory(Path.Combine(Project, ".agents", "agents"));
        File.WriteAllText(Path.Combine(agents.FullName, "planner.md"),
            $"---\nname: planner\ndescription: Plan work\nmode: plan\ntools: [{(typeWrite ? "Edit, Write" : "Edit")}]\n---\nPlan work.");
        var plans = Directory.CreateDirectory(Path.Combine(Project, ".agents", "plans"));
        var target = Path.Combine(plans.FullName, "task.md");
        File.WriteAllText(target, "before");
        var tools = new List<string> { "Agent", "Edit", "ChatPost", "ChatRead" };
        if (harnessWrite) tools.Add("Write");
        var settings = Settings() with { Harness = new HarnessSettings("custom", Tools: tools) };
        var parent = new Handler(Call("Agent", new { description = "planner", prompt = "prepare", subagent_type = "planner" }, "spawn"),
            Text("spawned"), Call("ChatPost", new { text = "update", mentions = new[] { "agent-1" } }, "ping"), Text("pinged"));
        var child = new Handler(Text("ready"), Call("Edit", new { file_path = target, old_string = "before", new_string = "after" }, "edit"), Text("done"));
        using var terminal = new ConsoleTerminal(new StringReader("spawn\n/edit\nping\n"), _stdout, _stderr, width: 200);
        await using (var repl = await CreateAsync([parent, child], terminal, settings: settings, mode: initialMode))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        bool canPlan = harnessWrite && typeWrite;
        var childPath = Path.Combine(Sessions, ParentId + ".1.jsonl");
        Assert.StartsWith("<cn-context kind=\"mode\">ask", LastUser(child.Requests[0]));
        Assert.Equal(canPlan, LastUser(child.Requests[1]).Contains("kind=\"mode\">plan", StringComparison.Ordinal));
        Assert.Equal(canPlan ? ["ask", "plan"] : new[] { "ask" }, SessionFiles.Events(childPath, "mode").Select(e => e.GetProperty("mode").GetString()));
        Assert.Equal(canPlan ? "after" : "before", File.ReadAllText(target));
        if (!canPlan) Assert.StartsWith("tool call blocked: not available in ask mode", ToolResult(child.Requests[2], "edit"));
    }

    [Fact]
    public async Task AWakeRun_CountsOnlyItsOwnToolCalls()
    {
        File.WriteAllText(Path.Combine(Project, "notes.md"), "x");
        var parent = new Handler(Agent(), Call("ChatPost", new { text = "wake", mentions = new[] { "agent-1" } }, "wake"), Text("final"));
        var child = new Handler(Call("Glob", new { pattern = "*.md" }, "glob"), Text("found"), Call("ChatPost", new { text = "pong" }, "pong"), Text("woke"));
        var jsonLines = new JsonLinesOutput(_stdout);
        await using (var repl = await CreateAsync([parent, child], jsonLines: jsonLines))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go").WaitAsync(Wait));
        }

        var finishes = _stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement)
            .Where(e => e.GetProperty("type").GetString() == "subagentFinish").ToList();
        Assert.Equal([1, 1], finishes.Select(f => f.GetProperty("toolCalls").GetInt32()));
        Assert.Equal(2, _stderr.ToString().Split('\n').Count(l => l == "Agent 1: completed (1 tool call)"));
        Assert.DoesNotContain("2 tool calls", _stderr.ToString());
    }

    [Fact]
    public async Task TheChatLimits_ReachTheChat_TooLongFullAndTheDeliveryCap()
    {
        var parent = new Handler(Agent(), Call("ChatPost", new { text = "c" }, "full"), Text("end"));
        var child = new Handler(Call("ChatPost", new { text = "toolong" }, "long"), Call("ChatPost", new { text = "a" }, "a"),
            Call("ChatPost", new { text = "b" }, "b"), Text("done"));
        await using (var repl = await CreateAsync([parent, child], settings: Settings(chat: new ChatSettings(MaxMessageChars: 5, MaxMessages: 2, MaxDeliveryMessages: 1))))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go").WaitAsync(Wait));
        }

        Assert.Equal("error: the message has 7 characters; chat.maxMessageChars allows 5", ToolResult(child.Requests[1], "long"));
        string agentResult = ToolResult(parent.Requests[1], "spawn");
        Assert.Contains("\"text\":\"a\"", agentResult);
        Assert.DoesNotContain("\"text\":\"b\"", agentResult);
        Assert.Contains("\n1 more unread", agentResult);
        string full = ToolResult(parent.Requests[2], "full");
        Assert.StartsWith("error: the session chat is full (chat.maxMessages = 2)", full);
        // The rest comes with the next result.
        Assert.Contains("\"text\":\"b\"", full);
    }

    [Fact]
    public async Task TheWakeBudgetWindow_StartsAgainWithATypedLine_AndAStoredOperatorPost_ButNotARejectedOne()
    {
        var tmux = new FakeTmux();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parent = new Handler(Agent(), Text("spawned"), Call("ChatPost", new { text = "w1", mentions = new[] { "agent-1" } }, "w1"), Text("pinged"),
            Call("ChatPost", new { text = "w4", mentions = new[] { "agent-1" } }, "w4"), Text("pinged again"));
        var child = new Handler(async (number, _, token) => number switch
        {
            1 => Text("ready"),
            2 => await release.Task.WaitAsync(Wait, token).ContinueWith(_ => Call("ChatPost", new { text = "back", mentions = new[] { "main" } }, "back"), token),
            _ => Text("woke " + number)
        });
        using var input = new GatedInput("spawn");
        var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([parent, child], terminal, settings: Settings(maxWakeRuns: 1, tmux: true), tmux: tmux))
        {
            var running = repl.RunAsync();
            var split = await tmux.ChatSplit().WaitAsync(Wait);
            string feed = split[Array.IndexOf(split, "tmux-chat") + 1];
            string inbox = split[Array.IndexOf(split, "tmux-chat") + 2];
            await input.Reading(2).WaitAsync(Wait);

            // The line's wake run (#1) uses up its window; while it runs, a rejected operator line starts no new one, so
            // the child's mention of main (#2) is dropped once the wake run ends.
            input.Give("ping");
            await Until(() => _stderr.ToString().Contains("woken by chat message #1", StringComparison.Ordinal));
            File.AppendAllText(inbox, "@agent-1 @nobody x\n");
            await Until(() => ReadShared(feed).Contains("! not posted:", StringComparison.Ordinal));
            release.TrySetResult();
            await input.Reading(3).WaitAsync(Wait);
            Assert.Contains("chat: wake budget used up (chat.maxWakeRuns = 1); mentions wake no agent until the next prompt or operator post", _stderr.ToString());
            Assert.DoesNotContain("chat: main woken", _stderr.ToString());

            // A stored operator post (#3) starts a new window: its mention wakes the child again, whose answer auto-posts as #4.
            File.AppendAllText(inbox, "@agent-1 again\n");
            await Until(() => _stderr.ToString().Contains("woken by chat message #3", StringComparison.Ordinal));
            await Until(() => _stderr.ToString().Split('\n').Count(l => l.EndsWith("completed (0 tool calls)", StringComparison.Ordinal)) == 2);
            Assert.Contains("#4 ", ReadShared(feed));

            // So does a typed line: the root's mention (#5) wakes it once more.
            input.Give("ping again");
            await Until(() => _stderr.ToString().Contains("woken by chat message #5", StringComparison.Ordinal));
            await input.Reading(4).WaitAsync(Wait);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Single(_stderr.ToString().Split('\n'), l => l.StartsWith("chat: wake budget used up", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARootWakeTurn_RunsItsStopHooksAndContinuation_NoUserPromptSubmit_AndAnnouncesAChangedMode()
    {
        var keys = new LiveKeys();
        var tmux = new FakeTmux();
        var hooks = new RecordingHooks(stopCall => stopCall == 2 ? """{"decision":"block","reason":"check again"}""" : "{}");
        var parent = new Handler(Agent(), Text("hi"), Text("looked"), Text("checked"), Text("drafted"));
        var child = new Handler(Text("ready"), Call("ChatPost", new { text = "look", mentions = new[] { "main" } }, "ping-main"), Text("pinged"));
        var settings = Settings(tmux: true, hooks: new HookSettings(
            UserPromptSubmit: [new(null, [new(Command: "ups")])],
            Stop: [new(null, [new(Command: "stop")])]));
        var terminal = new ConsoleTerminal(new StringReader(""), _stdout, _stderr, onExit: _ => { }, width: 200, readKey: keys.Read, keyAvailable: keys.Available);
        await using (var repl = await CreateAsync([parent, child], terminal, settings: settings, tmux: tmux, hooks: hooks))
        {
            var running = Task.Run(() => repl.RunAsync());
            keys.Type("hello");
            keys.Press(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
            await Until(() => parent.Requests.Length == 2 && hooks.Events.Count(e => e == "Stop") == 1);
            keys.Type("/plan");
            keys.Press(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
            await Until(() => _stdout.ToString().Contains("plan> ", StringComparison.Ordinal));
            keys.Type("draft");
            await keys.Drained().WaitAsync(Wait);
            // Waking agent-1 causes it to mention main, preempting the prompt read and running a root wake turn.
            var split = await tmux.ChatSplit().WaitAsync(Wait);
            File.AppendAllText(split[Array.IndexOf(split, "tmux-chat") + 2], "@agent-1 notify main\n");
            await Until(() => parent.Requests.Length == 4 && hooks.Events.Count(e => e == "Stop") == 3);
            // The restored draft submits cleanly as the next prompt, then Ctrl+D exits.
            keys.Press(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
            await Until(() => parent.Requests.Length == 5 && hooks.Events.Count(e => e == "Stop") == 4);
            keys.Press(new ConsoleKeyInfo('\u0004', ConsoleKey.D, false, false, true));
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Equal(["UserPromptSubmit", "Stop", "Stop", "Stop", "UserPromptSubmit", "Stop"], hooks.Events.Where(e => e != "SessionStart"));
        string wake = LastUser(parent.Requests[2]);
        Assert.StartsWith("<cn-context kind=\"mode\">plan", wake);
        Assert.Contains("\"sender\":\"agent-1\",\"mentions\":[\"main\"],\"text\":\"look\"", wake);
        Assert.EndsWith(Repl.WakePrompt, wake);
        Assert.EndsWith("check again", LastUser(parent.Requests[3]));
        Assert.EndsWith("draft", LastUser(parent.Requests[4]));
        Assert.All(parent.Requests.Skip(2), request => Assert.DoesNotContain(ReviewWorkflowTag, LastUser(request), StringComparison.Ordinal));
        Assert.Contains("chat: main woken by message #2 from agent-1", _stderr.ToString());
        Assert.Contains("\r\u001b[J", _stdout.ToString());
    }

    // A child has its own terminal. Once its wake starts, the root's next cancellation registration
    // is the wait for that wake. Keep the write behind that barrier, not a timing delay.
    private sealed class WakeBarrierTerminal(TextReader input, TextWriter output, TextWriter error)
        : ConsoleTerminal(input, output, error, onExit: _ => { }, width: 200), ITerminal
    {
        public TaskCompletionSource Woken { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? FollowUp { get; set; }

        IAsyncDisposable ITerminal.BeginMidTurnInput(Action<MidTurnInput> onInput, Func<MidTurnInput?> withdraw)
        {
            if (FollowUp is { } text)
            {
                FollowUp = null;
                onInput(new MidTurnInput(MidTurnInputKind.FollowUp, text));
            }
            return base.BeginMidTurnInput(onInput, withdraw);
        }

        IDisposable ITurnTerminal.RegisterTurnCancellation(CancellationTokenSource cts)
        {
            var registration = base.RegisterTurnCancellation(cts);
            if (Woken.Task.IsCompleted) Waiting.TrySetResult();
            return registration;
        }
    }

    // Finish the root response only once the child is in its wake. Otherwise the root can register
    // its wait before the child signals Woken, leaving both sides waiting for the barrier.
    private static Handler WakingParent(WakeBarrierTerminal terminal, string tools, string reply) => new(async (number, _, token) =>
    {
        if (number == 1) return Agent();
        if (number == 2) return tools;
        await terminal.Woken.Task.WaitAsync(Wait, token);
        return reply;
    });

    private Handler WakeWriter(WakeBarrierTerminal terminal, string path, Action? onWake = null) => new(async (number, _, token) =>
    {
        if (number == 1) return Text("ready");
        if (number != 2) return Text("written");
        terminal.Woken.TrySetResult();
        onWake?.Invoke();
        await terminal.Waiting.Task.WaitAsync(Wait, token);
        return Call("Write", new { file_path = path, content = "from child wake" }, "wake-write");
    });

    [Fact]
    public async Task UnignoredChildChatAndResolvedQuestionStayOutOfCheckpointsAndUndo()
    {
        TestGit.Run(Project, "init", "-q");
        Directory.CreateDirectory(Chats);
        // SessionChat respects an existing ignore file, even one that doesn't ignore its JSONL.
        File.WriteAllText(Path.Combine(Chats, ".gitignore"), "# local rules\n");
        var target = Path.Combine(Project, "chats-notes.txt");
        var parent = new Handler(Agent(), Text("ANSWER: private-answer"), Text("done"));
        var child = new Handler(Call("ChatPost", new { text = "private-post" }, "post"),
            Call("RequestInput", new { question = "private-question" }, "ask"),
            Call("Write", new { file_path = target, content = "work" }, "write"), Text("finished"));
        using var terminal = new ConsoleTerminal(new StringReader("spawn\n/diff last\n/undo\nfiles\n"), _stdout, _stderr, width: 200);
        await using (var repl = await CreateAsync([parent, child], terminal, mode: AgentMode.Edit))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        var chat = File.ReadAllText(SessionChat.PathFor(Chats, ParentId));
        Assert.Contains("private-post", chat);
        Assert.Contains("private-question", chat);
        Assert.Contains("private-answer", chat);
        var output = _stdout.ToString();
        Assert.Contains("Preview turns", output);
        var previews = output[output.IndexOf("Preview turns", StringComparison.Ordinal)..];
        Assert.True(previews.Contains("added chats-notes.txt", StringComparison.Ordinal), previews + _stderr);
        Assert.Contains("excluded .codeninja/chats (sensitive)", previews);
        Assert.DoesNotContain("private-", previews);
        Assert.Contains("Restored verified files", previews);
        Assert.False(File.Exists(target));
        var folder = Assert.Single(Directory.GetDirectories(Sessions, "*.undo"));
        Assert.All(Directory.GetFiles(folder), file => Assert.DoesNotContain("private-", File.ReadAllText(file)));
    }

    [Fact]
    public async Task FollowUpQueuedDuringMainWakeRunsBeforeTheNextPrompt()
    {
        using var terminal = new WakeBarrierTerminal(new StringReader("spawn\n/exit\n"), _stdout, _stderr);
        var parent = WakingParent(terminal, Call("ChatPost", new { text = "report back", mentions = new[] { "agent-1" } }, "ping"), Text("answered"));
        var child = new Handler(async (number, _, token) =>
        {
            if (number != 2) return Text("ready");
            terminal.Woken.TrySetResult();
            await terminal.Waiting.Task.WaitAsync(Wait, token);
            // The original turn's listener has stopped. The next one runs during main's wake.
            terminal.FollowUp = "next task";
            return Call("ChatPost", new { text = "done", mentions = new[] { "main" } }, "reply");
        });

        await using var repl = await CreateAsync([parent, child], terminal);
        Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        Assert.Equal(5, parent.Requests.Length);
        Assert.EndsWith(Repl.WakePrompt, LastUser(parent.Requests[3]));
        Assert.EndsWith("next task", LastUser(parent.Requests[4]));
        Assert.Contains("[#1] follow-up delivered: next task", _stderr.ToString());
    }

    [Fact]
    public async Task InteractiveCheckpointWaitsForChildWakeAndCoversItsLateWrite()
    {
        TestGit.Run(Project, "init", "-q");
        File.WriteAllText(Path.Combine(Project, ".gitignore"), ".codeninja/\n");
        var path = Path.Combine(Project, "wake.txt");
        using var terminal = new WakeBarrierTerminal(new StringReader("spawn\n/undo\nfiles\n"), _stdout, _stderr);
        var parent = WakingParent(terminal, Call("ChatPost", new { text = "go", mentions = new[] { "agent-1" } }, "ping"), Text("answered"));
        await using var repl = await CreateAsync([parent, WakeWriter(terminal, path)], terminal, mode: AgentMode.Edit);
        var after = false;
        repl.CheckpointFault = (stage, _) =>
        {
            if (stage == "after") after = File.Exists(path);
        };
        Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        Assert.True(terminal.Waiting.Task.IsCompleted, _stderr.ToString());
        Assert.True(after, _stderr.ToString());
        Assert.Contains("added wake.txt", _stdout.ToString());
        Assert.Contains("Restored verified files", _stdout.ToString());
        Assert.False(File.Exists(path));
    }

    private static Handler BlockedWake(WakeBarrierTerminal terminal) => new(async (number, _, token) =>
    {
        if (number == 1) return Text("ready");
        terminal.Woken.TrySetResult();
        await Task.Delay(Wait, token);
        return Text("unexpected completion");
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CtrlCDuringCheckpointCompletionSavesFollowUpAndSkipsOffers(bool overflow)
    {
        TestGit.Run(Project, "init", "-q");
        using var terminal = new WakeBarrierTerminal(new StringReader("spawn\n"), _stdout, _stderr) { FollowUp = "/edit" };
        var plan = Path.Combine(Project, ".agents", "plans", "p.md");
        var tools = Batch(("Write", new { file_path = plan, content = "# Plan" }, "w"),
            ("ChatPost", new { text = "go", mentions = new[] { "agent-1" } }, "ping"));
        var parent = WakingParent(terminal, tools, overflow ? Reject : Text("planned"));
        await using var repl = await CreateAsync([parent, BlockedWake(terminal)], terminal, mode: AgentMode.Plan);
        var run = repl.RunAsync();
        await terminal.Waiting.Task.WaitAsync(Wait);
        terminal.HandleCancelKey();
        Assert.Equal(0, await run.WaitAsync(Wait));

        Assert.True(File.Exists(plan), _stderr.ToString());
        Assert.DoesNotContain("Implement in edit mode?", _stdout.ToString());
        Assert.DoesNotContain("Context too long. Write /handoff", _stderr.ToString());
        Assert.Contains("1 unsent draft. Ctrl+R edit, Ctrl+X discard next [follow-up] [#1]", _stderr.ToString());
        Assert.Equal("plan> ", repl.Prompt);
        Assert.Empty(Directory.GetDirectories(Sessions, "*.undo"));
        using var exclusive = File.Open(Path.Combine(Sessions, "undo.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public async Task CtrlCDuringCheckpointStartRecoversTheDequeuedFollowUp()
    {
        using var terminal = new WakeBarrierTerminal(new StringReader("spawn\n"), _stdout, _stderr) { FollowUp = "next task" };
        var parent = WakingParent(terminal, Call("ChatPost", new { text = "go", mentions = new[] { "agent-1" } }, "ping"), Text("spawned"));
        var child = new Handler(async (number, _, token) =>
        {
            if (number == 1) return Text("ready");
            // Only the queued prompt starts a checkpoint. The first turn must not wait for this wake at completion.
            TestGit.Run(Project, "init", "-q");
            terminal.Woken.TrySetResult();
            await Task.Delay(Wait, token);
            return Text("unexpected completion");
        });
        await using var repl = await CreateAsync([parent, child], terminal);
        var run = repl.RunAsync();
        await terminal.Waiting.Task.WaitAsync(Wait);
        terminal.HandleCancelKey();
        Assert.Equal(0, await run.WaitAsync(Wait));

        Assert.Equal(3, parent.Requests.Length);
        Assert.Contains("ask> next task", _stdout.ToString());
        Assert.Contains("1 unsent draft. Ctrl+R edit, Ctrl+X discard next [follow-up] [#1]", _stderr.ToString());
        Assert.DoesNotContain("follow-up delivered", _stderr.ToString());
    }

    [Theory]
    [InlineData(false, "next prompt")]
    [InlineData(true, "yes")]
    [InlineData(true, "apply the plan")]
    public async Task CtrlCDuringCheckpointStartAbortsThePromptOrPlanEdit(bool offer, string answer)
    {
        TestGit.Run(Project, "init", "-q");
        var tmux = new FakeTmux();
        using var input = new GatedInput("spawn");
        using var terminal = new WakeBarrierTerminal(input, _stdout, _stderr);
        var plan = Path.Combine(Project, ".agents", "plans", "p.md");
        var parent = offer ? new Handler(Agent(), Call("Write", new { file_path = plan, content = "# Plan" }, "w"), Text("planned"))
                           : new Handler(Agent(), Text("spawned"));
        await using var repl = await CreateAsync([parent, BlockedWake(terminal)], terminal, settings: Settings(tmux: true), tmux: tmux, mode: AgentMode.Plan);
        var run = Task.Run(() => repl.RunAsync());
        await input.Reading(2).WaitAsync(Wait);
        var split = await tmux.ChatSplit().WaitAsync(Wait);
        File.AppendAllText(split[Array.IndexOf(split, "tmux-chat") + 2], "@agent-1 go\n");
        await terminal.Woken.Task.WaitAsync(Wait);
        input.Give(answer);
        await terminal.Waiting.Task.WaitAsync(Wait);
        terminal.HandleCancelKey();
        input.Give(null);
        Assert.Equal(0, await run.WaitAsync(Wait));

        Assert.Equal(offer, _stdout.ToString().Contains("Implement in edit mode?", StringComparison.Ordinal));
        Assert.Equal(offer ? 3 : 2, parent.Requests.Length);
        Assert.Equal("plan> ", repl.Prompt);
        using var exclusive = File.Open(Path.Combine(Sessions, "undo.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForkWaitsForChildWakeBeforeTakingTheBranchBaseline(bool picker)
    {
        TestGit.Run(Project, "init", "-q");
        var path = Path.Combine(Project, "wake.txt");
        var tmux = new FakeTmux();
        using var wakeStarted = new ManualResetEventSlim();
        var submit = picker ? "1" : "/fork 1";
        string[] lines = picker ? ["spawn", "/fork", submit, "/diff"] : ["spawn", submit, "/diff"];
        using var input = new ScriptedInput(lines, line =>
        {
            if (line != submit) return;
            // Wake at the prompt or inside the picker. Release the read directly from the child:
            // a delayed test continuation must not turn a timed-out input gate into EOF.
            var split = tmux.Commands.Single(args => args.Contains("tmux-chat"));
            File.AppendAllText(split[Array.IndexOf(split, "tmux-chat") + 2], "@agent-1 go\n");
            Assert.True(wakeStarted.Wait(Wait), _stderr.ToString());
        });
        using var terminal = new WakeBarrierTerminal(input, _stdout, _stderr);
        var handlers = new[] { new Handler(Agent(), Text("spawned")), WakeWriter(terminal, path, wakeStarted.Set), new Handler() };
        await using var repl = await CreateAsync(handlers, terminal, settings: Settings(tmux: true), tmux: tmux, mode: AgentMode.Edit);
        var run = Task.Run(() => repl.RunAsync());
        await terminal.Woken.Task.WaitAsync(Wait);
        Assert.Equal(0, await run.WaitAsync(Wait));
        Assert.True(terminal.Waiting.Task.IsCompleted, _stderr.ToString());
        Assert.Equal("from child wake", File.ReadAllText(path));
        Assert.Contains("Forked through turn 1", _stdout.ToString());
        Assert.Contains("No changes since the session started.", _stdout.ToString());
    }

    [Fact]
    public async Task OverflowOfferReleasesFailedTurnLeaseBeforeAsking()
    {
        TestGit.Run(Project, "init", "-q");
        var offered = false;
        using var input = new ScriptedInput(["prompt", "no"], line =>
        {
            if (line != "no") return;
            using var exclusive = File.Open(Path.Combine(Sessions, "undo.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            offered = true;
        });
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using var repl = await CreateAsync([new Handler(Reject)], terminal);
        Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        Assert.True(offered);
        Assert.Contains("Context too long. Write /handoff", _stderr.ToString());
        Assert.Empty(Directory.GetDirectories(Sessions, "*.undo"));
    }

    [Fact]
    public async Task TheHandoffOffer_WaitsForAChildsWakeRun()
    {
        var tmux = new FakeTmux();
        var wakeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parent = new Handler(async (number, _, token) =>
        {
            switch (number)
            {
                case 1:
                    return Agent();
                case 2:
                    return Text("spawned");
                default:
                    // The notes request: the operator wakes the child meanwhile.
                    var split = await tmux.ChatSplit().WaitAsync(Wait, token);
                    File.AppendAllText(split[Array.IndexOf(split, "tmux-chat") + 2], "@agent-1 go\n");
                    await wakeStarted.Task.WaitAsync(Wait, token);
                    return Text("### Next steps\n- Finish.");
            }
        });
        var child = new Handler(async (number, _, token) =>
        {
            if (number == 1) return Text("ready");
            wakeStarted.TrySetResult();
            await Task.Delay(300, token);
            return Text("woke");
        });
        var screen = new StringWriter();
        var terminal = new ConsoleTerminal(new StringReader("spawn\n/handoff\nn\n"), screen, screen, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([parent, child], terminal, settings: Settings(tmux: true), tmux: tmux))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        string output = screen.ToString();
        int offer = output.IndexOf("Start a fresh session from it?", StringComparison.Ordinal);
        Assert.True(offer > output.IndexOf("woken by chat message #1", StringComparison.Ordinal), output);
        Assert.True(offer > output.LastIndexOf("completed (0 tool calls)", StringComparison.Ordinal), output);
        Assert.Equal(2, output.ReplaceLineEndings("\n").Split('\n').Count(l => l.EndsWith("completed (0 tool calls)", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ThePlanOffer_WaitsForAChildsWakeRun()
    {
        string plan = Path.Combine(Project, ".agents", "plans", "p.md");
        var parent = new Handler(Agent(), Text("spawned"),
            Batch(("Write", new { file_path = plan, content = "# Plan" }, "w"), ("ChatPost", new { text = "go", mentions = new[] { "agent-1" } }, "p")),
            Text("planned"));
        var child = new Handler(async (number, _, token) =>
        {
            if (number == 1) return Text("ready");
            await Task.Delay(300, token);
            return Text("woke");
        });
        var screen = new StringWriter();
        var terminal = new ConsoleTerminal(new StringReader("spawn\nplan it\nn\n"), screen, screen, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([parent, child], terminal, mode: AgentMode.Plan))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        string output = screen.ToString();
        int offer = output.IndexOf("Implement in edit mode?", StringComparison.Ordinal);
        Assert.True(offer > 0, output);
        Assert.True(offer > output.LastIndexOf("completed (0 tool calls)", StringComparison.Ordinal), output);
        Assert.Equal(2, output.ReplaceLineEndings("\n").Split('\n').Count(l => l.EndsWith("completed (0 tool calls)", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AnAutomaticHandoff_EndsTheWakeRunsFirst_CarriesTheBudgetWindowOver_AndCarriesTheChat()
    {
        var parent = new Handler(Agent(), Call("ChatPost", new { text = "go", mentions = new[] { "agent-1" } }, "go"), Reject);
        var child = new Handler(async (number, _, token) =>
        {
            if (number == 1) return Text("ready");
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Text("MUST NOT SHOW");
        });
        var fresh = new Handler(Call("ChatRead", new { }, "read"), Agent(), Call("ChatPost", new { text = "again", mentions = new[] { "agent-2" } }, "again"), Text("final"));
        var freshChild = new Handler(Text("ready 2"));
        var jsonLines = new JsonLinesOutput(_stdout);
        await using (var repl = await CreateAsync([parent, child, fresh, freshChild], jsonLines: jsonLines, settings: Settings(maxWakeRuns: 1)))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go").WaitAsync(Wait));
        }

        var events = _stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement).ToList();
        var types = events.Select(e => e.GetProperty("type").GetString()).ToList();
        int handoff = types.IndexOf("handoff");
        Assert.True(handoff > 0);
        var wake = events.Single(e => e.GetProperty("type").GetString() == "subagentStart" && e.TryGetProperty("wokenBy", out _));
        string wakeAgent = wake.GetProperty("agentId").GetString()!;
        int wakeFinish = events.FindLastIndex(e => e.GetProperty("type").GetString() == "subagentFinish" && e.GetProperty("agentId").GetString() == wakeAgent);
        Assert.True(wakeFinish < handoff);
        Assert.Equal("canceled", events[wakeFinish].GetProperty("outcome").GetString());
        // The fresh session continues the chat: main is told of it, ChatRead returns it, and the new child is agent-2.
        Assert.Contains("You are main. The session chat holds 1 earlier message; ChatRead returns them.", LastUser(fresh.Requests[0]));
        string read = ToolResult(fresh.Requests[1], "read");
        Assert.StartsWith("Agents: main (you, running)\n{\"id\":1,", read);
        Assert.Contains("\"sender\":\"main\",\"mentions\":[\"agent-1\"],\"text\":\"go\"", read);
        string freshId = events[handoff].GetProperty("to").GetString()!;
        Assert.Contains(events, e => e.GetProperty("type").GetString() == "subagentStart" && e.GetProperty("agentId").GetString() == freshId + ".2");
        Assert.Contains("You are agent-2. The session chat holds 1 earlier message; ChatRead returns them.", LastUser(freshChild.Requests[0]));
        Assert.Equal("posted message #2 as main; it is stored, not yet read.", ToolResult(fresh.Requests[3], "again"));
        // The run is one window: the fresh session's mention is over the budget.
        Assert.Single(_stderr.ToString().Split('\n'), l => l.Contains("woken by chat message", StringComparison.Ordinal));
        Assert.Contains("chat: wake budget used up (chat.maxWakeRuns = 1); mentions wake no agent for the rest of the run", _stderr.ToString());
        Assert.Equal("result", types[^1]);
        Assert.Equal("final", events[^1].GetProperty("text").GetString());
    }

    [Fact]
    public async Task AWakeRunsDiagnostics_GoToTheChildsOwnLog()
    {
        var hooks = new RecordingHooks(_ => "{}");
        var parent = new Handler(Agent(), Call("ChatPost", new { text = "wake", mentions = new[] { "agent-1" } }, "wake"), Text("final"));
        var child = new Handler(Text("ready"), Text("woke"));
        var settings = Settings(hooks: new HookSettings(SubagentStop: [new(null, [new(Command: "sub")])]));
        await using (var repl = await CreateAsync([parent, child], settings: settings, hooks: hooks))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go").WaitAsync(Wait));
        }

        static int Hooks(string path) => SessionFiles.Lines(path).Count(l => l.GetProperty("kind").GetString() == "hook");
        Assert.Equal(["SubagentStop", "SubagentStop"], hooks.Events);
        Assert.Equal(2, Hooks(Path.Combine(Sessions, ParentId + ".1.log.jsonl")));
        Assert.Equal(0, Hooks(Path.Combine(Sessions, ParentId + ".log.jsonl")));
    }

    private const string ReviewWorkflowTag = "<cn-context kind=\"review-workflow\">";

    [Fact]
    public async Task ReviewWorkflow_ExplicitFindingCycleAndPartialReportLeaveOnlyTheGapOpen()
    {
        var root = new Handler(Agent(),
            Call("ChatRead", new { issues = "open" }, "list"),
            Call("ChatPost", new { issue_action = "close", issue_id = 1, text = "Fixed; regression passed." }, "close"),
            Call("ChatPost", new { integration = "partial", text = "Regression passed; end-to-end checks still pending." }, "report"),
            Text("done"));
        var child = new Handler(
            Call("ChatPost", new { issue_action = "open", text = "Parser.cs drops input; retain it and add a regression." }, "open"),
            Call("ChatPost", new { issue_action = "assign", issue_id = 1, assignee = "self", text = "Taking parser regression." }, "assign"),
            Call("ChatPost", new { issue_action = "ready", issue_id = 1, text = "Parser regression passed." }, "ready"),
            Call("ChatPost", new { issue_action = "open", text = "End-to-end check pending without fixture; rerun with fixture." }, "gap"),
            Text("checked"));
        await using (var repl = await CreateAsync([root, child]))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("review it"));
        }

        Assert.Contains("\"status\":\"ready\"", ToolResult(root.Requests[2], "list"), StringComparison.Ordinal);
        var limits = new SessionChatLimits(4000, 100, 10);
        using var chat = SessionChat.Open(Chats, ParentId, limits, out var skipped);
        Assert.Equal(0, skipped);
        Assert.Equal("closed", chat.ReadIssue(1, out _)!.Status);
        Assert.Equal(4, Assert.Single(chat.ReadIssues(all: false, afterId: 0, limit: 10)!.Rows).Id);
        Assert.Equal(6, chat.Messages.Count);
        Assert.Equal("partial", Assert.Single(SessionFiles.Lines(chat.FilePath), l => l.GetProperty("t").GetString() == "integration")
            .GetProperty("result").GetString());
    }

    [Theory]
    [InlineData("Read", false, false)]
    [InlineData("ChatPost", true, false)]
    [InlineData("ChatRead", false, true)]
    [InlineData("both", true, true)]
    public async Task ReviewWorkflow_RootUsesOnlyGrantedToolsAndDoesNotAutoPost(string tool, bool post, bool read)
    {
        var root = new Handler(Text("done"), Text("also done"));
        var harness = tool == "both" ? null : new HarnessSettings("custom", Tools: [tool]);
        await using var repl = await CreateAsync([root], settings: Settings() with { Harness = harness });
        Assert.Equal(0, await repl.RunOneShotAsync("review it"));
        Assert.Equal(0, await repl.RunOneShotAsync("continue"));

        var first = LastUser(root.Requests[0]);
        Assert.Equal(post || read, first.Contains(ReviewWorkflowTag, StringComparison.Ordinal));
        Assert.Equal(post, first.Contains("issue_action=open", StringComparison.Ordinal));
        Assert.Equal(post, first.Contains("one integration (passed, failed, partial or not_run)", StringComparison.Ordinal));
        Assert.Equal(read, first.Contains("ChatRead {\"issues\":\"open\"}", StringComparison.Ordinal));
        Assert.DoesNotContain("assignee=self", first, StringComparison.Ordinal);
        Assert.Equal("continue", LastUser(root.Requests[1]));
        Assert.False(File.Exists(SessionChat.PathFor(Chats, ParentId)));
    }

    [Theory]
    [InlineData("/fork 1", true)]
    [InlineData("/rewind 1\nconversation", false)]
    [InlineData("/clear", false)]
    public async Task ReviewWorkflow_FollowsTheDestinationTranscript(string command, bool retained)
    {
        TestGit.Run(Project, "init", "-q");
        var root = new Handler(Text("before"));
        var destination = new Handler(Text("after"));
        using var terminal = new ConsoleTerminal(new StringReader($"review it\n{command}\nnext task\n"), _stdout, _stderr, width: 200);
        await using var repl = await CreateAsync([root, destination], terminal);
        Assert.Equal(0, await repl.RunAsync());

        var original = LastUser(Assert.Single(root.Requests));
        Assert.Contains(ReviewWorkflowTag, original, StringComparison.Ordinal);
        var users = Contents(Assert.Single(destination.Requests), "user");
        Assert.Single(users, text => text.Contains(ReviewWorkflowTag, StringComparison.Ordinal));
        Assert.Equal(!retained, users[^1].Contains(ReviewWorkflowTag, StringComparison.Ordinal));
        if (retained) Assert.Equal(original, users[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewWorkflow_AutomaticHandoffUsesTheEffectiveOverride(bool hasOverride)
    {
        var root = new Handler(Reject);
        var fresh = new Handler(Text("continued"));
        await using var repl = await CreateAsync([root, fresh], systemPrompt: hasOverride ? "literal override" : null);
        Assert.Equal(0, await repl.RunOneShotAsync("review it"));

        Assert.Equal(!hasOverride, LastUser(Assert.Single(root.Requests)).Contains(ReviewWorkflowTag, StringComparison.Ordinal));
        var continuation = LastUser(Assert.Single(fresh.Requests));
        Assert.EndsWith(Handoff.ContinuePrompt, continuation, StringComparison.Ordinal);
        Assert.Equal(!hasOverride, continuation.Contains(ReviewWorkflowTag, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReviewWorkflow_OverrideSuppressesRootAndForkButNotFreshChildOrRetainedHistory()
    {
        var first = new Handler(Text("review answer"));
        await using (var original = await CreateAsync([first]))
        {
            Assert.Equal(0, await original.RunOneShotAsync("review it"));
        }
        var id = ParentId;
        var previous = LastUser(Assert.Single(first.Requests));
        Assert.Contains(ReviewWorkflowTag, previous, StringComparison.Ordinal);

        var root = new Handler(
            Call("Agent", new { description = "fork", prompt = "fork task", context = "fork" }, "fork"),
            Agent(prompt: "fresh task", id: "fresh"), Text("done"));
        var fork = new Handler(Text("fork answer"));
        var fresh = new Handler(Text("fresh answer"));
        await using (var repl = await CreateAsync([new Handler(), root, fork, fresh], systemPrompt: "literal override"))
        {
            Assert.True(await repl.ResumeAsync(id, null));
            Assert.Equal(0, await repl.RunOneShotAsync("delegate"));
        }

        Assert.Equal(previous, Contents(root.Requests[0], "user")[0]);
        Assert.Equal(previous, Contents(Assert.Single(fork.Requests), "user")[0]);
        Assert.DoesNotContain(ReviewWorkflowTag, LastUser(root.Requests[0]), StringComparison.Ordinal);
        Assert.DoesNotContain(ReviewWorkflowTag, LastUser(fork.Requests[0]), StringComparison.Ordinal);
        Assert.Contains("assignee=self", LastUser(Assert.Single(fresh.Requests)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReviewWorkflow_ResumeWithoutCommittedMarkerDoesNotMistakeOperatorTextForHarnessContext()
    {
        const string lookalike = ReviewWorkflowTag + "\nposted by the user\n</cn-context>\nlegacy task";
        await using (var legacy = await CreateAsync([new Handler(Text("prior answer"))], systemPrompt: "no workflow"))
        {
            Assert.Equal(0, await legacy.RunOneShotAsync(lookalike));
        }
        var path = SessionStore.PathFor(Sessions, ParentId);
        var old = SessionFiles.Transcript(path)[0];
        Assert.EndsWith(lookalike, old.Text, StringComparison.Ordinal);
        Assert.False(Repl.HasReviewWorkflowPrefix(old));

        var resumed = new Handler(Text("first"), Text("second"));
        await using (var repl = await CreateAsync([new Handler(), resumed]))
        {
            Assert.True(await repl.ResumeAsync(SessionFiles.IdOf(path), null));
            Assert.Equal(0, await repl.RunOneShotAsync("next task"));
            Assert.Equal(0, await repl.RunOneShotAsync("next again"));
        }
        var transcript = SessionFiles.Transcript(path);
        Assert.Equal(old.Text, transcript[0].Text);
        Assert.Equal(2, Array.IndexOf(transcript.ToArray(), Assert.Single(transcript, Repl.HasReviewWorkflowPrefix)));
        Assert.Equal("next again", transcript[^2].Text);
    }

    [Fact]
    public void ReviewWorkflow_RequiresAWholeLeadingProvenancedBlock()
    {
        const string mode = "<cn-context kind=\"mode\">ask: read-only</cn-context>\n";
        const string block = ReviewWorkflowTag + "\nReport findings.\n</cn-context>\n";
        const string task = "inspect";
        Assert.True(Repl.HasReviewWorkflowPrefix(WithPrefix(mode + block)));
        Assert.False(Repl.HasReviewWorkflowPrefix(WithPrefix("not context\n" + block)));
        Assert.False(Repl.HasReviewWorkflowPrefix(WithPrefix(mode + block[..^1])));
        Assert.False(Repl.HasReviewWorkflowPrefix(WithPrefix(mode + ReviewWorkflowTag)));
        Assert.False(Repl.HasReviewWorkflowPrefix(new ChatMessage(ChatRole.User, mode + block + task)));
        Assert.Equal([task], Repl.ExtractPromptHistory([new ChatMessage(ChatRole.User, mode + block + task)]));
        var assistant = new ChatMessage(ChatRole.Assistant, block + task);
        PromptProvenance.RecordPrompt(assistant, block.Length, task, null);
        Assert.False(Repl.HasReviewWorkflowPrefix(assistant));

        static ChatMessage WithPrefix(string prefix)
        {
            var message = new ChatMessage(ChatRole.User, prefix + task);
            PromptProvenance.RecordPrompt(message, prefix.Length, task, null);
            return message;
        }
    }

    [Theory]
    [InlineData(false, "Bash")]
    [InlineData(true, "run_command")]
    public void ReviewWorkflow_InteractiveRelayUsesRelayFlagsOnce(bool agy, string shell)
    {
        var prompt = Repl.InteractiveChatPromptBlock("agent-1", agy);
        Assert.Single(prompt.Split('\n'), line => line == ReviewWorkflowTag);
        Assert.Contains($"Use {shell},", prompt, StringComparison.Ordinal);
        Assert.Contains("codeninja-chat read --issues open", prompt, StringComparison.Ordinal);
        Assert.Contains("codeninja-chat post --issue ready --issue-id 12", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("issue_action=ready", prompt, StringComparison.Ordinal);
    }

    /// <summary>Records each hook's event; <c>stop</c> gets the number of Stop hooks run so far, this one included.</summary>
    private sealed class RecordingHooks(Func<int, string> stopOutput) : IHookProcessExecutor
    {
        private readonly List<string> _events = [];

        public string[] Events
        {
            get
            {
                lock (_events) return _events.ToArray();
            }
        }

        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds,
            CancellationToken cancellationToken = default)
        {
            string name = JsonDocument.Parse(stdinPayload).RootElement.GetProperty("hook_event_name").GetString()!;
            int stops;
            lock (_events)
            {
                _events.Add(name);
                stops = _events.Count(e => e == "Stop");
            }

            string output = name == "Stop" ? stopOutput(stops) : "{}";
            return Task.FromResult(new HookProcessOutput(0, output, "", false, TimeSpan.Zero));
        }
    }

    /// <summary>
    /// Input that gives its first line at once and each later one only once <see cref="Give"/> supplies it (null for the
    /// end of input). <see cref="Reading"/> of n completes when read n (counting from 1) begins.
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

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not met");
            await Task.Delay(20);
        }
    }

    private static byte[] ReadBytesShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }

    /// <summary>Input that gives its lines in order, calling <c>onRead</c> with each as it is read; then the end of input.</summary>
    private sealed class ScriptedInput(string[] lines, Action<string> onRead) : TextReader
    {
        private int _next;

        public override string? ReadLine()
        {
            if (_next >= lines.Length) return null;
            string line = lines[_next++];
            onRead(line);
            return line;
        }
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>Keys typed while the test runs: <see cref="Available"/> only once typed; a read waits for one.</summary>
    private sealed class LiveKeys
    {
        private readonly BlockingCollection<ConsoleKeyInfo> _keys = new();

        public void Type(string text)
        {
            foreach (char c in text) _keys.Add(new ConsoleKeyInfo(c, 0, false, false, false));
        }

        public void Press(ConsoleKeyInfo key) => _keys.Add(key);

        public bool Available() => _keys.Count > 0;

        public ConsoleKeyInfo Read() => _keys.TryTake(out var key, Wait) ? key : throw new InvalidOperationException("no key");

        public Task Drained() => Until(() => _keys.Count == 0);
    }

    /// <summary>A tmux whose <c>split-window</c> opens <c>%1</c>, <c>%2</c>, …; every command is recorded.</summary>
    private sealed class FakeTmux : ITmuxRunner
    {
        private readonly TaskCompletionSource<string[]> _chat = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _opened;

        public ConcurrentQueue<string[]> Commands { get; } = new();

        public Task<string[]> ChatSplit() => _chat.Task;

        public Task<TmuxResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            var args = arguments.ToArray();
            Commands.Enqueue(args);
            if (args[0] != "split-window") return Task.FromResult(TmuxResult.Success());
            if (args.Contains("tmux-chat")) _chat.TrySetResult(args);
            return Task.FromResult(TmuxResult.Success("%" + Interlocked.Increment(ref _opened) + " 100\n"));
        }
    }
}
