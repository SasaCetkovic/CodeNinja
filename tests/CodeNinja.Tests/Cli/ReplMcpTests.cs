using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Providers;
using CodeNinja.Tests.Mcp;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// MCP servers through the REPL, over the stdio and HTTP fixtures: their tools reach the model frozen and sorted, go through
/// the same mode gate, validation and hooks as built-in calls, survive a lost server, are rediscovered only by a fresh
/// resume, never leak a failed server's command or stderr, and are released promptly however the REPL ends.
/// </summary>
public sealed partial class ReplMcpTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-repl-mcp-").FullName;
    private string Project => Path.Combine(_root, "project");
    private string Home => Path.Combine(_root, "home");
    private string Sessions => Path.Combine(_root, "sessions");
    public void Dispose() => Directory.Delete(_root, true);
    private static Settings Settings(Dictionary<string, McpServerSettings> servers, string? exposure = null) => new(
        DefaultProfile: "first", Profiles: [
            new("first", Model: "first", Endpoint: "https://example.invalid/v1", ApiKey: "key", PromptVariant: "deepseek"),
            new("second", Model: "second", Endpoint: "https://example.invalid/v1", ApiKey: "key", PromptVariant: "glm")
        ], Mcp: new(servers, Exposure: exposure));
    private async Task<Repl> CreateAsync(Settings settings, Handler handler, string input = "", StringWriter? errors = null,
        StringWriter? output = null, bool defer = false, Func<Profile, IChatClient>? factory = null,
        AgentMode mode = AgentMode.Ask, IHookProcessExecutor? executor = null, CancellationToken cancellationToken = default,
        bool background = false, JsonLinesOutput? jsonLines = null)
    {
        Directory.CreateDirectory(Project);
        return await TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("first"),
            new ConsoleTerminal(new StringReader(input), output ?? new StringWriter(), errors ?? new StringWriter()),
            new ReplOptions { ClientFactory = factory ?? (p => new ChatCompletionsClient(new HttpClient(handler), p)),
            SessionFolder = Sessions, ProfileName = "first", DeferRepoMap = defer,
            RepoMapFactory = (_, _, _) => Task.FromResult(RepoMapSnapshot.Empty), UserHomeOverride = Home,
            InitialMode = mode, HookExecutor = executor, BackgroundLoad = background, JsonLines = jsonLines },
            cancellationToken: cancellationToken);
    }
    private sealed class Handler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        public Func<int, Task>? OnRequest { get; init; }
        public (string Name, object Arguments)[] Calls { get; init; } = [];
        public (string Name, object Arguments)[][]? Rounds { get; init; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (OnRequest is { } onRequest) await onRequest(Bodies.Count);
            var calls = Rounds is not null && Bodies.Count <= Rounds.Length ? Rounds[Bodies.Count - 1] : Bodies.Count == 1 ? Calls : [];
            object delta = calls.Length > 0 ? new
            {
                tool_calls = calls.Select((call, index) => new
                {
                    index, id = $"mcp-call-{Bodies.Count}-{index}", type = "function",
                    function = new { name = call.Name, arguments = JsonSerializer.Serialize(call.Arguments, TestJson.Options) }
                }).ToArray()
            } : new { content = "done" };
            string chunk = JsonSerializer.Serialize(new { choices = new[] { new { delta } } }, TestJson.Options);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + chunk + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }
    private static JsonElement Tools(string body) => JsonDocument.Parse(body).RootElement.GetProperty("tools").Clone();

    private static string[] Results(string body) => JsonDocument.Parse(body).RootElement.GetProperty("messages").EnumerateArray()
        .Where(m => m.GetProperty("role").GetString() == "tool").Select(m => m.GetProperty("content").GetString()!).ToArray();
    private static JsonElement[] Calls(StdioMcpFixture stdio, HttpMcpFixture http) =>
        stdio.Messages.Concat(http.Requests.Select(r => r.Message))
            .Where(m => m.TryGetProperty("method", out var method) && method.GetString() == "tools/call").ToArray();

    /// <summary>Asserts that every object in <paramref name="element"/>, recursively, lists its keys in ordinal order.</summary>
    private static void AssertKeysSorted(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var keys = element.EnumerateObject().Select(p => p.Name).ToArray();
            Assert.Equal(keys.Order(StringComparer.Ordinal), keys);
            foreach (var property in element.EnumerateObject()) AssertKeysSorted(property.Value);
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray()) AssertKeysSorted(item);
        }
    }

    private sealed class Executor(Func<string, JsonElement, HookProcessOutput> response) : IHookProcessExecutor
    {
        public List<(string Command, JsonElement Payload)> Invocations { get; } = [];
        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds, CancellationToken cancellationToken = default)
        {
            var payload = JsonDocument.Parse(stdinPayload).RootElement.Clone();
            lock (Invocations) Invocations.Add((command, payload));
            return Task.FromResult(response(command, payload));
        }
    }

    // The tools are read (annotation), exec (annotation) and absent (no annotation); the server also sets the legacy
    // readOnlyHint, which grants nothing. Only an annotation or an access override makes a tool read.
    [Theory]
    [InlineData(false, AgentMode.Ask, null)]
    [InlineData(true, AgentMode.Plan, null)]
    [InlineData(false, AgentMode.Plan, "read")]
    [InlineData(true, AgentMode.Ask, "unknown")]
    public async Task DiscoveredAnnotationsOverridesAndLegacyHintUseSharedGateWithFrozenCatalog(bool remote, AgentMode mode, string? access)
    {
        var annotations = new Dictionary<string, bool> { ["read"] = true, ["exec"] = false };
        using var stdio = new StdioMcpFixture(["read", "exec", "absent"], annotations: annotations);
        await using var http = new HttpMcpFixture { Tools = ["read", "exec", "absent"], Annotations = annotations };
        var server = (remote ? new McpServerSettings(Type: "http", Url: http.Url.ToString()) : stdio.Settings)
            with { Access = access, ReadOnlyHint = true };
        var handler = new Handler { Calls = [ ("mcp__server__read", new { value = "one" }),
            ("mcp__server__exec", new { value = "two" }), ("mcp__server__absent", new { value = "three" }) ] };
        var executor = new Executor((_, _) => new(0, "{}", "", false, TimeSpan.Zero));
        var settings = Settings(new() { ["server"] = server }) with
        {
            Hooks = new(PreToolUse: [new("mcp__server__.*", [new(Command: "pre")])],
                PostToolUse: [new("mcp__server__.*", [new(Command: "post")])])
        };
        await using (var repl = await CreateAsync(settings, handler, mode: mode, executor: executor))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("call"));
        }

        var results = Results(handler.Bodies[1]);
        int allowed = 0;
        for (int i = 0; i < handler.Calls.Length; i++)
        {
            string name = handler.Calls[i].Name;
            string effective = access is "read" or "write" or "exec" ? access : access is null && name.EndsWith("__read") ? "read" : "exec";
            if (effective == "read")
            {
                allowed++;
                Assert.Contains(Calls(stdio, http), c => c.GetProperty("params").GetProperty("name").GetString() == name.Split("__")[^1]);
            }
            else Assert.StartsWith("tool call blocked", results[i]);
        }
        Assert.Equal(allowed, Calls(stdio, http).Length);
        Assert.Equal(allowed, executor.Invocations.Count(i => i.Command == "pre"));
        Assert.Equal(allowed, executor.Invocations.Count(i => i.Command == "post"));
        Assert.Equal(Tools(handler.Bodies[0]).GetRawText(), Tools(handler.Bodies[1]).GetRawText());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("discovery")]
    public async Task ValidationMatchingBlockedRewrittenAndPostHooksUseActualSessionPipeline(string? exposure)
    {
        using var stdio = new StdioMcpFixture(["raw.tool"]);
        var executor = new Executor((command, payload) =>
        {
            string input = payload.GetProperty("tool_input").GetProperty("value").GetString()!;
            if (command == "pre" && input == "blocked") return new(2, "", "fixture block", false, TimeSpan.Zero);
            string output = command == "pre" && input == "rewrite" ? "{\"hookSpecificOutput\":{\"hookEventName\":\"PreToolUse\",\"updatedInput\":{\"value\":\"rewritten\"}}}" :
                command == "pre" && input == "bad-rewrite" ? "{\"hookSpecificOutput\":{\"hookEventName\":\"PreToolUse\",\"updatedInput\":{\"value\":123}}}" : "{}";
            return new(0, output, "", false, TimeSpan.Zero);
        });
        var hooks = new HookSettings(PreToolUse: [new("^mcp__server__raw_tool$", [new(Command: "pre")]), new("mcp__other__.*", [new(Command: "unmatched")])],
            PostToolUse: [new("^mcp__server__raw_tool$", [new(Command: "post")])]);
        const string alias = "mcp__server__raw_tool";
        var settings = Settings(new() { ["server"] = stdio.Settings }, exposure) with { Hooks = hooks };
        (string, object) Call(object value) => exposure == "discovery"
            ? ("McpCall", new { alias, arguments = new { value } }) : (alias, new { value });
        var handler = new Handler { Calls = [Call(123), Call("blocked"), Call("bad-rewrite"), Call("rewrite")] };
        var events = new StringWriter();
        await using (var repl = await CreateAsync(settings, handler, mode: AgentMode.Edit, executor: executor, jsonLines: new JsonLinesOutput(events)))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("hooks"));
        }

        var results = Results(handler.Bodies[1]);
        Assert.StartsWith("error: invalid arguments", results[0]);
        Assert.StartsWith("tool call blocked", results[1]);
        Assert.Contains("fixture block", results[1]);
        Assert.StartsWith("error: invalid arguments", results[2]);
        Assert.Equal("raw.tool:rewritten", results[3]);
        var call = Assert.Single(stdio.Messages, m => m.TryGetProperty("method", out var method) && method.GetString() == "tools/call");
        Assert.Equal("raw.tool", call.GetProperty("params").GetProperty("name").GetString());
        Assert.Equal("rewritten", call.GetProperty("params").GetProperty("arguments").GetProperty("value").GetString());
        Assert.Equal(3, executor.Invocations.Count(i => i.Command == "pre"));
        var post = Assert.Single(executor.Invocations, i => i.Command == "post");
        Assert.Equal("rewritten", post.Payload.GetProperty("tool_input").GetProperty("value").GetString());
        Assert.Equal(results[3], post.Payload.GetProperty("tool_response").GetString());
        Assert.DoesNotContain(executor.Invocations, i => i.Command == "unmatched");
        Assert.All(executor.Invocations, invocation => Assert.Equal(alias, invocation.Payload.GetProperty("tool_name").GetString()));
        var diagnostics = File.ReadLines(Assert.Single(Directory.GetFiles(Sessions, "*.log.jsonl")))
            .Select(line => JsonElement.Parse(line)).Where(line => line.GetProperty("kind").GetString() == "hook").ToArray();
        Assert.Equal(["pre", "pre", "pre", "post"], diagnostics.Select(line => line.GetProperty("command").GetString()));
        Assert.All(diagnostics, line => Assert.Equal(alias, line.GetProperty("tool").GetString()));

        var lines = events.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonElement.Parse(line)).ToArray();
        var starts = lines.Where(line => line.GetProperty("type").GetString() == "toolCall").ToArray();
        var ends = lines.Where(line => line.GetProperty("type").GetString() == "toolResult").ToArray();
        Assert.Equal(4, starts.Length);
        Assert.Equal(4, ends.Length);
        Assert.All(starts, line => Assert.Equal(alias, line.GetProperty("name").GetString()));
        Assert.Equal("rewritten", starts[^1].GetProperty("input").GetProperty("value").GetString());
        var messages = JsonElement.Parse(handler.Bodies[1]).GetProperty("messages").EnumerateArray().ToArray();
        for (var index = 0; index < results.Length; index++)
        {
            var id = $"mcp-call-1-{index}";
            Assert.Single(starts, line => line.GetProperty("id").GetString() == id);
            Assert.Single(ends, line => line.GetProperty("id").GetString() == id);
            Assert.Single(messages, line => line.TryGetProperty("tool_call_id", out var key) && key.GetString() == id);
        }

        var original = Assert.Single(messages, line => line.TryGetProperty("tool_calls", out _)).GetProperty("tool_calls")[3].GetProperty("function");
        Assert.Equal(exposure == "discovery" ? "McpCall" : alias, original.GetProperty("name").GetString());
        Assert.Contains("rewrite", original.GetProperty("arguments").GetString());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task LostServerBeforeOrDuringCallKeepsFrozenToolsAndContinuesSession(bool remote, bool during)
    {
        using var stdio = new StdioMcpFixture(["raw.tool"]);
        using var healthy = new StdioMcpFixture();
        await using var http = new HttpMcpFixture { Tools = ["raw.tool"] };
        var handler = new Handler { Rounds = [[("mcp__server__raw_tool", new { value = during ? "die" : "first" })],
            [("mcp__server__raw_tool", new { value = "later" }), ("mcp__healthy__echo", new { value = "peer" })]], OnRequest = async count =>
            {
                if (count != 1 || during) return;
                if (remote) await http.StopAsync(); else await stdio.StopAsync();
            } };
        var errors = new StringWriter();
        var executor = new Executor((_, _) => new(0, "{}", "", false, TimeSpan.Zero));
        var settings = Settings(new() { ["server"] = remote ? new(Type: "http", Url: http.Url.ToString(), Headers: new() { ["X-Fixture"] = "SECRET_HEADER" }) : stdio.Settings,
            ["healthy"] = healthy.Settings }) with { Hooks = new(PostToolUse: [new("mcp__.*", [new(Command: "post")])]) };
        await using var repl = await CreateAsync(settings, handler, mode: AgentMode.Edit, errors: errors, executor: executor);
        Assert.Equal(0, await repl.RunOneShotAsync("lost server"));
        // Closing HttpListener mid-call resets the connection on Windows (a transport failure).
        // Unix delivers an empty reply instead; only the next call fails at connection level.
        string[] expected = remote && during && !OperatingSystem.IsWindows()
            ? ["error: MCP call failed", "error: server unavailable", "echo:peer"]
            : ["error: server unavailable", "error: server unavailable", "echo:peer"];
        Assert.Equal(expected, Results(handler.Bodies[^1]));
        Assert.Equal(Results(handler.Bodies[^1]), executor.Invocations.Select(i => i.Payload.GetProperty("tool_response").GetString()));
        Assert.Single(healthy.Messages, m => m.TryGetProperty("method", out var method) && method.GetString() == "tools/call");
        Assert.All(handler.Bodies, body => Assert.Equal(Tools(handler.Bodies[0]).GetRawText(), Tools(body).GetRawText()));
        Assert.DoesNotContain("SECRET_HEADER", errors.ToString());
        Assert.Equal(0, await repl.RunOneShotAsync("still usable"));
        Assert.Equal(4, handler.Bodies.Count);
    }

    [Fact]
    public async Task ActualModelRequestsContainSortedCanonicalStdioAndHttpToolsFrozenAcrossTurnsProfilesAndListChanged()
    {
        using var stdio = new StdioMcpFixture(["z.tool", "a"]);
        await using var http = new HttpMcpFixture();
        var settings = Settings(new() { ["stdio"] = stdio.Settings, ["http"] = new(Type: "http", Url: http.Url.ToString()) });
        var handler = new Handler { OnRequest = async count =>
        {
            if (count == 1)
            {
                File.WriteAllText(stdio.ToolFile, "[\"new-tool\"]"); http.Tools = ["new-remote"];
                await stdio.EmitChangedAsync();
            }
        }};
        await using (var repl = await CreateAsync(settings, handler, "first\nsecond\n/profile second\nthird\n/exit\n"))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(3, handler.Bodies.Count);
        Assert.Single(handler.Bodies.Select(b => Tools(b).GetRawText()).Distinct());
        var tools = Tools(handler.Bodies[0]).EnumerateArray().Select(t => t.GetProperty("function")).ToArray();
        var names = tools.Select(t => t.GetProperty("name").GetString()!).ToArray();
        Assert.Equal(names.OrderBy(n => n, StringComparer.Ordinal), names);
        foreach (string name in new[] { "mcp__stdio__a", "mcp__stdio__z_tool", "mcp__http__remote" }) Assert.Contains(name, names);
        Assert.DoesNotContain(names, n => n.Contains("new"));
        var schema = Assert.Single(tools, t => t.GetProperty("name").GetString() == "mcp__stdio__a").GetProperty("parameters");
        AssertKeysSorted(schema);
        Assert.Single(stdio.Messages, m => m.TryGetProperty("method", out var method) && method.GetString() == "tools/list");
        Assert.Single(stdio.Messages, m => m.TryGetProperty("fixtureEvent", out _));
        // The session file records one tools hash for the whole session.
        var hashes = SessionFiles.Lines(SessionFiles.Single(Sessions)).Where(l => l.TryGetProperty("prefix", out _))
            .Select(l => l.GetProperty("prefix").GetProperty("tools").GetString()).ToList();
        Assert.NotEmpty(hashes);
        Assert.Single(hashes.Distinct());
        await McpConnectionsTests.WaitForAsync(() => !stdio.Running); Assert.True(http.Deleted);
    }

    [Fact]
    public async Task FreshCliResumeDiscoversUpdatesWhileInteractiveResumeRetainsFrozenTools()
    {
        using var fixture = new StdioMcpFixture(["old"]);
        var settings = Settings(new() { ["server"] = fixture.Settings });
        await using (var first = await CreateAsync(settings, new Handler()))
        {
            await first.RunOneShotAsync("save");
        }
        string path = SessionFiles.Single(Sessions);
        File.WriteAllText(fixture.ToolFile, "[\"fresh\"]");
        var errors = new StringWriter(); var handler = new Handler();
        await using (var resumed = await CreateAsync(settings, handler, errors: errors, defer: true))
        {
            Assert.True(await resumed.ResumeAsync(SessionFiles.IdOf(path), null));
            await resumed.RunOneShotAsync("fresh");
            Assert.Contains("mcp__server__fresh", Tools(Assert.Single(handler.Bodies)).GetRawText());
            File.WriteAllText(fixture.ToolFile, "[\"later\"]");
            // Release and re-open the same stored target through another session, retaining this instance's snapshot.
            await using (var target = await CreateAsync(settings, new Handler())) { await target.RunOneShotAsync("target"); }
            string targetPath = SessionFiles.All(Sessions).Single(p => p != path);
            Assert.True(await resumed.ResumeAsync(SessionFiles.IdOf(targetPath), null));
            await resumed.RunOneShotAsync("same instance");
            Assert.Contains("mcp__server__fresh", Tools(handler.Bodies[1]).GetRawText());
            Assert.DoesNotContain("mcp__server__later", Tools(handler.Bodies[1]).GetRawText());
        }
        Assert.Contains("prefix changed: tools", errors.ToString());
        Assert.NotEmpty(SessionFiles.Events(path, "prefix"));
    }

    [Fact]
    public async Task FailedOrMalformedServerWarnsWithoutLeakingCommandOrStderr_AndTheHealthyPeersToolsReachTheRequest()
    {
        using var healthy = new StdioMcpFixture();
        using var bad = new StdioMcpFixture(malformedSchema: true);
        var settings = Settings(new() { ["healthy"] = healthy.Settings, ["broken"] = new(Command: "missing-executable-secret"), ["bad"] = bad.Settings });
        var errors = new StringWriter(); var output = new StringWriter(); var handler = new Handler();
        await using (var repl = await CreateAsync(settings, handler, errors: errors, output: output))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("hello"));
        }

        Assert.All(output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries), line => Assert.Equal("done", line));
        string stderr = errors.ToString();
        Assert.Contains("MCP server 'broken'", stderr);
        Assert.Contains("MCP server 'bad'", stderr);
        string tools = Tools(Assert.Single(handler.Bodies)).GetRawText();
        Assert.Contains("mcp__healthy__echo", tools);
        Assert.DoesNotContain("mcp__bad", tools);
        Assert.DoesNotContain("mcp__broken", tools);
        string log = File.ReadAllText(Path.Combine(Sessions, SessionFiles.IdOf(SessionFiles.Single(Sessions)) + ".log.jsonl"));
        Assert.Contains("\"kind\":\"mcp\"", log); Assert.Contains("broken", log);
        foreach (string secret in new[] { "missing-executable-secret", "SECRET_STDERR" })
        {
            Assert.DoesNotContain(secret, stderr);
            Assert.DoesNotContain(secret, log);
        }
        await McpConnectionsTests.WaitForAsync(() => !bad.Running);
    }

    [Fact]
    public async Task StdioServerStderr_IsLoggedOncePerServerAndSessionLog_HoweverManyLinesItWrites()
    {
        using var stdio = new StdioMcpFixture();
        await using (var repl = await CreateAsync(Settings(new() { ["stdio"] = stdio.Settings }), new Handler()))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("hello"));
            // The fixture wrote one stderr line at startup; each signal makes it write another.
            await stdio.EmitChangedAsync();
            await stdio.EmitChangedAsync();
            // Wait until the client's stderr reader has passed on all three lines, so de-duplication had something to drop.
            await McpConnectionsTests.WaitForAsync(() => repl.McpStderrRecordsSeen >= 3);
        }

        string log = Path.Combine(Sessions, SessionFiles.IdOf(SessionFiles.Single(Sessions)) + ".log.jsonl");
        var record = Assert.Single(File.ReadLines(log), line => line.Contains("\"reason\":\"server-stderr\"", StringComparison.Ordinal));
        Assert.EndsWith("\"kind\":\"mcp\",\"server\":\"stdio\",\"reason\":\"server-stderr\"}", record);
    }

    [Fact]
    public async Task AdaptedStdioAndHttpCallsPreserveRawNamesArgumentsHeadersAndReachNextModelRequest()
    {
        using var stdio = new StdioMcpFixture(["raw.stdio"]);
        await using var http = new HttpMcpFixture { Tools = ["raw.http"] };
        var settings = Settings(new() { ["stdio"] = stdio.Settings,
            ["http"] = new(Type: "http", Url: http.Url.ToString(), Headers: new() { ["X-Fixture"] = "private-header" }) });
        var handler = new Handler { Calls = [("mcp__stdio__raw_stdio", new { value = "stdio-argument" }),
            ("mcp__http__raw_http", new { value = "http-argument" })] };
        await using var repl = await CreateAsync(settings, handler, mode: AgentMode.Edit);
        Assert.Equal(0, await repl.RunOneShotAsync("call both tools"));
        Assert.Equal(2, handler.Bodies.Count);
        var localCall = Assert.Single(stdio.Messages, m => m.TryGetProperty("method", out var method) && method.GetString() == "tools/call");
        Assert.Equal("raw.stdio", localCall.GetProperty("params").GetProperty("name").GetString());
        Assert.Equal("stdio-argument", localCall.GetProperty("params").GetProperty("arguments").GetProperty("value").GetString());
        var remoteCall = Assert.Single(http.Requests, r => r.Message.GetProperty("method").GetString() == "tools/call");
        Assert.Equal("raw.http", remoteCall.Message.GetProperty("params").GetProperty("name").GetString());
        Assert.Equal("http-argument", remoteCall.Message.GetProperty("params").GetProperty("arguments").GetProperty("value").GetString());
        Assert.Equal("private-header", remoteCall.Header);
        var results = Results(handler.Bodies[1]);
        Assert.Equal(2, results.Length);
        Assert.Contains(results, result => result.Contains("raw.stdio:stdio-argument"));
        Assert.Contains(results, result => result.Contains("raw.http:http-argument"));
    }

    // The HTTP listener holds every DELETE for 30 s, so only the short shutdown grace keeps a release prompt.
    [Theory]
    [InlineData("failure")]
    [InlineData("cancel")]
    [InlineData("dispose")]
    public async Task CreateAsyncFailureCancellationAndDisposeReleaseStdioAndHttpClientsPromptly(string ending)
    {
        using var stdio = new StdioMcpFixture();
        await using var http = new HttpMcpFixture { DeleteDelay = 30 };
        var settings = Settings(new() { ["server"] = stdio.Settings, ["remote"] = new(Type: "http", Url: http.Url.ToString()) });
        var handler = new Handler();
        using var cts = new CancellationTokenSource();
        // The provider client is created while the REPL is composed, after every MCP server has connected.
        Func<Profile, IChatClient> factory = ending switch
        {
            "failure" => _ => throw new IOException("provider failed"),
            "cancel" => _ =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            },
            _ => profile => new ChatCompletionsClient(new HttpClient(handler), profile)
        };
        var clock = Stopwatch.StartNew();
        switch (ending)
        {
            case "failure":
                await Assert.ThrowsAsync<IOException>(() => CreateAsync(settings, handler, factory: factory));
                break;
            case "cancel":
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateAsync(settings, handler, factory: factory,
                    cancellationToken: cts.Token));
                break;
            default:
                var repl = await CreateAsync(settings, handler, factory: factory);
                Assert.Equal(0, await repl.RunOneShotAsync("hello"));
                Assert.Contains("mcp__server__echo", Tools(Assert.Single(handler.Bodies)).GetRawText());
                clock.Restart();
                await repl.DisposeAsync();
                break;
        }

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), clock.Elapsed.ToString());
        await McpConnectionsTests.WaitForAsync(() => !stdio.Running);
        if (ending == "cancel")
        {
            // AbortAsync closes the HTTP transport before session cleanup, so no DELETE reaches the
            // listener; the DisposeAsync path would send it and only abort after the shutdown grace.
            await Task.Delay(300);
            Assert.False(http.Deleted);
        }
        else
        {
            Assert.True(http.Deleted);
        }
        if (ending != "dispose") Assert.Empty(SessionFiles.All(Sessions));
    }
}
