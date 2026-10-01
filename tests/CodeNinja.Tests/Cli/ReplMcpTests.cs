using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.CodeIntel;
using CodeNinja.Config;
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
    private Repl Create(Settings settings, Handler handler, string input = "", StringWriter? errors = null,
        StringWriter? output = null, bool defer = false, Func<Profile, Microsoft.Extensions.AI.IChatClient>? factory = null,
        AgentMode mode = AgentMode.Ask, BufferedHookDiagnostics? buffer = null)
    {
        Directory.CreateDirectory(Project);
        return new Repl(Project, settings, settings.Profiles!["first"],
            new ConsoleTerminal(new StringReader(input), output ?? new StringWriter(), errors ?? new StringWriter()),
            clientFactory: factory ?? (p => new ChatCompletionsClient(new HttpClient(handler), p)),
            sessionFolder: Sessions, profileName: "first", repoMap: RepoMapSnapshot.Empty, deferRepoMap: defer,
            repoMapFactory: (_, _, _) => Task.FromResult(RepoMapSnapshot.Empty), userHomeOverride: Home,
            initialMode: mode, diagnosticsBuffer: buffer);
    }
    private sealed class Handler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        public Action<int>? OnRequest { get; init; }
        public (string Name, object Arguments)[] Calls { get; init; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            OnRequest?.Invoke(Bodies.Count);
            object delta = Bodies.Count == 1 && Calls.Length > 0 ? new
            {
                tool_calls = Calls.Select((call, index) => new
                {
                    index, id = $"mcp-call-{index}", type = "function",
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

    [Fact]
    public async Task ActualModelRequestsContainSortedCanonicalStdioAndHttpToolsFrozenAcrossTurnsProfilesAndListChanged()
    {
        using var stdio = new StdioMcpFixture(["z.tool", "a"]);
        await using var http = new HttpMcpFixture();
        var settings = Settings(new() { ["stdio"] = stdio.Settings, ["http"] = new(Type: "http", Url: http.Url.ToString()) });
        var handler = new Handler { OnRequest = count =>
        {
            if (count == 1)
            {
                File.WriteAllText(stdio.ToolFile, "[\"new-tool\"]"); http.Tools = ["new-remote"];
                stdio.EmitChangedAsync().GetAwaiter().GetResult();
            }
        }};
        using var repl = Create(settings, handler, "first\nsecond\n/profile second\nthird\n/exit\n");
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
        repl.Dispose();
        Assert.All(Lines(repl.SessionFilePath).Where(l => l.TryGetProperty("prefix", out _)),
            l => Assert.Equal(initialHash, l.GetProperty("prefix").GetProperty("tools").GetString()));
        await McpConnectionsTests.WaitForAsync(() => !stdio.Running); Assert.True(http.Deleted);
    }

    [Fact]
    public async Task FreshCliResumeDiscoversUpdatesWhileInteractiveResumeRetainsFrozenTools()
    {
        using var fixture = new StdioMcpFixture(["old"]);
        var settings = Settings(new() { ["server"] = fixture.Settings });
        string id, path;
        using (var first = Create(settings, new Handler()))
        {
            await first.RunOneShotAsync("save"); id = first.Session.SessionId; path = first.SessionFilePath;
        }
        File.WriteAllText(fixture.ToolFile, "[\"fresh\"]");
        var errors = new StringWriter(); var handler = new Handler();
        using (var resumed = Create(settings, handler, errors: errors, defer: true))
        {
            Assert.True(await resumed.ResumeAsync(id, null));
            await resumed.RunOneShotAsync("fresh");
            Assert.Contains("mcp__server__fresh", Tools(Assert.Single(handler.Bodies)).GetRawText());
            File.WriteAllText(fixture.ToolFile, "[\"later\"]");
            // Release and re-open the same stored target through another session, retaining this instance's snapshot.
            using (var target = Create(settings, new Handler())) { await target.RunOneShotAsync("target"); id = target.Session.SessionId; }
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
        using var repl = Create(settings, handler, errors: errors, output: output);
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
        Assert.Throws<IOException>(() => Create(settings, new Handler(), factory: _ => throw new IOException("provider failed")));
        await McpConnectionsTests.WaitForAsync(() => !fixture.Running);
        Assert.True(http.Deleted);
    }

    [Fact]
    public async Task ConstructorFailureAbortsBlockedHttpDeleteAfterShortGrace()
    {
        await using var http = new HttpMcpFixture { DeleteDelay = 30 };
        var settings = Settings(new() { ["remote"] = new(Type: "http", Url: http.Url.ToString()) });
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await Task.Run(() => Assert.Throws<IOException>(() => Create(settings, new Handler(),
            factory: _ => throw new IOException("provider failed")))).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(http.Deleted);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task DuplicateNestedSchemaKeysOmitOnlyMalformedServerAndHealthyPeerCompletesTurn()
    {
        using var bad = new StdioMcpFixture(malformedSchema: true);
        using var healthy = new StdioMcpFixture();
        var settings = Settings(new() { ["bad"] = bad.Settings, ["healthy"] = healthy.Settings });
        var handler = new Handler(); var errors = new StringWriter();
        using var repl = Create(settings, handler, errors: errors);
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
        using var repl = Create(settings, handler, mode: AgentMode.Edit);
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
        using var stdio = new StdioMcpFixture();
        var settings = Settings(new() { ["stdio"] = stdio.Settings });
        var buffer = new BufferedHookDiagnostics();
        using var repl = Create(settings, new Handler(), buffer: buffer);
        string firstLog = Path.Combine(Sessions, repl.Session.SessionId + ".log.jsonl");
        await McpConnectionsTests.WaitForAsync(() => File.Exists(firstLog));
        int before = Lines(firstLog).Length;
        await stdio.EmitChangedAsync();
        await McpConnectionsTests.WaitForAsync(() => Lines(firstLog).Length > before);
        string adoptedId;
        using (var target = Create(Settings([]), new Handler()))
        {
            await target.RunOneShotAsync("save"); adoptedId = target.Session.SessionId;
        }
        Assert.True(await repl.ResumeAsync(adoptedId, null));
        string adoptedLog = Path.Combine(Sessions, adoptedId + ".log.jsonl");
        await stdio.EmitChangedAsync();
        await McpConnectionsTests.WaitForAsync(() => File.Exists(adoptedLog) && File.ReadAllText(adoptedLog).Contains("server-stderr"));
        Assert.DoesNotContain("POST_START_SECRET", File.ReadAllText(adoptedLog));
        var sink = new CollectingSink(); buffer.DrainTo(sink);
        Assert.Equal(0, sink.Count);
    }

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
        using (var first = Create(settings, new Handler())) { await first.RunOneShotAsync("save"); id = first.Session.SessionId; }
        settings = settings with { Mcp = new(new() { ["broken"] = new(Type: "invalid") }) };
        using var resumed = Create(settings, new Handler(), defer: true);
        string placeholder = resumed.Session.SessionId;
        Assert.True(await resumed.ResumeAsync(id, null));
        Assert.False(File.Exists(Path.Combine(Sessions, placeholder + ".log.jsonl")));
        Assert.Contains("broken", File.ReadAllText(Path.Combine(Sessions, id + ".log.jsonl")));
    }
}
