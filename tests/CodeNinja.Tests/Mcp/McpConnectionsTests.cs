using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Mcp;
using CodeNinja.Tests.Config;
using CodeNinja.Tools;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace CodeNinja.Tests.Mcp;

public sealed class McpConnectionsTests
{
    private static McpSettings Settings(params (string Name, McpServerSettings Settings)[] servers) =>
        new(servers.ToDictionary(x => x.Name, x => x.Settings));

    [Fact]
    public async Task SuccessfulCurrentDiscoveryUses20260728WithoutInitialize()
    {
        using var fixture = new StdioMcpFixture(currentDiscovery: true);
        await using var catalog = await McpConnections.ConnectAsync(fixture.Root, Settings(("current", fixture.Settings)));
        Assert.Single(catalog.Tools);
        Assert.DoesNotContain(fixture.Messages, m => m.TryGetProperty("method", out var method) && method.GetString() == "initialize");
        var list = Assert.Single(fixture.Messages, m => m.TryGetProperty("method", out var method) && method.GetString() == "tools/list");
        Assert.Equal("2026-07-28", list.GetProperty("params").GetProperty("_meta").GetProperty("io.modelcontextprotocol/protocolVersion").GetString());
    }

    [Theory]
    [InlineData(4294968)]
    [InlineData(int.MaxValue)]
    public async Task LargePositiveTimeoutStillConnectsHealthyServers(int seconds)
    {
        using var fixture = new StdioMcpFixture();
        await using var catalog = await McpConnections.ConnectAsync(fixture.Root,
            Settings(("large", fixture.Settings)) with { ConnectTimeout = seconds });
        Assert.Single(catalog.Tools);
    }

    [Fact]
    public async Task NormalStdioDisposalAndCallerCancellationStayBounded()
    {
        using var fixture = new StdioMcpFixture();
        var catalog = await McpConnections.ConnectAsync(fixture.Root, Settings(("normal", fixture.Settings)));
        await catalog.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        await WaitForAsync(() => !fixture.Running);

        using var slow = new StdioMcpFixture(delay: 5);
        using var cancellation = new CancellationTokenSource(200);
        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => McpConnections.ConnectAsync(slow.Root,
            Settings(("slow", slow.Settings)), cancellationToken: cancellation.Token));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2));
        await WaitForAsync(() => !slow.Running);
    }

    [Fact]
    public async Task NormalHttpDisposalAbortsBlockedDeleteAfterShortGrace()
    {
        await using var fixture = new HttpMcpFixture { DeleteDelay = 30 };
        var catalog = await McpConnections.ConnectAsync(".", Settings(("http", new(Type: "http", Url: fixture.Url.ToString()))));
        var clock = Stopwatch.StartNew();
        await catalog.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(fixture.Deleted);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2));
        await catalog.DisposeAsync();
    }

    [Fact]
    public async Task MultiPageToolsAreAggregatedBeforeLiteralFiltering()
    {
        using var fixture = new StdioMcpFixture(pages: [["first", "deny"], ["second", "hidden"], ["third"]]);
        var settings = fixture.Settings with { Tools = new(Allow: ["first", "deny", "second", "third"], Deny: ["deny"]) };
        await using var catalog = await McpConnections.ConnectAsync(fixture.Root, Settings(("paged", settings)));
        Assert.Equal(new[] { "first", "second", "third" }, catalog.Tools.Select(t => t.RawName));
        var pages = fixture.Messages.Where(m => m.TryGetProperty("method", out var method) && method.GetString() == "tools/list").ToArray();
        Assert.Equal(3, pages.Length);
        Assert.Equal("1", pages[1].GetProperty("params").GetProperty("cursor").GetString());
        Assert.Equal("2", pages[2].GetProperty("params").GetProperty("cursor").GetString());
    }

    [Fact]
    public async Task LaterPageUsesRemainingStartupBudgetAndReleasesServer()
    {
        using var slow = new StdioMcpFixture(delay: .3, pages: [["first"], ["second"]], laterPageDelay: .7);
        using var healthy = new StdioMcpFixture();
        var warnings = new List<string>();
        await using var catalog = await McpConnections.ConnectAsync(slow.Root,
            Settings(("slow", slow.Settings), ("healthy", healthy.Settings)) with { ConnectTimeout = 1 }, warnings.Add);
        Assert.Equal("healthy", Assert.Single(catalog.Tools).Server);
        Assert.Contains("timed out", Assert.Single(warnings));
        Assert.Equal(2, slow.Messages.Count(m => m.TryGetProperty("method", out var method) && method.GetString() == "tools/list"));
        await WaitForAsync(() => !slow.Running);
    }

    [Fact]
    public async Task InitializeAndDiscoveryShareOneBudgetEvenWhenEachPhaseFitsAlone()
    {
        using var slow = new StdioMcpFixture(delay: .6);
        using var healthy = new StdioMcpFixture();
        var warnings = new List<string>();
        await using var catalog = await McpConnections.ConnectAsync(slow.Root,
            Settings(("slow", slow.Settings), ("healthy", healthy.Settings)) with { ConnectTimeout = 1 }, warnings.Add);
        Assert.Equal("healthy", Assert.Single(catalog.Tools).Server);
        Assert.Contains("timed out", Assert.Single(warnings));
        Assert.Contains(slow.Messages, m => m.TryGetProperty("method", out var method) && method.GetString() == "tools/list");
        await WaitForAsync(() => !slow.Running);
    }

    [Fact]
    public async Task RealStdioFallbackOmitsCapabilitiesRejectsUnsupportedRequestsAndRoutesRawIdentity()
    {
        using var fixture = new StdioMcpFixture(["raw.name"], unsupported: true);
        await using (var catalog = await McpConnections.ConnectAsync(fixture.Root, Settings(("server", fixture.Settings))))
        {
            var tool = Assert.Single(catalog.Tools);
            Assert.Equal("mcp__server__raw_name", tool.Name);
            Assert.Contains("raw.name:hello", await tool.Invoke(new Dictionary<string, object?> { ["value"] = "hello" }, default));
            await WaitForAsync(() => fixture.Messages.Count(m => m.TryGetProperty("error", out _)) == 3);
            var initialize = Assert.Single(fixture.Messages, m => m.TryGetProperty("method", out var method) && method.GetString() == "initialize");
            Assert.Equal("2025-11-25", initialize.GetProperty("params").GetProperty("protocolVersion").GetString());
            Assert.Empty(initialize.GetProperty("params").GetProperty("capabilities").EnumerateObject());
            Assert.Contains(fixture.Messages, m => m.TryGetProperty("method", out var method) && method.GetString() == "server/discover");
            Assert.All(fixture.Messages.Where(m => m.TryGetProperty("error", out _)), m => Assert.Equal(-32601, m.GetProperty("error").GetProperty("code").GetInt32()));
        }
        await WaitForAsync(() => !fixture.Running);
    }

    [Fact]
    public async Task StdioAndHttpConnectAndDiscoverInParallelAndReleaseOwnedResources()
    {
        using var stdio = new StdioMcpFixture(delay: .35);
        await using var http = new HttpMcpFixture { Delay = .35 };
        var clock = Stopwatch.StartNew();
        await using (var catalog = await McpConnections.ConnectAsync(stdio.Root,
            Settings(("stdio", stdio.Settings), ("http", new(Type: "http", Url: http.Url.ToString())))))
        {
            Assert.Equal(2, catalog.Tools.Count);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1.3), $"Elapsed {clock.Elapsed}");
            Assert.Equal("2025-11-25", Assert.Single(http.Requests, r => r.Message.GetProperty("method").GetString() == "initialize")
                .Message.GetProperty("params").GetProperty("protocolVersion").GetString());
        }
        await WaitForAsync(() => !stdio.Running);
        Assert.True(http.Deleted);
    }

    [Fact]
    public async Task UrlWithoutTypeUsesHttpAndMixedDefinitionsWarn()
    {
        await using var http = new HttpMcpFixture();
        var warnings = new List<string>();
        await using var catalog = await McpConnections.ConnectAsync(Path.GetTempPath(), Settings(
            ("implicit", new(Url: http.Url.ToString())),
            ("mixed-stdio", new(Type: "stdio", Command: "python3", Url: http.Url.ToString())),
            ("mixed-http", new(Type: "http", Command: "python3", Url: http.Url.ToString()))), warnings.Add);
        Assert.Contains(catalog.Tools, t => t.Server == "implicit");
        Assert.DoesNotContain(catalog.Tools, t => t.Server.StartsWith("mixed", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains("'mixed-stdio'", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains("'mixed-http'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExpandsTransportValuesAndUsesProjectWorkingDirectoryWithoutLeakingStderr()
    {
        using var fixture = new StdioMcpFixture();
        await using var http = new HttpMcpFixture();
        string suffix = Guid.NewGuid().ToString("N");
        string command = "CN_MCP_CMD_" + suffix, script = "CN_MCP_SCRIPT_" + suffix,
            secret = "CN_MCP_SECRET_" + suffix, url = "CN_MCP_URL_" + suffix;
        Environment.SetEnvironmentVariable(command, "python3");
        Environment.SetEnvironmentVariable(script, fixture.Script);
        Environment.SetEnvironmentVariable(secret, "private-transport-value");
        Environment.SetEnvironmentVariable(url, http.Url.ToString());
        try
        {
            var config = fixture.Settings with { Command = "${" + command + "}",
                Args = ["${" + script + "}", .. fixture.Settings.Args!.Skip(1)],
                Env = new() { ["CN_MCP_TEST_VALUE"] = "${" + secret + "}" } };
            var warnings = new List<string>();
            var diagnostics = new BufferedHookDiagnostics();
            await using var catalog = await McpConnections.ConnectAsync(fixture.Root, Settings(("stdio", config),
                ("http", new(Type: "http", Url: "${" + url + "}", Headers: new() { ["X-Fixture"] = "${" + secret + "}" }))), warnings.Add, diagnostics);
            Assert.Equal(2, catalog.Tools.Count);
            Assert.Equal(fixture.Root, fixture.Messages[0].GetProperty("cwd").GetString());
            Assert.Equal("private-transport-value", fixture.Messages[0].GetProperty("testEnv").GetString());
            Assert.All(http.Requests, r => Assert.Equal("private-transport-value", r.Header));
            Assert.Empty(warnings);
            var sink = new Sink(); diagnostics.DrainTo(sink);
            Assert.Contains("server-stderr", sink.Text);
            Assert.DoesNotContain("SECRET_STDERR", sink.Text);
            Assert.DoesNotContain("private-transport-value", sink.Text);
        }
        finally { foreach (var name in new[] { command, script, secret, url }) Environment.SetEnvironmentVariable(name, null); }
    }

    [Fact]
    public async Task FailedSlowMalformedAndMissingVariableServersAreOmittedWhileHealthyPeerSurvives()
    {
        using var healthy = new StdioMcpFixture();
        using var slow = new StdioMcpFixture(delay: 3);
        using var failed = new StdioMcpFixture(failList: true);
        var warnings = new List<string>();
        var sink = new Sink();
        await using var catalog = await McpConnections.ConnectAsync(healthy.Root,
            Settings(("healthy", healthy.Settings), ("slow", slow.Settings), ("failed", failed.Settings),
                ("missing", new(Command: "${CN_MCP_NONEXISTENT_" + Guid.NewGuid().ToString("N") + "}")),
                ("invalid", new(Type: "secret-invalid-transport")), ("empty", new())) with { ConnectTimeout = 1 },
            message => { lock (warnings) warnings.Add(message); }, sink);
        Assert.Equal("healthy", Assert.Single(catalog.Tools).Server);
        Assert.Equal(5, warnings.Count);
        foreach (var name in new[] { "slow", "failed", "missing", "invalid", "empty" })
            Assert.Contains(warnings, w => w.Contains($"'{name}'"));
        Assert.Contains(warnings, w => w.Contains("missing environment variable"));
        Assert.DoesNotContain("SECRET_ERROR", sink.Text);
        Assert.DoesNotContain("secret-invalid-transport", string.Join("", warnings));
        await WaitForAsync(() => !slow.Running && !failed.Running);
    }

    // x, BEL (U+0007), C1 CSI (U+009B), RLO (U+202E), y: a server name whose display label is "x___y".
    private const string UnsafeName = "x\u0007\u009b\u202ey";

    [Theory]
    [InlineData(false, "connection or tool discovery failed")]
    [InlineData(true, "missing environment variable 'V___W'")]
    public async Task FailedServerWarningAndRecordUseSafeLabels(bool missingVariable, string reason)
    {
        var warnings = new List<string>();
        var sink = new Sink();
        var server = missingVariable
            ? new McpServerSettings(Command: "${V\u0007\u009b\u202eW}")
            : new McpServerSettings(Type: "secret-invalid-transport");
        await using var catalog = await McpConnections.ConnectAsync(".", Settings((UnsafeName, server)),
            message => { lock (warnings) warnings.Add(message); }, sink);
        Assert.Empty(catalog.Tools);
        string warning = Assert.Single(warnings);
        Assert.Equal($"warning: MCP server 'x___y': {reason}; continuing without its tools", warning);
        McpSettingsTests.AssertSafeLabelText(warning);
        var (kind, fields) = Assert.Single(sink.Records);
        Assert.Equal("mcp", kind);
        var record = JsonSerializer.SerializeToElement(fields);
        Assert.Equal("x___y", record.GetProperty("server").GetString());
        Assert.Equal(reason, record.GetProperty("reason").GetString());
        McpSettingsTests.AssertSafeLabelText(record.GetProperty("reason").GetString()!);
    }

    [Fact]
    public async Task StderrRecordUsesSafeLabelWhileToolKeepsRawServerNameAndAlias()
    {
        // x, BEL, C1 CSI, RLO, tag A (U+E0041), y: the label turns the tag's surrogate pair into one '_' but the alias
        // into two, so the raw name's alias (five '_') differs from the label's alias (four '_').
        const string name = "x\u0007\u009b\u202e\U000E0041y", label = "x____y";
        using var fixture = new StdioMcpFixture();
        var sink = new Sink();
        await using var catalog = await McpConnections.ConnectAsync(fixture.Root, Settings((name, fixture.Settings)),
            diagnostics: sink);
        var tool = Assert.Single(catalog.Tools);
        Assert.Equal(name, tool.Server);
        Assert.Equal("echo", tool.RawName);
        Assert.Equal(McpToolNames.Create([(name, "echo")])[(name, "echo")], tool.Name);
        Assert.NotEqual(McpToolNames.Create([(label, "echo")])[(label, "echo")], tool.Name);
        // The stderr callback is asynchronous; the fixture writes to stderr at startup.
        await WaitForAsync(() => sink.Records.Any(r => r.Fields is McpStderrDiagnostic));
        Assert.All(sink.Records, r =>
        {
            Assert.Equal("mcp", r.Kind);
            Assert.Equal(label, Assert.IsType<McpStderrDiagnostic>(r.Fields).Server);
        });
    }

    [Fact]
    public async Task CallerCancellationPropagatesAndReleasesHealthyAndStartingClients()
    {
        using var healthy = new StdioMcpFixture();
        using var slow = new StdioMcpFixture(delay: 3);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => McpConnections.ConnectAsync(healthy.Root,
            Settings(("healthy", healthy.Settings), ("slow", slow.Settings)), cancellationToken: cancellation.Token));
        await WaitForAsync(() => !healthy.Running && !slow.Running);
    }

    [Fact]
    public async Task HttpDiscoveryTimeoutAndCallerCancellationDoNotWaitForUnresponsiveSessionCleanup()
    {
        await using var slow = new HttpMcpFixture { ListDelay = 5 };
        var clock = Stopwatch.StartNew();
        var warnings = new List<string>();
        await using var omitted = await McpConnections.ConnectAsync(".",
            Settings(("slow-http", new(Type: "http", Url: slow.Url.ToString()))) with { ConnectTimeout = 1 }, warnings.Add);
        Assert.Empty(omitted.Tools);
        Assert.Contains("timed out", Assert.Single(warnings));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2));

        using var stdio = new StdioMcpFixture(delay: 5);
        await using var healthy = new HttpMcpFixture { DeleteDelay = 5 };
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        clock.Restart();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => McpConnections.ConnectAsync(stdio.Root,
            Settings(("healthy-http", new(Type: "http", Url: healthy.Url.ToString())), ("slow-stdio", stdio.Settings)),
            cancellationToken: cancellation.Token));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2));
        await WaitForAsync(() => !stdio.Running);
    }

    [Fact]
    public async Task CallerCancellationContainsThrowingHttpTransportDisposalInBudgetCallback()
    {
        await using var slow = new HttpMcpFixture { ListDelay = 5 };
        ThrowingDisposeTransport? created = null;
        using var cancellation = new CancellationTokenSource();
        var clock = Stopwatch.StartNew();
        var connect = ConnectCoreAsync(".", Settings(("slow-http", new(Type: "http", Url: slow.Url.ToString()))),
            null, options => created = new ThrowingDisposeTransport(options), cancellation.Token);
        // tools/list in flight means the transport exists and the budget callback is registered.
        await WaitForAsync(() => { lock (slow.Requests) return slow.Requests.Any(r => r.Message.GetProperty("method").GetString() == "tools/list"); });
        cancellation.Cancel(); // Callbacks run synchronously here; a leaked disposal failure throws AggregateException.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect);
        Assert.True(created!.DisposedFromBudgetCallback);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"Elapsed {clock.Elapsed}");
    }

    [Fact]
    public async Task StartupTimeoutContainsThrowingHttpTransportDisposalOnTimerThread()
    {
        await using var slow = new HttpMcpFixture { ListDelay = 5 };
        ThrowingDisposeTransport? created = null;
        var warnings = new List<string>();
        var clock = Stopwatch.StartNew();
        await using var omitted = await ConnectCoreAsync(".",
            Settings(("slow-http", new(Type: "http", Url: slow.Url.ToString()))) with { ConnectTimeout = 1 },
            warnings.Add, options => created = new ThrowingDisposeTransport(options), default);
        Assert.Empty(omitted.Tools);
        Assert.Contains("startup timed out", Assert.Single(warnings));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"Elapsed {clock.Elapsed}");
        Assert.True(created!.DisposedFromBudgetCallback);
    }

    private static Task<McpConnections> ConnectCoreAsync(string root, McpSettings settings, Action<string>? warning,
        Func<HttpClientTransportOptions, IClientTransport> httpTransportFactory, CancellationToken cancellationToken) =>
        (Task<McpConnections>)typeof(McpConnections).GetMethod("ConnectCoreAsync", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [root, settings, warning, null, httpTransportFactory, cancellationToken])!;

    /// <summary>Wraps a real HTTP transport; disposal releases it, then throws to exercise the cleanup guard.</summary>
    private sealed class ThrowingDisposeTransport(HttpClientTransportOptions options) : IClientTransport, IAsyncDisposable
    {
        private readonly HttpClientTransport _inner = new(options);
        private int _fromBudgetCallback;
        // Catch-path cleanup also disposes the transport, so only a call from the registered budget
        // callback lambda (<ConnectServerAsync>b__*) proves the guarded callback path ran.
        public bool DisposedFromBudgetCallback => Volatile.Read(ref _fromBudgetCallback) != 0;
        public string Name => _inner.Name;
        public Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default) => _inner.ConnectAsync(cancellationToken);
        public async ValueTask DisposeAsync()
        {
            if (new StackTrace().GetFrames().Any(f => f.GetMethod()?.Name.StartsWith("<ConnectServerAsync>b__", StringComparison.Ordinal) == true))
                Interlocked.Exchange(ref _fromBudgetCallback, 1);
            await _inner.DisposeAsync();
            throw new InvalidOperationException("transport disposal failed");
        }
    }

    [Fact]
    public async Task LiteralOrdinalAllowDenyFiltersPrecedeAliasingAndEmptyAllowExposesNothing()
    {
        using var fixture = new StdioMcpFixture(["One", "one", "a.b", "deny"]);
        var rules = fixture.Settings with { Tools = new(Allow: ["One", "a.b", "deny"], Deny: ["deny"]) };
        await using (var catalog = await McpConnections.ConnectAsync(fixture.Root, Settings(("filter", rules))))
            Assert.Equal(new[] { "One", "a.b" }, catalog.Tools.Select(t => t.RawName).ToArray());
        await using var empty = await McpConnections.ConnectAsync(fixture.Root,
            Settings(("empty", fixture.Settings with { Tools = new(Allow: []) })));
        Assert.Empty(empty.Tools);
    }

    [Fact]
    public void AliasesAreUniqueValidBoundedAndIndependentOfOrderIncludingSeparatorAndTruncationCollisions()
    {
        (string, string)[] names = [("a.b", "x"), ("a_b", "x"), ("a__b", "c"), ("a", "b__c"),
            ("server", new string('x', 100) + "a"), ("server", new string('x', 100) + "b"), ("字", "💡"), ("ok", "plain")];
        var forward = McpToolNames.Create(names); var reverse = McpToolNames.Create(names.Reverse());
        Assert.Equal(names.Length, forward.Values.Distinct().Count());
        Assert.All(forward, pair => { Assert.Equal(pair.Value, reverse[pair.Key]); Assert.Matches("^[A-Za-z0-9_-]{1,64}$", pair.Value); });
        Assert.Equal("mcp__ok__plain", forward[("ok", "plain")]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CallerCancellationAndSharedToolTimeoutDoNotPoisonConnectedServer(bool remote, bool timeout)
    {
        using var stdio = new StdioMcpFixture(callDelay: 1.3);
        await using var http = new HttpMcpFixture { Tools = ["echo"], CallDelay = 1.3 };
        var server = remote ? new McpServerSettings(Type: "http", Url: http.Url.ToString()) : stdio.Settings;
        await using var catalog = await McpConnections.ConnectAsync(stdio.Root, Settings(("server", server)));
        var tool = Assert.Single(McpTools.Create(catalog));
        Assert.False(tool.ManagesOwnTimeout);
        Assert.False(tool.PreserveSuccessfulResult);
        string folder = Path.Combine(stdio.Root, "session");
        var invoker = new ToolInvoker(folder, "test", new ToolSettings(TimeoutSeconds: timeout ? 1 : 10),
            new ModeGate(stdio.Root) { Mode = AgentMode.Edit });
        Microsoft.Extensions.AI.FunctionInvocationContext Context(string value, string id) => new()
        {
            Function = tool,
            Arguments = new Microsoft.Extensions.AI.AIFunctionArguments(new Dictionary<string, object?> { ["value"] = value }),
            CallContent = new Microsoft.Extensions.AI.FunctionCallContent(id, tool.Name)
        };
        using var cancellation = new CancellationTokenSource();
        var invocation = invoker.InvokeAsync(Context("slow", "slow"), cancellation.Token).AsTask();
        if (!timeout)
        {
            await WaitForAsync(() =>
            {
                if (!remote) return stdio.Messages.Any(m => m.TryGetProperty("method", out var method) && method.GetString() == "tools/call");
                lock (http.Requests) return http.Requests.Any(r => r.Message.GetProperty("method").GetString() == "tools/call");
            });
            cancellation.Cancel();
        }
        Assert.Equal(timeout ? "error: timed out after 1s" : "error: cancelled",
            await invocation);
        Assert.Equal("echo:healthy", await invoker.InvokeAsync(Context("healthy", "healthy"), default));
        Assert.Single(catalog.Tools);
    }

    [Fact]
    public async Task InvokeAfterDisposalThrowsObjectDisposedException()
    {
        using var fixture = new StdioMcpFixture();
        var catalog = await McpConnections.ConnectAsync(fixture.Root, Settings(("server", fixture.Settings)));
        var tool = Assert.Single(catalog.Tools);
        await catalog.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            tool.Invoke(new Dictionary<string, object?> { ["value"] = "after" }, default));
        Assert.DoesNotContain(fixture.Messages, m => m.TryGetProperty("method", out var method) && method.GetString() == "tools/call");
    }

    [Fact]
    public async Task HttpMissingReplyReturnsFixedTextWithoutLatchingServer()
    {
        await using var http = new HttpMcpFixture();
        await using var catalog = await McpConnections.ConnectAsync(".", Settings(("server", new(Type: "http", Url: http.Url.ToString()))));
        var tool = Assert.Single(catalog.Tools);
        Assert.Equal("error: MCP call failed", await tool.Invoke(new Dictionary<string, object?> { ["value"] = "no-reply" }, default));
        Assert.Equal("remote:later", await tool.Invoke(new Dictionary<string, object?> { ["value"] = "later" }, default));
        lock (http.Requests)
            Assert.Equal(2, http.Requests.Count(r => r.Message.GetProperty("method").GetString() == "tools/call"));
    }

    internal static async Task WaitForAsync(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (!predicate()) await Task.Delay(20, timeout.Token);
    }
    private sealed class Sink : IHookDiagnostics
    {
        private readonly List<string> _events = [];
        private readonly List<(string Kind, object Fields)> _records = [];
        public string Text { get { lock (_events) return string.Join("\n", _events); } }
        public (string Kind, object Fields)[] Records { get { lock (_events) return [.. _records]; } }
        public void Write(string kind, object fields)
        {
            lock (_events)
            {
                _events.Add(kind + JsonSerializer.Serialize(fields));
                _records.Add((kind, fields));
            }
        }
    }
}
