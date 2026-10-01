using System.Net;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Prompts;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tools;
using CodeNinja.Tests.Mcp;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

public sealed class ReplSubagentTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-subagent-").FullName;
    private string Project => Path.Combine(_root, "project");
    private string Home => Path.Combine(_root, "home");
    private string Sessions => Path.Combine(_root, "sessions");
    private readonly List<(Profile Profile, ISet<string> Ids, Handler Handler)> _clients = [];
    private readonly StringWriter _stdout = new();
    private readonly StringWriter _stderr = new();
    private int _mapBuilds;
    private RepoMapSnapshot _map = RepoMapSnapshot.Empty;
    private const string ChildPrompt = "You are a fresh sub-agent working on an independent delegated task. " +
        "You have no parent conversation history. Complete the task using the available tools and return a final answer " +
        "for the parent agent. Respect the supplied mode and write scope. You cannot spawn further sub-agents.";

    public void Dispose() => Directory.Delete(_root, true);

    private static Settings Settings(int max = 10000, HookSettings? hooks = null) => new(
        DefaultProfile: "parent", Profiles: new(StringComparer.OrdinalIgnoreCase)
        {
            ["parent"] = new(ModelId: "parent-model", Provider: new("https://example.com/v1", "key"), PromptVariant: "glm"),
            ["child"] = new(ModelId: "child-model", Provider: new("https://example.com/v1", "key"), PromptVariant: "qwen")
        }, Tools: new(MaxResultChars: max), Hooks: hooks);

    private Repl Create(Handler parent, Handler[] children, AgentMode mode = AgentMode.Ask, Settings? settings = null,
        IHookProcessExecutor? executor = null, bool defer = false, bool interactive = false, ITerminal? terminalOverride = null)
    {
        Directory.CreateDirectory(Project);
        File.WriteAllText(Path.Combine(Project, "map.py"), "def FrozenMap(): pass\n");
        settings ??= Settings();
        var handlers = new Queue<Handler>(new[] { parent }.Concat(children));
        ITerminal terminal = terminalOverride ?? (interactive
            ? new ConsoleTerminal(new StringReader("task\n/exit\n"), _stdout, _stderr) { ReasoningVisible = true }
            : new OneShotTerminal(_stdout, _stderr) { ReasoningVisible = true });
        return new Repl(Project, settings, settings.Profiles!["parent"], terminal,
            sessionClientFactory: (profile, ids) =>
            {
                lock (handlers)
                {
                    var handler = handlers.Dequeue();
                    _clients.Add((profile, ids, handler));
                    return new ChatCompletionsClient(new HttpClient(handler), profile, sessionCallIds: ids, disposeHttpClient: true);
                }
            }, sessionFolder: Sessions, initialMode: mode, profileName: "parent", hookExecutor: executor,
            userHomeOverride: Home, deferRepoMap: defer,
            repoMapFactory: async (root, budget, token) => { ++_mapBuilds; _map = await Repl.BuildRepoMapAsync(root, budget, token); return _map; });
    }

    private sealed class Handler(params string[] rounds) : HttpMessageHandler
    {
        private readonly Queue<string> _rounds = new(rounds);
        public List<JsonElement> Requests { get; } = [];
        public Action<int, CancellationToken>? OnRequest { get; init; }
        public Func<int, CancellationToken, Task>? OnRequestAsync { get; init; }
        public bool Disposed { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement.Clone());
            OnRequest?.Invoke(Requests.Count, cancellationToken);
            if (OnRequestAsync is not null) await OnRequestAsync(Requests.Count, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            string response = _rounds.Count > 0 ? _rounds.Dequeue() : Text("root answer");
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + response + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }

    private static string Text(string content) => JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content } } } });
    private static string Call(string name, object arguments, string id = "call", string? content = null, string? reasoning = null) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content, reasoning_content = reasoning,
            tool_calls = new[] { new { index = 0, id, type = "function", function = new { name, arguments = JsonSerializer.Serialize(arguments) } } } } } } });
    private static string Agent(object? options = null) => Call("Agent", options ?? new { description = "inspect repository", prompt = "independent task" }, "spawn");
    private static JsonElement[] Messages(JsonElement request, string role) => request.GetProperty("messages").EnumerateArray()
        .Where(m => m.GetProperty("role").GetString() == role).ToArray();
    private static string Prefix(JsonElement request) => Assert.Single(Messages(request, "system")).GetProperty("content").GetString()!;
    private static string Result(JsonElement request) => Messages(request, "tool")[^1].GetProperty("content").GetString()!;
    private static JsonElement[] Lines(string path) => File.ReadLines(path).Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task FreshChildUsesIndependentHistoryFullFrozenPrefixAndToolsAndReturnsOnlyFinalText(bool explicitFresh, bool interactive)
    {
        Directory.CreateDirectory(Project);
        File.WriteAllText(Path.Combine(Project, "AGENTS.md"), "PROJECT INSTRUCTIONS");
        Directory.CreateDirectory(Path.Combine(Home, ".claude"));
        File.WriteAllText(Path.Combine(Home, ".claude", "CLAUDE.md"), "USER INSTRUCTIONS");
        string skillDir = Directory.CreateDirectory(Path.Combine(Project, ".agents", "skills", "test")).FullName;
        File.WriteAllText(Path.Combine(skillDir, "SKILL.md"), "---\nname: test\ndescription: FROZEN SKILL CATALOG\n---\nPRIVATE SKILL BODY");
        string file = Path.Combine(Project, "read.txt");
        File.WriteAllText(file, "file text");
        var parent = new Handler(Agent(explicitFresh ? new { description = "inspect", prompt = "independent task", context = "fresh" } : null), Text("root answer"));
        var child = new Handler(Call("Read", new { file_path = file }, "child-read", "CHILD INTERMEDIATE", "CHILD REASONING"), Text("CHILD FINAL"));
        using var repl = Create(parent, [child], interactive: interactive);
        repl.Session.CommitUserMessage(new(ChatRole.User, "PARENT PRIVATE PROMPT"));
        repl.Session.CommitAssistantExchange(new(ChatRole.Assistant, "PARENT PRIVATE ANSWER"));
        Assert.Equal(0, interactive ? await repl.RunAsync() : await repl.RunOneShotAsync("task"));
        Assert.Equal("CHILD FINAL", Result(parent.Requests[^1]));
        Assert.Equal(1, _mapBuilds);
        Assert.Same(_map, repl.Session.RepoMap);
        Assert.All(child.Requests, request =>
        {
            Assert.DoesNotContain("PARENT PRIVATE", request.GetRawText());
            Assert.Equal(parent.Requests[0].GetProperty("tools").GetRawText(), request.GetProperty("tools").GetRawText());
            Assert.Contains("Agent", request.GetProperty("tools").GetRawText());
            string prefix = Prefix(request);
            Assert.StartsWith(PromptVariants.GetVariant("glm").Trim(), prefix);
            Assert.Contains(ChildPrompt, prefix);
            Assert.True(prefix.IndexOf(ChildPrompt, StringComparison.Ordinal) < prefix.IndexOf("PROJECT INSTRUCTIONS", StringComparison.Ordinal));
            Assert.Contains("USER INSTRUCTIONS", prefix);
            Assert.Contains("FROZEN SKILL CATALOG", prefix);
            Assert.DoesNotContain("PRIVATE SKILL BODY", prefix);
            Assert.EndsWith(_map.Text, prefix);
        });
        Assert.Single(child.Requests.Select(Prefix).Distinct());
        string task = Assert.Single(Messages(child.Requests[0], "user")).GetProperty("content").GetString()!;
        Assert.Contains("<cn-context kind=\"git\">", task);
        Assert.Contains("Git status unavailable:", task); // Hermetic project has no .git.
        Assert.EndsWith("independent task", task);
        Assert.DoesNotContain("CHILD", _stdout.ToString());
        Assert.DoesNotContain("CHILD", _stderr.ToString());
        Assert.Contains("started:", _stderr.ToString());
        Assert.Contains("1 tool call(s)", _stderr.ToString());
        Assert.Contains("completed (1 tool call(s))", _stderr.ToString());
        if (!interactive) Assert.Equal("root answer" + Environment.NewLine, _stdout.ToString());
        Assert.NotSame(_clients[0].Ids, _clients[1].Ids);
        Assert.True(child.Disposed);
        Assert.False(parent.Disposed);
        string parentId = repl.Session.SessionId;
        string childPath = Path.Combine(Sessions, parentId + ".1.jsonl");
        var (store, loaded) = SessionStore.Open(childPath);
        using (store)
        {
            Assert.Equal(parentId, loaded.Header.ParentId);
            Assert.Equal("spawn", loaded.Header.SpawnCallId);
            Assert.Equal(parentId + ".1", loaded.Header.SessionId);
            Assert.Equal(PrefixHashes.Hash(ChildPrompt), loaded.Header.Prefix.TypePrompt);
            Assert.DoesNotContain("PARENT PRIVATE", string.Concat(loaded.Units.SelectMany(u => u.Messages).Select(m => m.Text)));
        }
        repl.Dispose();
        var spawned = Assert.Single(Lines(repl.SessionFilePath), line => line.TryGetProperty("kind", out var kind) && kind.GetString() == "childSpawned");
        Assert.Equal(parentId + ".1", spawned.GetProperty("childId").GetString());
        Assert.Equal("spawn", spawned.GetProperty("spawnCallId").GetString());
    }

    [Fact]
    public async Task IterationExhaustionReturnsErrorInsteadOfIntermediateText()
    {
        var parent = new Handler(Agent(), Text("root answer"));
        var child = new Handler(Call("Glob", new { pattern = "*" }, content: "INTERMEDIATE FIRST"),
            Call("Glob", new { pattern = "*" }, id: "unanswered", content: "INTERMEDIATE LAST"));
        var settings = Settings() with { Tools = new(MaxIterations: 1), Providers = new(MaxRepairs: 0) };
        using var repl = Create(parent, [child], settings: settings);
        Assert.Equal(0, await repl.RunOneShotAsync("go"));
        string result = Result(parent.Requests[^1]);
        Assert.Equal("error: child reached the tool iteration limit without a final answer", result);
        Assert.DoesNotContain("INTERMEDIATE", result + _stdout + _stderr);
        Assert.DoesNotContain("completed", _stderr.ToString());
        Assert.True(child.Disposed);
        var (store, loaded) = SessionStore.Open(Path.Combine(Sessions, repl.Session.SessionId + ".1.jsonl"));
        using (store)
        {
            var last = Assert.IsType<AssistantExchangeUnit>(loaded.Units[^1]);
            Assert.NotEmpty(last.Messages[0].Contents.OfType<FunctionCallContent>());
            Assert.Contains(last.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>(),
                result => result.Result?.ToString() == TurnLoop.NotExecutedResult);
        }
    }

    [Fact]
    public async Task ChildPrefixUsesFrozenInstructionsWithoutReadingNewlyLockedFile()
    {
        Directory.CreateDirectory(Project);
        string path = Path.Combine(Project, "AGENTS.md");
        File.WriteAllText(path, "FROZEN INSTRUCTIONS");
        var parent = new Handler(Agent());
        var child = new Handler(Text("done"));
        using var repl = Create(parent, [child]);
        // Exclusive sharing reliably makes File.ReadAllText fail on all supported platforms.
        using var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Throws<IOException>(() => File.ReadAllText(path));
        Assert.Equal(0, await repl.RunOneShotAsync("go"));
        Assert.Equal("done", Result(parent.Requests[^1]));
        Assert.Contains("FROZEN INSTRUCTIONS", Prefix(Assert.Single(child.Requests)));
    }

    private sealed class ThrowingStatusWriter(string marker) : StringWriter
    {
        public override void WriteLine(string? value)
        {
            if (value?.StartsWith("Agent ", StringComparison.Ordinal) == true && value.Contains(marker, StringComparison.Ordinal))
                throw new IOException("status write failed");
            base.WriteLine(value);
        }
    }

    [Theory]
    [InlineData("started:")]
    [InlineData("tool call(s)")]
    [InlineData("completed")]
    public async Task ThrowingStatusWriterStillDisposesChildProvider(string marker)
    {
        var parent = new Handler(Agent());
        var child = new Handler(Call("Glob", new { pattern = "*" }), Text("child final"));
        using var terminal = new OneShotTerminal(_stdout, new ThrowingStatusWriter(marker));
        using var repl = Create(parent, [child], terminalOverride: terminal);
        Assert.Equal(0, await repl.RunOneShotAsync("go"));
        Assert.StartsWith("error:", Result(parent.Requests[^1]));
        Assert.Contains("status write failed", Result(parent.Requests[^1]));
        Assert.True(child.Disposed);
        Assert.False(parent.Disposed);
        // Child transcript locks are also released even when reporting completion throws.
        var (store, _) = SessionStore.Open(Path.Combine(Sessions, repl.Session.SessionId + ".1.jsonl"));
        store.Dispose();
    }

    [Fact]
    public async Task SimultaneousChildrenHaveDistinctMetadataResultsAndProviderOwnership()
    {
        string spawnBatch = JsonSerializer.Serialize(new { choices = new[] { new { delta = new
        {
            tool_calls = new[] { "a", "b" }.Select((name, index) => new
            {
                index, id = "spawn-" + name, type = "function",
                function = new { name = "Agent", arguments = JsonSerializer.Serialize(new { description = "inspect " + name, prompt = "task-" + name }) }
            }).ToArray()
        } } } });
        int arrived = 0;
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Rendezvous(int _, CancellationToken token)
        {
            if (Interlocked.Increment(ref arrived) == 2) bothStarted.TrySetResult();
            return bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        }
        var first = new Handler(Text("first child result")) { OnRequestAsync = Rendezvous };
        var second = new Handler(Text("second child result")) { OnRequestAsync = Rendezvous };
        var parent = new Handler(spawnBatch);
        using var repl = Create(parent, [first, second]);
        Assert.Equal(0, await repl.RunOneShotAsync("go"));
        Assert.Equal(2, arrived);
        var results = Messages(parent.Requests[^1], "tool").ToDictionary(
            m => m.GetProperty("tool_call_id").GetString()!, m => m.GetProperty("content").GetString());
        Assert.Equal(new[] { "first child result", "second child result" }, results.Values.OrderBy(v => v));
        var spawnIds = new List<string>();
        foreach (int suffix in new[] { 1, 2 })
        {
            string id = repl.Session.SessionId + "." + suffix;
            var (store, loaded) = SessionStore.Open(Path.Combine(Sessions, id + ".jsonl"));
            using (store)
            {
                Assert.Equal(id, loaded.Header.SessionId);
                Assert.Equal(repl.Session.SessionId, loaded.Header.ParentId);
                string spawn = loaded.Header.SpawnCallId!;
                spawnIds.Add(spawn);
                Assert.EndsWith("task-" + spawn[^1], loaded.Units.SelectMany(u => u.Messages).Single(m => m.Role == ChatRole.User).Text);
                Assert.Equal(results[spawn], loaded.Units.SelectMany(u => u.Messages).Last(m => m.Role == ChatRole.Assistant).Text);
            }
        }
        Assert.Equal(new[] { "spawn-a", "spawn-b" }, spawnIds.OrderBy(id => id));
        Assert.NotSame(_clients[1].Ids, _clients[2].Ids);
        Assert.True(first.Disposed);
        Assert.True(second.Disposed);
        Assert.False(parent.Disposed);
        repl.Dispose();
        var events = Lines(repl.SessionFilePath).Where(line => line.TryGetProperty("kind", out var kind) && kind.GetString() == "childSpawned").ToArray();
        Assert.Equal(2, events.Length);
        Assert.Equal(2, events.Select(e => e.GetProperty("childId").GetString()).Distinct().Count());
        Assert.Equal(spawnIds.OrderBy(id => id), events.Select(e => e.GetProperty("spawnCallId").GetString()).OrderBy(id => id));
    }

    [Theory]
    [InlineData(AgentMode.Plan, "Write")]
    [InlineData(AgentMode.Plan, "Edit")]
    [InlineData(AgentMode.Edit, "Write")]
    [InlineData(AgentMode.Edit, "Edit")]
    public async Task EmptyChildWriteScopeBlocksWriteAndEditWithoutChangingExistingBytes(AgentMode mode, string tool)
    {
        string path = Path.Combine(Project, ".agents", "plans", "existing.md");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] original = Encoding.UTF8.GetBytes("original\r\nbytes\n");
        File.WriteAllBytes(path, original);
        object args = tool == "Write" ? new { file_path = path, content = "mutated" }
            : new { file_path = path, old_string = "original", new_string = "mutated" };
        var parent = new Handler(Agent(new { description = "test", prompt = "task", writeScope = Array.Empty<string>() }));
        var child = new Handler(Call(tool, args), Text("done"));
        using var repl = Create(parent, [child], mode);
        Assert.Equal(0, await repl.RunOneShotAsync("go"));
        string result = Result(child.Requests[^1]);
        Assert.True(result.StartsWith("error:") || result.StartsWith("tool call blocked:"));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Contains("<cn-context kind=\"writeScope\">[]</cn-context>", Assert.Single(Messages(child.Requests[0], "user")).GetProperty("content").GetString());
    }

    [Fact]
    public async Task ChildSkillActivationPreservesBodyAboveOutputCap()
    {
        string body = "PRIVATE SKILL BODY " + new string('s', 1000) + "\r\n\r\n";
        string folder = Directory.CreateDirectory(Path.Combine(Project, ".agents", "skills", "large")).FullName;
        File.WriteAllText(Path.Combine(folder, "SKILL.md"), "---\nname: large\ndescription: Large test skill\n---\n" + body);
        var child = new Handler(Call("Skill", new { name = "large" }), Text("done"));
        using var repl = Create(new Handler(Agent()), [child], settings: Settings(max: 30));
        Assert.Equal(0, await repl.RunOneShotAsync("go"));
        string activated = Result(child.Requests[^1]);
        Assert.StartsWith("Skill activated:", activated);
        Assert.EndsWith(body, activated);
        Assert.DoesNotContain("output truncated", activated);
        Assert.DoesNotContain(body, Prefix(child.Requests[^1]));
        Assert.False(Directory.Exists(Path.Combine(Sessions, repl.Session.SessionId + ".1.spill")));
    }

    [Fact]
    public async Task ChildMcpToolUsesSharedConnectionAndChildHookIdentityWithoutDisposingParentConnection()
    {
        using var fixture = new StdioMcpFixture(annotations: new() { ["echo"] = true });
        var executor = new Executor();
        var hooks = new HookSettings(PreToolUse: [new("mcp__server__.*", [new(Command: "pre")])],
            PostToolUse: [new("mcp__server__.*", [new(Command: "post")])]);
        var settings = Settings(hooks: hooks) with { Mcp = new(new() { ["server"] = fixture.Settings }, ConnectTimeout: 3) };
        var child = new Handler(Call("mcp__server__echo", new { value = "child" }), Text("child done"));
        var parent = new Handler(Agent(), Call("mcp__server__echo", new { value = "parent" }), Text("root done"));
        using var repl = Create(parent, [child], settings: settings, executor: executor);
        Assert.Equal(0, await repl.RunOneShotAsync("go"));
        Assert.Contains("echo:child", Result(child.Requests[^1]));
        Assert.Contains("echo:parent", Result(parent.Requests[^1]));
        Assert.True(fixture.Running);
        Assert.All(child.Requests, request => Assert.Equal(parent.Requests[0].GetProperty("tools").GetRawText(), request.GetProperty("tools").GetRawText()));
        Assert.Contains("mcp__server__echo", child.Requests[0].GetProperty("tools").GetRawText());
        Assert.Single(fixture.Messages, message => message.TryGetProperty("method", out var method) && method.GetString() == "initialize");
        var calls = fixture.Messages.Where(message => message.TryGetProperty("method", out var method) && method.GetString() == "tools/call").ToArray();
        Assert.Equal(new[] { "child", "parent" }, calls.Select(c => c.GetProperty("params").GetProperty("arguments").GetProperty("value").GetString()));
        var childHooks = executor.Calls.Where(c => c.Payload.GetProperty("session_id").GetString() == repl.Session.SessionId + ".1").ToArray();
        Assert.Equal(new[] { "pre", "post" }, childHooks.Select(c => c.Command));
        Assert.All(childHooks, c =>
        {
            Assert.Equal("mcp__server__echo", c.Payload.GetProperty("tool_name").GetString());
            Assert.Equal(Path.Combine(Sessions, repl.Session.SessionId + ".1.jsonl"), c.Payload.GetProperty("transcript_path").GetString());
        });
        Assert.True(child.Disposed);
        Assert.False(parent.Disposed);
        repl.Dispose();
        Assert.False(fixture.Running);
    }

    [Fact]
    public async Task FreshTaskCapturesActualGitStatus()
    {
        Directory.CreateDirectory(Project);
        using var git = Process.Start(new ProcessStartInfo("git")
        {
            WorkingDirectory = Project, ArgumentList = { "init", "-q" },
            RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        await git.WaitForExitAsync();
        Assert.Equal(0, git.ExitCode);
        File.WriteAllText(Path.Combine(Project, "untracked.txt"), "status marker");
        var child = new Handler(Text("done"));
        using var repl = Create(new Handler(Agent()), [child]);
        Assert.Equal(0, await repl.RunOneShotAsync("go"));
        string task = Assert.Single(Messages(child.Requests[0], "user")).GetProperty("content").GetString()!;
        Assert.Contains("?? untracked.txt", task);
        Assert.DoesNotContain("Git status unavailable", task);
    }

    [Fact]
    public async Task FreshTaskBoundsLargeGitStatus()
    {
        Directory.CreateDirectory(Project);
        using var git = Process.Start(new ProcessStartInfo("git")
        {
            WorkingDirectory = Project, ArgumentList = { "init", "-q" },
            RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        await git.WaitForExitAsync();
        Assert.Equal(0, git.ExitCode);
        for (int i = 0; i < 300; i++)
            File.WriteAllText(Path.Combine(Project, $"untracked-{i:D3}-{new string('x', 80)}.txt"), "");
        var child = new Handler(Text("done"));
        using var repl = Create(new Handler(Agent()), [child]);
        Assert.Equal(0, await repl.RunOneShotAsync("go"));
        string task = Assert.Single(Messages(child.Requests[0], "user")).GetProperty("content").GetString()!;
        int start = task.IndexOf("<cn-context kind=\"git\">", StringComparison.Ordinal);
        int end = task.IndexOf("</cn-context>", start, StringComparison.Ordinal);
        string block = task[start..end];
        Assert.Contains("[git status truncated]", block);
        Assert.InRange(block.Length, 16_384, 16_384 + 100);
    }

    [Theory]
    [InlineData("description")]
    [InlineData("prompt")]
    [InlineData("writeScope")]
    public async Task BlankInputsFailWithoutRunningChild(string field)
    {
        var args = new Dictionary<string, object?> { ["description"] = "test", ["prompt"] = "task" };
        args[field] = field == "writeScope" ? new[] { "src/**", "  " } : "   ";
        var parent = new Handler(Agent(args));
        using var repl = Create(parent, []);
        Assert.Equal(0, await repl.RunOneShotAsync("go"));
        Assert.StartsWith("error: Agent", Result(parent.Requests[^1]));
        Assert.Contains("nonempty", Result(parent.Requests[^1]));
        Assert.Single(_clients);
        Assert.Empty(Directory.EnumerateFiles(Sessions, repl.Session.SessionId + ".*.jsonl"));
    }

    [Fact]
    public async Task ExplicitProfileIsRecordedUnderItsConfiguredName()
    {
        var parent = new Handler(Agent(new { description = "test", prompt = "task", model = "CHILD" }));
        var child = new Handler(Text("answer"));
        using var repl = Create(parent, [child]);
        Assert.Equal(0, await repl.RunOneShotAsync("go"));
        Assert.Equal("child-model", _clients[1].Profile.ModelId);
        var (store, loaded) = SessionStore.Open(Path.Combine(Sessions, repl.Session.SessionId + ".1.jsonl"));
        using (store) Assert.Equal("child", loaded.Header.Profile);
        Assert.Contains("(profile 'child')", _stderr.ToString());
    }

    [Theory]
    [InlineData("fork")]
    [InlineData("type")]
    [InlineData("profile")]
    [InlineData("unknown context")]
    public async Task UnsupportedOptionsFailWithoutRunningChild(string option)
    {
        var args = new Dictionary<string, object?> { ["description"] = "test", ["prompt"] = "task" };
        args[option switch { "type" => "subagent_type", "profile" => "model", _ => "context" }] = option == "type" ? "reviewer" : option == "profile" ? "unknown" : option;
        var parent = new Handler(Agent(args));
        using var repl = Create(parent, []);
        Assert.Equal(0, await repl.RunOneShotAsync("go"));
        Assert.StartsWith("error:", Result(parent.Requests[^1]));
        Assert.Single(_clients);
        Assert.Empty(Directory.EnumerateFiles(Sessions, repl.Session.SessionId + ".*.jsonl"));
    }

    [Fact]
    public async Task ExplicitProfileAppliesOnlyToChild()
    {
        var parent = new Handler(Agent(new { description = "test", prompt = "task", model = "child" }));
        var child = new Handler(Text("answer"));
        using var repl = Create(parent, [child]);
        Assert.Equal(0, await repl.RunOneShotAsync("go"));
        Assert.Equal("parent-model", repl.CurrentProfile.ModelId);
        Assert.Equal("parent", repl.CurrentProfileName);
        Assert.Equal("child-model", _clients[1].Profile.ModelId);
        Assert.Equal("child-model", child.Requests[0].GetProperty("model").GetString());
        Assert.StartsWith(PromptVariants.GetVariant("qwen").Trim(), Prefix(child.Requests[0]));
    }

    [Fact]
    public async Task ChildCannotSpawnDespiteAgentRemainingVisible()
    {
        var parent = new Handler(Agent());
        var child = new Handler(Agent(), Text("depth tested"));
        using var repl = Create(parent, [child]);
        Assert.Equal(0, await repl.RunOneShotAsync("go"));
        Assert.StartsWith("tool call blocked:", Result(child.Requests[^1]));
        Assert.Contains("depth one", Result(child.Requests[^1]));
        Assert.Contains("Agent", child.Requests[^1].GetProperty("tools").GetRawText());
        Assert.Equal(2, _clients.Count);
        Assert.Equal("depth tested", Result(parent.Requests[^1]));
    }

    [Theory]
    [InlineData(AgentMode.Ask, ".agents/plans/allowed.md", false)]
    [InlineData(AgentMode.Plan, ".agents/plans/allowed.md", true)]
    [InlineData(AgentMode.Plan, ".agents/plans/outside.md", false)]
    [InlineData(AgentMode.Plan, "src/allowed.cs", false)]
    [InlineData(AgentMode.Edit, "src/allowed.cs", true)]
    [InlineData(AgentMode.Edit, "src/outside.cs", false)]
    public async Task ChildInheritsModeAndScopeConstrainsPlanAndEditWrites(AgentMode mode, string relative, bool allowed)
    {
        var parent = new Handler(Agent(new { description = "test", prompt = "task", writeScope = new[] { ".agents/plans/allowed.md", "src/allowed.cs" } }));
        var child = new Handler(Call("Write", new { file_path = Path.Combine(Project, relative), content = "written" }), Text("write tested"));
        using var repl = Create(parent, [child], mode);
        Assert.Equal(0, await repl.RunOneShotAsync("go"));
        Assert.Equal(allowed, File.Exists(Path.Combine(Project, relative)));
        Assert.Equal(!allowed, Result(child.Requests[^1]).StartsWith("error:") || Result(child.Requests[^1]).StartsWith("tool call blocked:"));
        Assert.Contains(mode.ContextBlock(), Assert.Single(Messages(child.Requests[0], "user")).GetProperty("content").GetString());
        Assert.Contains("<cn-context kind=\"writeScope\">", Assert.Single(Messages(child.Requests[0], "user")).GetProperty("content").GetString());
    }

    [Fact]
    public async Task FinalOutputUsesParentTruncationAndAbsoluteSpillAndExcludesIntermediateReasoning()
    {
        string answer = new('z', 1000);
        var parent = new Handler(Agent());
        var child = new Handler(Call("Glob", new { pattern = "*" }, content: "INTERMEDIATE", reasoning: "REASONING"), Text(answer));
        using var repl = Create(parent, [child], settings: Settings(max: 30));
        Assert.Equal(0, await repl.RunOneShotAsync("go"));
        string result = Result(parent.Requests[^1]);
        Assert.StartsWith(answer[..30] + "\n[output truncated:", result);
        string spill = result[(result.IndexOf("saved to ", StringComparison.Ordinal) + 9)..^1];
        Assert.True(Path.IsPathFullyQualified(spill));
        Assert.Equal(answer, File.ReadAllText(spill));
        Assert.DoesNotContain("INTERMEDIATE", result);
        Assert.DoesNotContain("REASONING", result);
        Assert.DoesNotContain(answer, _stdout.ToString());
        Assert.DoesNotContain(answer, _stderr.ToString());
    }

    [Fact]
    public async Task ChildFailureBecomesNormalErrorWithoutPartialAnswerLeak()
    {
        var parent = new Handler(Agent());
        var child = new Handler(Call("Glob", new { pattern = "*" }, content: "PARTIAL ANSWER", reasoning: "PRIVATE REASONING"))
        { OnRequest = (count, _) => { if (count == 2) throw new IOException("scripted child failure"); } };
        using var repl = Create(parent, [child]);
        Assert.Equal(0, await repl.RunOneShotAsync("go"));
        Assert.Contains("error: child failed: scripted child failure", Result(parent.Requests[^1]));
        Assert.DoesNotContain("PARTIAL ANSWER", _stdout.ToString() + _stderr.ToString());
        Assert.DoesNotContain("PRIVATE REASONING", _stdout.ToString() + _stderr.ToString());
        Assert.True(child.Disposed);
        Assert.Contains("failed (1 tool call(s))", _stderr.ToString());
    }

    [Fact]
    public async Task RootCancellationReachesChildAndReturnsCancelledToolResult()
    {
        using var cancel = new CancellationTokenSource();
        CancellationToken observed = default;
        var parent = new Handler(Agent());
        var child = new Handler(Text("MUST NOT LEAK"))
        { OnRequest = (_, token) => { observed = token; cancel.Cancel(); token.ThrowIfCancellationRequested(); } };
        using var repl = Create(parent, [child]);
        Assert.Equal(1, await repl.RunOneShotAsync("go", cancel.Token));
        Assert.True(observed.IsCancellationRequested);
        Assert.DoesNotContain("MUST NOT LEAK", _stdout.ToString() + _stderr.ToString());
        Assert.Contains("cancelled", _stderr.ToString());
        Assert.True(child.Disposed);
        Assert.Contains(repl.Session.Transcript.SelectMany(m => m.Contents).OfType<FunctionResultContent>(), r => r.Result?.ToString() == "error: cancelled");
    }

    [Fact]
    public async Task ResumeNumbersAfterExistingChildrenAndPreservesTheirBytes()
    {
        string id;
        string firstPath;
        using (var first = Create(new Handler(Agent()), [new Handler(Text("first child"))]))
        {
            Assert.Equal(0, await first.RunOneShotAsync("first"));
            id = first.Session.SessionId;
            firstPath = Path.Combine(Sessions, id + ".1.jsonl");
        }
        byte[] firstBytes = File.ReadAllBytes(firstPath);
        string highPath = Path.Combine(Sessions, id + ".7.jsonl");
        File.WriteAllText(highPath, "existing bytes");
        using var resumed = Create(new Handler(), [new Handler(Agent()), new Handler(Text("next child"))], defer: true);
        // Resume creates its own replacement parent provider in addition to the placeholder provider.
        Assert.True(await resumed.ResumeAsync(id, null));
        Assert.Equal(0, await resumed.RunOneShotAsync("next"));
        Assert.Equal(firstBytes, File.ReadAllBytes(firstPath));
        Assert.Equal("existing bytes", File.ReadAllText(highPath));
        Assert.True(File.Exists(Path.Combine(Sessions, id + ".8.jsonl")));
        resumed.Dispose();
        Assert.Equal(2, Lines(resumed.SessionFilePath).Count(line => line.TryGetProperty("kind", out var kind) && kind.GetString() == "childSpawned"));
    }

    private sealed class Executor : IHookProcessExecutor
    {
        public List<(string Command, JsonElement Payload)> Calls { get; } = [];
        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds, CancellationToken cancellationToken = default)
        {
            Calls.Add((command, JsonDocument.Parse(stdinPayload).RootElement.Clone()));
            return Task.FromResult(new HookProcessOutput(0, "{}", "", false, TimeSpan.Zero));
        }
    }

    [Fact]
    public async Task ChildUsesToolHooksWithChildIdentityButDoesNotFireRootPromptOrStopHooks()
    {
        var executor = new Executor();
        var hooks = new HookSettings(UserPromptSubmit: [new("*", [new(Command: "submit")])],
            Stop: [new("*", [new(Command: "stop")])], PreToolUse: [new("*", [new(Command: "pre")])],
            PostToolUse: [new("*", [new(Command: "post")])]);
        using var repl = Create(new Handler(Agent()), [new Handler(Call("Glob", new { pattern = "*" }), Text("done"))],
            settings: Settings(hooks: hooks), executor: executor);
        Assert.Equal(0, await repl.RunOneShotAsync("go"));
        Assert.Single(executor.Calls, c => c.Command == "submit");
        Assert.Single(executor.Calls, c => c.Command == "stop");
        var childHooks = executor.Calls.Where(c => c.Payload.GetProperty("session_id").GetString() == repl.Session.SessionId + ".1").ToArray();
        Assert.Equal(new[] { "pre", "post" }, childHooks.Select(c => c.Command));
        Assert.All(childHooks, c => Assert.Equal(Path.Combine(Sessions, repl.Session.SessionId + ".1.jsonl"), c.Payload.GetProperty("transcript_path").GetString()));
    }
}
