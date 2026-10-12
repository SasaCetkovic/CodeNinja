using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tests.Mcp;
using CodeNinja.Tools;

namespace CodeNinja.Tests.Cli;

public sealed class ReplMcpTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-repl-mcp-").FullName;
    private string Project => Path.Combine(_root, "project");
    private string Home => Path.Combine(_root, "home");
    private string Sessions => Path.Combine(_root, "sessions");
    public void Dispose() => Directory.Delete(_root, true);
    private static Settings Settings(Dictionary<string, McpServerSettings> servers) => new(
        DefaultProfile: "first", Profiles: new()
        {
            ["first"] = new(ModelId: "first", Provider: new("https://example.invalid/v1", "key"), PromptVariant: "deepseek"),
            ["second"] = new(ModelId: "second", Provider: new("https://example.invalid/v1", "key"), PromptVariant: "glm")
        }, Mcp: new(servers, ConnectTimeout: 1));
    private async Task<Repl> CreateAsync(Settings settings, Handler handler, string input = "", StringWriter? errors = null,
        StringWriter? output = null, bool defer = false, Func<Profile, Microsoft.Extensions.AI.IChatClient>? factory = null,
        AgentMode mode = AgentMode.Ask, BufferedHookDiagnostics? buffer = null, IHookProcessExecutor? executor = null,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Project);
        return await Repl.CreateAsync(Project, settings, settings.Profiles!["first"],
            new ConsoleTerminal(new StringReader(input), output ?? new StringWriter(), errors ?? new StringWriter()),
            new ReplOptions { ClientFactory = factory ?? (p => new ChatCompletionsClient(new HttpClient(handler), p)),
            SessionFolder = Sessions, ProfileName = "first", RepoMap = RepoMapSnapshot.Empty, DeferRepoMap = defer,
            RepoMapFactory = (_, _, _) => Task.FromResult(RepoMapSnapshot.Empty), UserHomeOverride = Home,
            InitialMode = mode, DiagnosticsBuffer = buffer, HookExecutor = executor },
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
                    function = new { name = call.Name, arguments = JsonSerializer.Serialize(call.Arguments) }
                }).ToArray()
            } : new { content = "done" };
            string chunk = JsonSerializer.Serialize(new { choices = new[] { new { delta } } });
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + chunk + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }
    private static JsonElement Tools(string body) => JsonDocument.Parse(body).RootElement.GetProperty("tools").Clone();
    private static JsonElement[] Lines(string path) => File.ReadLines(path).Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToArray();

    private static string[] Results(string body) => JsonDocument.Parse(body).RootElement.GetProperty("messages").EnumerateArray()
        .Where(m => m.GetProperty("role").GetString() == "tool").Select(m => m.GetProperty("content").GetString()!).ToArray();
    private static JsonElement[] Calls(StdioMcpFixture stdio, HttpMcpFixture http) =>
        stdio.Messages.Concat(http.Requests.Select(r => r.Message))
            .Where(m => m.TryGetProperty("method", out var method) && method.GetString() == "tools/call").ToArray();
    public static IEnumerable<object?[]> ModeCases()
    {
        foreach (bool http in new[] { false, true })
        foreach (AgentMode mode in new[] { AgentMode.Ask, AgentMode.Plan, AgentMode.Edit })
        foreach (string? access in new string?[] { null, "read", "write", "exec", "unknown" })
            yield return [http, mode, access];
    }

    [Theory]
    [MemberData(nameof(ModeCases))]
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
        await using var repl = await CreateAsync(settings, handler, mode: mode, executor: executor);
        var catalog = repl.Tools.Where(t => t.Name.StartsWith("mcp__")).Cast<ToolFunction>().ToArray();
        foreach (var tool in catalog)
        {
            string expected = access is "read" or "write" or "exec" ? access : access is null && tool.Name.EndsWith("__read") ? "read" : "exec";
            Assert.Equal(expected, ToolFunction.ToolAccess(tool));
        }
        string hash = PrefixHashes.Compute(repl.Tools, "", "").Tools;
        Assert.Equal(0, await repl.RunOneShotAsync("call"));
        var results = Results(handler.Bodies[1]);
        for (int i = 0; i < handler.Calls.Length; i++)
        {
            var tool = catalog.Single(t => t.Name == handler.Calls[i].Name);
            bool allowed = mode == AgentMode.Edit || ToolFunction.ToolAccess(tool) == "read";
            if (allowed) Assert.Contains(Calls(stdio, http), c => c.GetProperty("params").GetProperty("name").GetString() == tool.Name.Split("__")[^1]);
            else Assert.Equal($"tool call blocked: not available in {mode.ToString().ToLowerInvariant()} mode", results[i]);
        }
        int allowedCount = catalog.Count(t => mode == AgentMode.Edit || ToolFunction.ToolAccess(t) == "read");
        Assert.Equal(allowedCount, Calls(stdio, http).Length);
        Assert.Equal(allowedCount, executor.Invocations.Count(i => i.Command == "pre"));
        Assert.Equal(allowedCount, executor.Invocations.Count(i => i.Command == "post"));
        Assert.Equal(Tools(handler.Bodies[0]).GetRawText(), Tools(handler.Bodies[1]).GetRawText());
        Assert.Equal(hash, PrefixHashes.Compute(repl.Tools, "", "").Tools);
    }

    internal static Dictionary<string, object> ResultCases() => new()
    {
        ["mixed"] = JsonSerializer.Deserialize<JsonElement>("""
        {"content":[{"type":"text","text":"first"},{"type":"text","text":"second"},
          {"type":"image","data":"SECRET_IMAGE","mimeType":"image/png"},
          {"type":"audio","data":"SECRET_AUDIO","mimeType":"audio/wav"},
          {"type":"resource","resource":{"uri":"fixture://text","text":"resource text"}},
          {"type":"resource","resource":{"uri":"fixture://blob","blob":"SECRET_BLOB"}},
          {"type":"resource_link","name":"link name","title":"link title","uri":"fixture://link","description":"link description"}],
          "structuredContent":{"answer":42}}
        """),
        ["structured"] = new { content = Array.Empty<object>(), structuredContent = new { answer = 42 } },
        ["empty"] = new { content = Array.Empty<object>() },
        ["empty-error"] = new { content = Array.Empty<object>(), isError = true },
        ["tool-error"] = new { content = new[] { new { type = "text", text = "failure" } }, isError = true },
        ["empty-link-title"] = new { content = new[] { new { type = "resource_link", title = "", name = "link name", uri = "fixture://link" } } },
        ["unknown-content"] = JsonSerializer.Deserialize<JsonElement>("""{"content":[{"type":"SECRET_DISCRIMINATOR"}]}"""),
        ["null-content"] = new { content = (object?)null },
        ["null-content-structured"] = new { content = (object?)null, structuredContent = new { answer = 42 } },
        ["non-ascii-structured"] = new { content = Array.Empty<object>(), structuredContent = new { name = "Šaša <b>" } }
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConvertedMixedStructuredEmptyAndErrorResultsReachModelWithoutProtocolEnvelope(bool remote)
    {
        using var stdio = new StdioMcpFixture(["raw.tool"], results: ResultCases());
        await using var http = new HttpMcpFixture { Tools = ["raw.tool"], Results = ResultCases() };
        var handler = new Handler { Calls = ResultCases().Keys.Append("healthy").Select(value => ("mcp__server__raw_tool", (object)new { value })).ToArray() };
        var executor = new Executor((_, _) => new(0, "{}", "", false, TimeSpan.Zero));
        var settings = Settings(new() { ["server"] = remote ? new(Type: "http", Url: http.Url.ToString()) : stdio.Settings }) with
        {
            Hooks = new(PostToolUse: [new("mcp__server__.*", [new(Command: "post")])])
        };
        await using var repl = await CreateAsync(settings, handler, mode: AgentMode.Edit, executor: executor);
        Assert.Equal(0, await repl.RunOneShotAsync("results"));
        Assert.Equal(new[] { "first\nsecond\n[image omitted]\n[audio omitted]\nfixture://text\nresource text\n[binary resource omitted]\nlink title\nfixture://link\nlink description\n{\"answer\":42}",
            "{\"answer\":42}", "", "error:", "error: failure", "link name\nfixture://link",
            "error: invalid MCP result", "error: invalid MCP result", "{\"answer\":42}", "{\"name\":\"Šaša <b>\"}", "raw.tool:healthy" }, Results(handler.Bodies[1]));
        Assert.Equal(Results(handler.Bodies[1]), executor.Invocations.Select(i =>
        {
            var response = i.Payload.GetProperty("tool_response");
            // Hook stdin escapes non-ASCII object text; compare the same JSON value unescaped.
            return response.ValueKind == JsonValueKind.String ? response.GetString()
                : JsonSerializer.Serialize(response, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }));
        Assert.DoesNotContain("SECRET_DISCRIMINATOR", handler.Bodies[1]);
        Assert.All(Calls(stdio, http), c => Assert.Equal("raw.tool", c.GetProperty("params").GetProperty("name").GetString()));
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValidationMatchingBlockedRewrittenAndPostHooksUseActualSessionPipeline(bool remote)
    {
        using var stdio = new StdioMcpFixture(["raw.tool"], results: ResultCases());
        await using var http = new HttpMcpFixture { Tools = ["raw.tool"], Results = ResultCases() };
        var executor = new Executor((command, payload) =>
        {
            string input = payload.GetProperty("tool_input").GetProperty("value").GetString()!;
            if (command == "pre" && input == "blocked") return new(2, "", "fixture block", false, TimeSpan.Zero);
            string output = command == "pre" && input == "rewrite" ? "{\"hookSpecificOutput\":{\"hookEventName\":\"PreToolUse\",\"updatedInput\":{\"value\":\"mixed\"}}}" :
                command == "pre" && input == "bad-rewrite" ? "{\"hookSpecificOutput\":{\"hookEventName\":\"PreToolUse\",\"updatedInput\":{\"value\":123}}}" : "{}";
            return new(0, output, "", false, TimeSpan.Zero);
        });
        var hooks = new HookSettings(PreToolUse: [new("^mcp__server__raw_tool$", [new(Command: "pre")]), new("mcp__other__.*", [new(Command: "unmatched")])],
            PostToolUse: [new("^mcp__server__raw_tool$", [new(Command: "post")])]);
        var settings = Settings(new() { ["server"] = remote ? new(Type: "http", Url: http.Url.ToString()) : stdio.Settings }) with { Hooks = hooks };
        var handler = new Handler { Calls = [("mcp__server__raw_tool", new { value = 123 }), ("mcp__server__raw_tool", new { value = "blocked" }),
            ("mcp__server__raw_tool", new { value = "bad-rewrite" }), ("mcp__server__raw_tool", new { value = "rewrite" })] };
        await using var repl = await CreateAsync(settings, handler, mode: AgentMode.Edit, executor: executor);
        Assert.Equal(0, await repl.RunOneShotAsync("hooks"));
        var results = Results(handler.Bodies[1]);
        Assert.StartsWith("error: invalid arguments", results[0]);
        Assert.Equal("tool call blocked: fixture block", results[1]);
        Assert.StartsWith("error: invalid arguments", results[2]);
        Assert.StartsWith("first\nsecond\n[image omitted]", results[3]);
        var call = Assert.Single(Calls(stdio, http));
        Assert.Equal("raw.tool", call.GetProperty("params").GetProperty("name").GetString());
        Assert.Equal("mixed", call.GetProperty("params").GetProperty("arguments").GetProperty("value").GetString());
        Assert.Equal(3, executor.Invocations.Count(i => i.Command == "pre"));
        var post = Assert.Single(executor.Invocations, i => i.Command == "post");
        Assert.Equal("mixed", post.Payload.GetProperty("tool_input").GetProperty("value").GetString());
        Assert.Equal(results[3], post.Payload.GetProperty("tool_response").GetString());
        Assert.DoesNotContain(executor.Invocations, i => i.Command == "unmatched");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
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
        // An HTTP server dying mid-call is indistinguishable from a missing reply, so the interrupted
        // call is not latched; the next call then fails at connection level and latches.
        string[] expected = remote && during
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConvertedOutputUsesSharedLimitsSpillAndPostHooks(bool remote)
    {
        string full = new string('x', 200);
        var responses = new Dictionary<string, object> { ["large"] = new { content = new[] { new { type = "text", text = full } } } };
        using var stdio = new StdioMcpFixture(results: responses);
        await using var http = new HttpMcpFixture { Tools = ["echo"], Results = responses };
        var executor = new Executor((_, _) => new(0, "{}", "", false, TimeSpan.Zero));
        var settings = Settings(new() { ["server"] = remote ? new(Type: "http", Url: http.Url.ToString()) : stdio.Settings }) with
        {
            Tools = new(MaxResultChars: 40), Hooks = new(PostToolUse: [new("^mcp__server__echo$", [new(Command: "post")])])
        };
        var handler = new Handler { Calls = [("mcp__server__echo", new { value = "large" })] };
        await using var repl = await CreateAsync(settings, handler, mode: AgentMode.Edit, executor: executor);
        Assert.Equal(0, await repl.RunOneShotAsync("limits"));
        string result = Assert.Single(Results(handler.Bodies[1]));
        Assert.Contains("[output truncated:", result);
        Assert.Equal(result, Assert.Single(executor.Invocations).Payload.GetProperty("tool_response").GetString());
        Assert.Equal(full, File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(Sessions, repl.Session.SessionId + ".spill")))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemoteProtocolFailureDoesNotPoisonConnection(bool remote)
    {
        using var stdio = new StdioMcpFixture(["raw.tool"]);
        await using var http = new HttpMcpFixture { Tools = ["raw.tool"] };
        var handler = new Handler { Calls = [("mcp__server__raw_tool", new { value = "protocol-error" }), ("mcp__server__raw_tool", new { value = "healthy" })] };
        var executor = new Executor((_, _) => new(0, "{}", "", false, TimeSpan.Zero));
        var settings = Settings(new() { ["server"] = remote ? new(Type: "http", Url: http.Url.ToString()) : stdio.Settings }) with
        {
            Hooks = new(PostToolUse: [new("mcp__server__.*", [new(Command: "post")])])
        };
        await using var repl = await CreateAsync(settings, handler, mode: AgentMode.Edit, executor: executor);
        Assert.Equal(0, await repl.RunOneShotAsync("remote rejection"));
        Assert.Equal(new[] { "error: remote protocol error (-32602)", "raw.tool:healthy" }, Results(handler.Bodies[1]));
        Assert.Equal(Results(handler.Bodies[1]), executor.Invocations.Select(i => i.Payload.GetProperty("tool_response").GetString()));
    }

    [Theory]
    [InlineData(429)]
    [InlineData(403)]
    [InlineData(503)]
    public async Task HttpStatusFailureRemainsSanitizedAndAllowsHealthyCall(int status)
    {
        await using var http = new HttpMcpFixture { CallStatuses = new() { ["status"] = status } };
        var handler = new Handler { Calls = [("mcp__server__remote", new { value = "status" }), ("mcp__server__remote", new { value = "healthy" })] };
        var executor = new Executor((_, _) => new(0, "{}", "", false, TimeSpan.Zero));
        var settings = Settings(new() { ["server"] = new(Type: "http", Url: http.Url.ToString(), Headers: new() { ["X-Fixture"] = "SECRET_HEADER" }) }) with
        {
            Hooks = new(PostToolUse: [new("mcp__server__.*", [new(Command: "post")])])
        };
        await using var repl = await CreateAsync(settings, handler, mode: AgentMode.Edit, executor: executor);
        Assert.Equal(0, await repl.RunOneShotAsync("HTTP failure"));
        Assert.Equal(new[] { $"error: HTTP status {status}", "remote:healthy" }, Results(handler.Bodies[1]));
        Assert.Equal(Results(handler.Bodies[1]), executor.Invocations.Select(i => i.Payload.GetProperty("tool_response").GetString()));
        Assert.Equal(2, http.Requests.Count(r => r.Message.GetProperty("method").GetString() == "tools/call"));
    }

    [Fact]
    public async Task MissingHttpReplyReturnsFixedTextAndLaterCallReachesLiveListener()
    {
        await using var http = new HttpMcpFixture();
        var handler = new Handler { Calls = [("mcp__server__remote", new { value = "no-reply" }), ("mcp__server__remote", new { value = "later" })] };
        var executor = new Executor((_, _) => new(0, "{}", "", false, TimeSpan.Zero));
        var settings = Settings(new() { ["server"] = new(Type: "http", Url: http.Url.ToString()) }) with
        {
            Hooks = new(PostToolUse: [new("mcp__server__.*", [new(Command: "post")])])
        };
        await using var repl = await CreateAsync(settings, handler, mode: AgentMode.Edit, executor: executor);
        Assert.Equal(0, await repl.RunOneShotAsync("no reply"));
        Assert.Equal(new[] { "error: MCP call failed", "remote:later" }, Results(handler.Bodies[1]));
        Assert.Equal(Results(handler.Bodies[1]), executor.Invocations.Select(i => i.Payload.GetProperty("tool_response").GetString()));
        lock (http.Requests)
            Assert.Equal(2, http.Requests.Count(r => r.Message.GetProperty("method").GetString() == "tools/call"));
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
        await using var repl = await CreateAsync(settings, handler, "first\nsecond\n/profile second\nthird\n/exit\n");
        string initialHash = PrefixHashes.Compute(repl.Tools, "", "").Tools;
        Assert.All(repl.Tools.OfType<ToolFunction>().Where(t => t.Name.StartsWith("mcp__")), t => Assert.Equal("exec", ToolFunction.ToolAccess(t)));
        Assert.Equal(0, await repl.RunAsync());
        Assert.Equal(3, handler.Bodies.Count);
        Assert.Single(handler.Bodies.Select(b => Tools(b).GetRawText()).Distinct());
        var tools = Tools(handler.Bodies[0]).EnumerateArray().Select(t => t.GetProperty("function")).ToArray();
        var names = tools.Select(t => t.GetProperty("name").GetString()!).ToArray();
        Assert.Equal(names.OrderBy(n => n, StringComparer.Ordinal), names);
        foreach (string name in new[] { "mcp__stdio__a", "mcp__stdio__z_tool", "mcp__http__remote" }) Assert.Contains(name, names);
        Assert.DoesNotContain(names, n => n.Contains("new"));
        var schema = Assert.Single(tools, t => t.GetProperty("name").GetString() == "mcp__stdio__a").GetProperty("parameters");
        Assert.Equal(ToolFunction.Canonicalize(schema.GetRawText()).GetRawText(), schema.GetRawText());
        Assert.Equal(initialHash, PrefixHashes.Compute(repl.Tools, "", "").Tools);
        Assert.Single(stdio.Messages, m => m.TryGetProperty("method", out var method) && method.GetString() == "tools/list");
        Assert.Single(stdio.Messages, m => m.TryGetProperty("fixtureEvent", out _));
        await repl.DisposeAsync();
        Assert.All(Lines(repl.SessionFilePath).Where(l => l.TryGetProperty("prefix", out _)),
            l => Assert.Equal(initialHash, l.GetProperty("prefix").GetProperty("tools").GetString()));
        await McpConnectionsTests.WaitForAsync(() => !stdio.Running); Assert.True(http.Deleted);
    }

    // FR26: /context gives a connected MCP server's tool schemas their own row, between built-in tools and history.
    [Fact]
    public async Task ContextListsTheMcpServerBetweenBuiltInToolsAndHistory()
    {
        using var stdio = new StdioMcpFixture(["z.tool", "a"]);
        var output = new StringWriter();
        var handler = new Handler();
        await using var repl = await CreateAsync(Settings(new() { ["stdio"] = stdio.Settings }), handler, "/context\n/exit\n", output: output);
        Assert.Equal(0, await repl.RunAsync());

        string[] lines = output.ToString().Replace("\r\n", "\n").Split('\n')
            .Select(Prompts.StripAll).ToArray();
        int builtIn = Array.FindIndex(lines, line => line.StartsWith("built-in tools ", StringComparison.Ordinal));
        int server = Array.FindIndex(lines, line => line.StartsWith("MCP server 'stdio' ", StringComparison.Ordinal));
        int history = Array.FindIndex(lines, line => line.StartsWith("history ", StringComparison.Ordinal));
        Assert.True(builtIn >= 0 && server == builtIn + 1 && history == server + 1, output.ToString());
        var count = System.Text.RegularExpressions.Regex.Match(lines[server], @"~([\d,]+)");
        Assert.True(count.Success, lines[server]);
        Assert.True(long.Parse(count.Groups[1].Value.Replace(",", ""), System.Globalization.CultureInfo.InvariantCulture) > 0, lines[server]);
        Assert.Empty(handler.Bodies);
    }

    // DW-198: a server name with wide (CJK) characters keeps the /context count column aligned on the terminal.
    [Fact]
    public async Task ContextAlignsTheCountColumnForAWideServerName()
    {
        using var stdio = new StdioMcpFixture(["a"]);
        var output = new StringWriter();
        var handler = new Handler();
        await using var repl = await CreateAsync(Settings(new() { ["数据库"] = stdio.Settings }), handler, "/context\n/exit\n", output: output);
        Assert.Equal(0, await repl.RunAsync());

        string[] lines = output.ToString().Replace("\r\n", "\n").Split('\n')
            .Select(Prompts.StripAll).ToArray();
        int header = Array.FindIndex(lines, line => line.StartsWith("Profile 'first' ", StringComparison.Ordinal)
            || line.StartsWith("Context window of profile 'first'", StringComparison.Ordinal));
        int footer = Array.IndexOf(lines, ContextUsage.Footer);
        Assert.True(header >= 0 && footer > header + 1, output.ToString());
        string[] rows = lines[(header + 1)..footer];
        Assert.Contains(rows, row => row.StartsWith("MCP server '数据库' ", StringComparison.Ordinal));
        // The count is the first run of digits and commas after the label's two-space separator; it ends each row's column.
        var countEnds = rows.Select(row =>
        {
            var count = System.Text.RegularExpressions.Regex.Match(row, @"  +~?[\d,]+");
            Assert.True(count.Success, row);
            return DisplayWidth.Of(row.AsSpan(0, count.Index + count.Length));
        }).ToArray();
        Assert.Single(countEnds.Distinct());
        Assert.Empty(handler.Bodies);
    }

    [Fact]
    public async Task FreshCliResumeDiscoversUpdatesWhileInteractiveResumeRetainsFrozenTools()
    {
        using var fixture = new StdioMcpFixture(["old"]);
        var settings = Settings(new() { ["server"] = fixture.Settings });
        string id, path;
        await using (var first = await CreateAsync(settings, new Handler()))
        {
            await first.RunOneShotAsync("save"); id = first.Session.SessionId; path = first.SessionFilePath;
        }
        File.WriteAllText(fixture.ToolFile, "[\"fresh\"]");
        var errors = new StringWriter(); var handler = new Handler();
        await using (var resumed = await CreateAsync(settings, handler, errors: errors, defer: true))
        {
            Assert.True(await resumed.ResumeAsync(id, null));
            await resumed.RunOneShotAsync("fresh");
            Assert.Contains("mcp__server__fresh", Tools(Assert.Single(handler.Bodies)).GetRawText());
            File.WriteAllText(fixture.ToolFile, "[\"later\"]");
            // Release and re-open the same stored target through another session, retaining this instance's snapshot.
            await using (var target = await CreateAsync(settings, new Handler())) { await target.RunOneShotAsync("target"); id = target.Session.SessionId; }
            Assert.True(await resumed.ResumeAsync(id, null));
            await resumed.RunOneShotAsync("same instance");
            Assert.Contains("mcp__server__fresh", Tools(handler.Bodies[1]).GetRawText());
            Assert.DoesNotContain("mcp__server__later", Tools(handler.Bodies[1]).GetRawText());
        }
        Assert.Contains("prefix changed: tools", errors.ToString());
        Assert.Contains(Lines(path), l => l.TryGetProperty("kind", out var kind) && kind.GetString() == "prefix");
    }

    [Fact]
    public async Task FailedServerWarnsAndLogsWhileOneShotStdoutStaysCleanAndHealthyToolsReachRequest()
    {
        using var fixture = new StdioMcpFixture();
        var settings = Settings(new() { ["healthy"] = fixture.Settings, ["broken"] = new(Command: "missing-executable-secret") });
        var errors = new StringWriter(); var output = new StringWriter(); var handler = new Handler();
        await using var repl = await CreateAsync(settings, handler, errors: errors, output: output);
        Assert.Equal(0, await repl.RunOneShotAsync("hello"));
        Assert.All(output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries), line => Assert.Equal("done", line));
        Assert.Contains("MCP server 'broken'", errors.ToString());
        Assert.DoesNotContain("missing-executable-secret", errors.ToString());
        Assert.DoesNotContain("SECRET_STDERR", errors.ToString());
        Assert.Contains("mcp__healthy__echo", Tools(Assert.Single(handler.Bodies)).GetRawText());
        string log = File.ReadAllText(Path.Combine(Sessions, repl.Session.SessionId + ".log.jsonl"));
        Assert.Contains("\"kind\":\"mcp\"", log); Assert.Contains("broken", log);
        Assert.DoesNotContain("SECRET_STDERR", log); Assert.DoesNotContain("missing-executable-secret", log);
    }

    [Fact]
    public async Task ConstructorFailureReleasesConnectedStdioAndHttpClients()
    {
        using var fixture = new StdioMcpFixture();
        await using var http = new HttpMcpFixture();
        var settings = Settings(new() { ["server"] = fixture.Settings, ["remote"] = new(Type: "http", Url: http.Url.ToString()) });
        await Assert.ThrowsAsync<IOException>(() => CreateAsync(settings, new Handler(), factory: _ => throw new IOException("provider failed")));
        await McpConnectionsTests.WaitForAsync(() => !fixture.Running);
        Assert.True(http.Deleted);
    }

    [Fact]
    public async Task ConstructorFailureAbortsBlockedHttpDeleteAfterShortGrace()
    {
        await using var http = new HttpMcpFixture { DeleteDelay = 30 };
        var settings = Settings(new() { ["remote"] = new(Type: "http", Url: http.Url.ToString()) });
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await Task.Run(() => Assert.ThrowsAsync<IOException>(() => CreateAsync(settings, new Handler(),
            factory: _ => throw new IOException("provider failed")))).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(http.Deleted);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task ConstructorCancellationAbortsConnectedClientsWithoutWaitingOnBlockedDelete()
    {
        using var fixture = new StdioMcpFixture();
        await using var http = new HttpMcpFixture { DeleteDelay = 30 };
        var settings = Settings(new() { ["server"] = fixture.Settings, ["remote"] = new(Type: "http", Url: http.Url.ToString()) });
        using var cts = new CancellationTokenSource();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await Task.Run(() => Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateAsync(settings, new Handler(),
            factory: _ => { cts.Cancel(); throw new OperationCanceledException(cts.Token); },
            cancellationToken: cts.Token))).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2));
        await McpConnectionsTests.WaitForAsync(() => !fixture.Running);
        // AbortAsync closes the HTTP transport before session cleanup, so no DELETE reaches the
        // listener; the DisposeAsync path would send it and only abort after the shutdown grace.
        await Task.Delay(300);
        Assert.False(http.Deleted);
    }

    [Fact]
    public async Task AsyncStartupFailureReleasesConnectedStdioAndHttpClients()
    {
        using var fixture = new StdioMcpFixture();
        await using var http = new HttpMcpFixture();
        var settings = Settings(new() { ["server"] = fixture.Settings, ["remote"] = new(Type: "http", Url: http.Url.ToString()) });
        await Assert.ThrowsAsync<IOException>(() => CreateAsync(settings, new Handler(), factory: _ => throw new IOException("provider failed")));
        await McpConnectionsTests.WaitForAsync(() => !fixture.Running);
        Assert.True(http.Deleted);
    }

    [Fact]
    public async Task AsyncStartupFailureAbortsBlockedHttpDeleteAfterShortGrace()
    {
        await using var http = new HttpMcpFixture { DeleteDelay = 30 };
        var settings = Settings(new() { ["remote"] = new(Type: "http", Url: http.Url.ToString()) });
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAsync<IOException>(() => CreateAsync(settings, new Handler(),
            factory: _ => throw new IOException("provider failed"))).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(http.Deleted);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task CreateAsync_WithCancelledToken_ThrowsOperationCanceledException()
    {
        using var fixture = new StdioMcpFixture();
        var settings = Settings(new() { ["server"] = fixture.Settings });
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateAsync(settings, new Handler(), cancellationToken: cts.Token));
        Assert.False(fixture.Running);
    }

    [Fact]
    public async Task CreateAsync_WhenCancelledAfterConnect_CleansUpConnectionsAndThrows()
    {
        using var fixture = new StdioMcpFixture();
        await using var http = new HttpMcpFixture();
        var settings = Settings(new() { ["server"] = fixture.Settings, ["remote"] = new(Type: "http", Url: http.Url.ToString()) });
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateAsync(settings, new Handler(),
            factory: _ => { cts.Cancel(); throw new OperationCanceledException(cts.Token); },
            cancellationToken: cts.Token));
        await McpConnectionsTests.WaitForAsync(() => !fixture.Running);
        Assert.False(fixture.Running);
    }

    [Fact]
    public async Task CreateAsync_WhenCancelledWhileComposing_DisposesTheReplAndThrows()
    {
        using var fixture = new StdioMcpFixture();
        var settings = Settings(new() { ["server"] = fixture.Settings });
        using var cts = new CancellationTokenSource();
        // The client is created while the REPL is composed, after every awaited startup step.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateAsync(settings, new Handler(),
            factory: profile =>
            {
                cts.Cancel();
                return new ChatCompletionsClient(new HttpClient(new Handler()), profile);
            },
            cancellationToken: cts.Token));
        await McpConnectionsTests.WaitForAsync(() => !fixture.Running);
        Assert.False(fixture.Running);
        Assert.Empty(Directory.Exists(Sessions)
            ? Directory.GetFiles(Sessions, "*.jsonl").Where(path => !path.EndsWith(".log.jsonl", StringComparison.Ordinal))
            : []);
    }

    [Fact]
    public async Task CreateAsync_WithConfiguredMcpServers_ReturnsReplWithOperationalTools()
    {
        using var fixture = new StdioMcpFixture();
        var settings = Settings(new() { ["healthy"] = fixture.Settings });
        await using var repl = await CreateAsync(settings, new Handler());
        Assert.Contains(repl.Tools, t => t.Name == "mcp__healthy__echo");
    }

    [Fact]
    public async Task DuplicateNestedSchemaKeysOmitOnlyMalformedServerAndHealthyPeerCompletesTurn()
    {
        using var bad = new StdioMcpFixture(malformedSchema: true);
        using var healthy = new StdioMcpFixture();
        var settings = Settings(new() { ["bad"] = bad.Settings, ["healthy"] = healthy.Settings });
        var handler = new Handler(); var errors = new StringWriter();
        await using var repl = await CreateAsync(settings, handler, errors: errors);
        Assert.Equal(0, await repl.RunOneShotAsync("hello"));
        string tools = Tools(Assert.Single(handler.Bodies)).GetRawText();
        Assert.Contains("mcp__healthy__echo", tools);
        Assert.DoesNotContain("mcp__bad", tools);
        Assert.Contains("MCP server 'bad'", errors.ToString());
        await McpConnectionsTests.WaitForAsync(() => !bad.Running);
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
        var results = JsonDocument.Parse(handler.Bodies[1]).RootElement.GetProperty("messages").EnumerateArray()
            .Where(m => m.GetProperty("role").GetString() == "tool")
            .Select(m => m.GetProperty("content").GetString()!).ToArray();
        Assert.Equal(2, results.Length);
        Assert.Contains(results, result => result.Contains("raw.stdio:stdio-argument"));
        Assert.Contains(results, result => result.Contains("raw.http:http-argument"));
    }

    [Fact]
    public async Task PostStartupStderrRoutesToCurrentSessionAndDoesNotAccumulateInStartupBuffer()
    {
        using var first = new StdioMcpFixture();
        using var second = new StdioMcpFixture();
        var settings = Settings(new() { ["alpha"] = first.Settings, ["beta"] = second.Settings });
        var buffer = new BufferedHookDiagnostics();
        await using var repl = await CreateAsync(settings, new Handler(), buffer: buffer);
        string firstId = repl.Session.SessionId;
        string firstLog = Path.Combine(Sessions, firstId + ".log.jsonl");
        async Task EmitBothAsync(int times)
        {
            for (int i = 0; i < times; i++) { await first.EmitChangedAsync(); await second.EmitChangedAsync(); }
            await Task.Delay(200);
        }
        void AssertOnePerServer(string log)
        {
            Assert.Equal(1, StderrRecords(log, "alpha"));
            Assert.Equal(1, StderrRecords(log, "beta"));
        }
        // Each server's startup stderr line is recorded once; later lines in the same session log are throttled.
        await McpConnectionsTests.WaitForAsync(() => StderrRecords(firstLog, "alpha") == 1 && StderrRecords(firstLog, "beta") == 1);
        await EmitBothAsync(3);
        AssertOnePerServer(firstLog);
        await repl.RunOneShotAsync("save");
        string adoptedId;
        await using (var target = await CreateAsync(Settings([]), new Handler()))
        {
            await target.RunOneShotAsync("save"); adoptedId = target.Session.SessionId;
        }
        Assert.True(await repl.ResumeAsync(adoptedId, null));
        string adoptedLog = Path.Combine(Sessions, adoptedId + ".log.jsonl");
        await first.EmitChangedAsync(); await second.EmitChangedAsync();
        await McpConnectionsTests.WaitForAsync(() => StderrRecords(adoptedLog, "alpha") == 1 && StderrRecords(adoptedLog, "beta") == 1);
        await EmitBothAsync(2);
        AssertOnePerServer(adoptedLog);
        // Resuming back into the first session reuses that log, which already holds one record per server.
        Assert.True(await repl.ResumeAsync(firstId, null));
        await EmitBothAsync(2);
        AssertOnePerServer(firstLog);
        AssertOnePerServer(adoptedLog);
        Assert.DoesNotContain("POST_START_SECRET", File.ReadAllText(adoptedLog));
        Assert.DoesNotContain("POST_START_SECRET", File.ReadAllText(firstLog));
        var sink = new CollectingSink(); buffer.DrainTo(sink);
        Assert.Equal(0, sink.Count);
    }

    private static int StderrRecords(string log, string server) => !File.Exists(log) ? 0 : Lines(log).Count(l =>
        l.TryGetProperty("kind", out var kind) && kind.GetString() == "mcp" &&
        l.TryGetProperty("reason", out var reason) && reason.GetString() == "server-stderr" &&
        l.TryGetProperty("server", out var name) && name.GetString() == server);

    private sealed class CollectingSink : IHookDiagnostics
    {
        public int Count { get; private set; }
        public void Write(string kind, object fields) => Count++;
    }

    [Fact]
    public async Task ResumePlaceholderBuffersStartupDiagnosticsUntilAdoptedSession()
    {
        var settings = Settings([]);
        string id;
        await using (var first = await CreateAsync(settings, new Handler())) { await first.RunOneShotAsync("save"); id = first.Session.SessionId; }
        settings = settings with { Mcp = new(new() { ["broken"] = new(Type: "invalid") }) };
        await using var resumed = await CreateAsync(settings, new Handler(), defer: true);
        string placeholder = resumed.Session.SessionId;
        Assert.True(await resumed.ResumeAsync(id, null));
        Assert.False(File.Exists(Path.Combine(Sessions, placeholder + ".log.jsonl")));
        Assert.Contains("broken", File.ReadAllText(Path.Combine(Sessions, id + ".log.jsonl")));
    }

    [Fact]
    public async Task DisposeAsync_ReleasesConnectedMcpClients()
    {
        using var fixture = new StdioMcpFixture();
        await using var http = new HttpMcpFixture();
        var settings = Settings(new() { ["server"] = fixture.Settings, ["remote"] = new(Type: "http", Url: http.Url.ToString()) });
        await using (var repl = await CreateAsync(settings, new Handler()))
        {
            Assert.Contains(repl.Tools, t => t.Name == "mcp__server__echo");
        }
        await McpConnectionsTests.WaitForAsync(() => !fixture.Running);
        Assert.True(http.Deleted);
    }
}
