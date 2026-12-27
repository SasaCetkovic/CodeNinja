using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Config;
using CodeNinja.Mcp;
using CodeNinja.Tools;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodeNinja.Tests.Mcp;

/// <summary>
/// MCP server connections against the stdio and HTTP fixtures: discovery, filtering, failures that omit one server,
/// transport values, cancellation, tool-call timeouts and alias naming.
/// </summary>
public sealed class McpConnectionsTests
{
    private static McpSettings Settings(params (string Name, McpServerSettings Settings)[] servers) =>
        new(servers.ToDictionary(x => x.Name, x => x.Settings));

    private static bool IsMethod(JsonElement message, string name) =>
        message.TryGetProperty("method", out var method) && method.GetString() == name;

    [Fact]
    public async Task DiscoveryUsesTheCurrentProtocolOrFallsBack_InParallel_AndDisposalReleasesEveryServer()
    {
        using var current = new StdioMcpFixture(currentDiscovery: true, holdList: true);
        using var fallback = new StdioMcpFixture(["raw.name"], unsupported: true, holdList: true);
        await using var http = new HttpMcpFixture { HoldList = true, DeleteDelay = 30 };
        var connecting = new McpConnector(NullLogger<McpConnector>.Instance).ConnectAsync(current.Root, Settings(("current", current.Settings),
            ("server", fallback.Settings), ("http", new(Type: "http", Url: http.Url.ToString()))));
        // Prove all three requests overlap, regardless of Python startup and JIT time.
        // Release the servers and take ownership even if the barrier times out.
        var overlap = Task.WhenAll(current.WaitForRequestAsync("tools/list"), fallback.WaitForRequestAsync("tools/list"),
            http.WaitForRequestAsync("tools/list"));
        await Task.WhenAny(overlap, connecting);
        current.ReleaseReply();
        fallback.ReleaseReply();
        http.ReleaseReply();
        var catalog = await connecting;
        var clock = new Stopwatch();
        try
        {
            await overlap;
            Assert.Equal(3, catalog.Tools.Count);

            // 2026-07-28: tools/list carries the protocol version, and nothing is initialized.
            Assert.DoesNotContain(current.Messages, m => IsMethod(m, "initialize"));
            var list = Assert.Single(current.Messages, m => IsMethod(m, "tools/list"));
            Assert.Equal("2026-07-28", list.GetProperty("params").GetProperty("_meta").GetProperty("io.modelcontextprotocol/protocolVersion").GetString());

            // A server without server/discover is initialized at 2025-11-25 with no capabilities and the csproj version
            // in clientInfo, and the requests the client does not support are rejected.
            Assert.Contains(fallback.Messages, m => IsMethod(m, "server/discover"));
            var initialize = Assert.Single(fallback.Messages, m => IsMethod(m, "initialize"));
            Assert.Equal("2025-11-25", initialize.GetProperty("params").GetProperty("protocolVersion").GetString());
            Assert.Empty(initialize.GetProperty("params").GetProperty("capabilities").EnumerateObject());
            var clientInfo = initialize.GetProperty("params").GetProperty("clientInfo");
            Assert.Equal("CodeNinja", clientInfo.GetProperty("name").GetString());
            Assert.Equal(ProductVersion.Current, clientInfo.GetProperty("version").GetString());
            await WaitForAsync(() => fallback.Messages.Count(m => m.TryGetProperty("error", out _)) == 3);
            Assert.All(fallback.Messages.Where(m => m.TryGetProperty("error", out _)),
                m => Assert.Equal(-32601, m.GetProperty("error").GetProperty("code").GetInt32()));
            Assert.Equal("2025-11-25", Assert.Single(http.Requests, r => IsMethod(r.Message, "initialize"))
                .Message.GetProperty("params").GetProperty("protocolVersion").GetString());

            // The alias routes to the raw tool name.
            var tool = Assert.Single(catalog.Tools, t => t.Server == "server");
            Assert.Equal("mcp__server__raw_name", tool.Name);
            Assert.Contains("raw.name:hello", await tool.Invoke(new Dictionary<string, object?> { ["value"] = "hello" }, default));
        }
        finally
        {
            // Disposal ends the processes and sends the HTTP DELETE, without waiting for a blocked reply.
            clock.Restart();
            await catalog.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        }
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"Elapsed {clock.Elapsed}");
        Assert.True(http.Deleted);
        await WaitForAsync(() => !current.Running && !fallback.Running);
    }

    [Fact]
    public async Task MultiPageToolsAreAggregatedBeforeLiteralFiltering()
    {
        using var fixture = new StdioMcpFixture(pages: [["first", "deny"], ["second", "hidden"], ["third"]]);
        var settings = fixture.Settings with { Tools = new(Allow: ["first", "deny", "second", "third"], Deny: ["deny"]) };
        await using (var catalog = await new McpConnector(NullLogger<McpConnector>.Instance).ConnectAsync(fixture.Root, Settings(("paged", settings))))
            Assert.Equal(new[] { "first", "second", "third" }, catalog.Tools.Select(t => t.RawName));
        var pages = fixture.Messages.Where(m => IsMethod(m, "tools/list")).ToArray();
        Assert.Equal(3, pages.Length);
        Assert.Equal("1", pages[1].GetProperty("params").GetProperty("cursor").GetString());
        Assert.Equal("2", pages[2].GetProperty("params").GetProperty("cursor").GetString());

        // Filters match names literally and ordinally, before aliasing; an empty allow-list exposes nothing.
        using var named = new StdioMcpFixture(["One", "one", "a.b", "deny"]);
        var rules = named.Settings with { Tools = new(Allow: ["One", "a.b", "deny"], Deny: ["deny"]) };
        await using (var catalog = await new McpConnector(NullLogger<McpConnector>.Instance).ConnectAsync(named.Root, Settings(("filter", rules))))
            Assert.Equal(new[] { "One", "a.b" }, catalog.Tools.Select(t => t.RawName).ToArray());
        await using var empty = await new McpConnector(NullLogger<McpConnector>.Instance).ConnectAsync(named.Root,
            Settings(("empty", named.Settings with { Tools = new(Allow: []) })));
        Assert.Empty(empty.Tools);
    }

    [Fact]
    public async Task AConnectedServer_IsADebugEvent_WithItsToolCount_InTheConnectorsCategory()
    {
        using var healthy = new StdioMcpFixture();
        var recorder = new RecordingLoggerProvider();
        using var factory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(recorder));

        await using var catalog = await new McpConnector(factory.CreateLogger<McpConnector>()).ConnectAsync(healthy.Root, Settings(("healthy", healthy.Settings)));

        var entry = Assert.Single(recorder.Entries, e => e.EventId.Name == "mcp-server-connected");
        Assert.Equal(LogLevel.Debug, entry.Level);
        Assert.Equal(typeof(McpConnector).FullName, entry.Category);
        Assert.Equal("healthy", Assert.Single(entry.Pairs, p => p.Key == "server").Value);
        Assert.Equal(catalog.Tools.Count, Assert.Single(entry.Pairs, p => p.Key == "toolCount").Value);
        Assert.NotEmpty(catalog.Tools);
    }

    [Fact]
    public async Task FailedSlowMalformedAndMissingVariableServersAreOmittedWhileHealthyPeerSurvives()
    {
        // A ready loopback listener isolates the one-second startup budget from Python process launch time.
        await using var healthy = new HttpMcpFixture { Tools = ["echo"] };
        using var slow = new StdioMcpFixture(holdList: true);
        using var failed = new StdioMcpFixture(failList: true);
        var warnings = new List<string>();
        var sink = new Sink();
        await using var catalog = await new McpConnector(sink.LoggerFor<McpConnector>()).ConnectAsync(slow.Root,
            Settings(("healthy", new(Type: "http", Url: healthy.Url.ToString())), ("slow", slow.Settings), ("failed", failed.Settings),
                ("missing", new(Command: "${CN_MCP_NONEXISTENT_" + Guid.NewGuid().ToString("N") + "}")),
                ("invalid", new(Type: "secret-invalid-transport")), ("empty", new())) with { ConnectTimeout = 1 },
            message => { lock (warnings) warnings.Add(message); });
        var peer = Assert.Single(catalog.Tools);
        Assert.Equal("healthy", peer.Server);
        Assert.Equal("echo:ok", await peer.Invoke(new Dictionary<string, object?> { ["value"] = "ok" }, default));
        Assert.Equal(5, warnings.Count);
        Assert.Contains(warnings, w => w.Contains("'slow': startup timed out"));
        foreach (var name in new[] { "slow", "failed", "missing", "invalid", "empty" })
            Assert.Contains(warnings, w => w.Contains($"'{name}'"));
        Assert.Contains(warnings, w => w.Contains("missing environment variable"));
        Assert.DoesNotContain("SECRET_ERROR", sink.Text);
        Assert.DoesNotContain("secret-invalid-transport", string.Join("", warnings));
        await WaitForAsync(() => !slow.Running && !failed.Running);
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
            var sink = new Sink();
            await using var catalog = await new McpConnector(sink.LoggerFor<McpConnector>()).ConnectAsync(fixture.Root, Settings(("stdio", config),
                ("http", new(Type: "http", Url: "${" + url + "}", Headers: new() { ["X-Fixture"] = "${" + secret + "}" }))), warnings.Add);
            Assert.Equal(2, catalog.Tools.Count);
            Assert.Equal(fixture.Root, fixture.Messages[0].GetProperty("cwd").GetString());
            Assert.Equal("private-transport-value", fixture.Messages[0].GetProperty("testEnv").GetString());
            Assert.All(http.Requests, r => Assert.Equal("private-transport-value", r.Header));
            Assert.Empty(warnings);
            Assert.Contains("server-stderr", sink.Text);
            Assert.DoesNotContain("SECRET_STDERR", sink.Text);
            Assert.DoesNotContain("private-transport-value", sink.Text);
        }
        finally { foreach (var name in new[] { command, script, secret, url }) Environment.SetEnvironmentVariable(name, null); }
    }

    [Fact]
    public async Task CallerCancellationPropagatesAndReleasesHealthyAndStartingClients()
    {
        using var healthy = new StdioMcpFixture();
        using var slow = new StdioMcpFixture(holdList: true);
        using var cancellation = new CancellationTokenSource();
        var recorder = new RecordingLoggerProvider();
        using var factory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Debug).AddProvider(recorder));
        var connecting = new McpConnector(factory.CreateLogger<McpConnector>()).ConnectAsync(healthy.Root,
            Settings(("healthy", healthy.Settings), ("slow", slow.Settings)), cancellationToken: cancellation.Token);
        var clock = new Stopwatch();
        try
        {
            await slow.WaitForRequestAsync("tools/list");
            await WaitForAsync(() => recorder.Entries.Any(e => e.EventId.Name == "mcp-server-connected" &&
                e.Pairs.Any(p => p.Key == "server" && Equals(p.Value, "healthy"))));
            Assert.False(connecting.IsCompleted);
        }
        finally
        {
            clock.Start();
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting);
        }
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"Elapsed {clock.Elapsed}");
        await WaitForAsync(() => !healthy.Running && !slow.Running);
    }

    [Theory]
    [InlineData(false, false, null)]
    [InlineData(false, true, null)]
    [InlineData(true, false, null)]
    [InlineData(true, true, null)]
    [InlineData(false, false, "discovery")]
    [InlineData(false, true, "discovery")]
    [InlineData(true, false, "discovery")]
    [InlineData(true, true, "discovery")]
    public async Task CallerCancellationAndSharedToolTimeoutDoNotPoisonConnectedServer(bool remote, bool timeout, string? exposure)
    {
        using var stdio = new StdioMcpFixture();
        await using var http = new HttpMcpFixture { Tools = ["echo"] };
        var server = remote ? new McpServerSettings(Type: "http", Url: http.Url.ToString()) : stdio.Settings;
        await using var catalog = await new McpConnector(NullLogger<McpConnector>.Instance).ConnectAsync(stdio.Root, Settings(("server", server)));
        var tool = Assert.Single(McpTools.Create(catalog, exposure), t => t.Name != "McpDiscover");
        Assert.False(tool.ManagesOwnTimeout);
        Assert.False(tool.PreserveSuccessfulResult);
        string folder = Path.Combine(stdio.Root, "session");
        // Neither shell's cap should replace the shared timeout for an MCP call.
        var tools = new ToolSettings(TimeoutSeconds: timeout ? 1 : 10, Bash: new(30), PowerShell: new(45));
        var invoker = new ToolInvoker(folder, "test", tools,
            new DisplayReadBudget(), NullLogger<ToolInvoker>.Instance, new ModeGate(stdio.Root) { Mode = AgentMode.Edit });
        Microsoft.Extensions.AI.FunctionInvocationContext Context(string value, string id) => new()
        {
            Function = tool,
            Arguments = exposure == "discovery"
                ? new() { ["alias"] = "mcp__server__echo", ["arguments"] = new Dictionary<string, object?> { ["value"] = value } }
                : new() { ["value"] = value },
            CallContent = new Microsoft.Extensions.AI.FunctionCallContent(id, tool.Name)
        };
        using var cancellation = new CancellationTokenSource();
        var invocation = invoker.InvokeAsync(Context("slow", "slow"), cancellation.Token).AsTask();
        // Both servers withhold the reply until the client has returned from the canceled call.
        try
        {
            await (remote ? http.WaitForRequestAsync("tools/call") : stdio.WaitForRequestAsync("tools/call"));
            if (!timeout)
            {
                Assert.False(invocation.IsCompleted);
                cancellation.Cancel();
            }
            Assert.Equal(timeout ? "error: timed out after 1s" : "error: canceled",
                await invocation.WaitAsync(TimeSpan.FromSeconds(3)));
        }
        finally
        {
            if (remote) http.ReleaseReply(); else stdio.ReleaseReply();
        }
        Assert.Equal("echo:healthy", await invoker.InvokeAsync(Context("healthy", "healthy"), default));
        Assert.Single(catalog.Tools);
    }

    [Fact]
    public async Task HttpPostWithoutAReplyDoesNotLatchTheServerUnavailable()
    {
        await using var http = new HttpMcpFixture();
        await using var catalog = await new McpConnector(NullLogger<McpConnector>.Instance).ConnectAsync(
            Path.GetTempPath(), Settings(("http", new(Type: "http", Url: http.Url.ToString()))));
        var tool = Assert.Single(catalog.Tools);
        Task<string> Call(string value) => tool.Invoke(new Dictionary<string, object?> { ["value"] = value }, default);
        Assert.Equal("error: MCP call failed", await Call("no-reply"));
        Assert.Equal("remote:healthy", await Call("healthy"));
    }

    [Fact]
    public void AliasesAreUniqueValidBoundedAndIndependentOfOrderIncludingSeparatorAndTruncationCollisions()
    {
        McpToolKey[] names = [new("a.b", "x"), new("a_b", "x"), new("a__b", "c"), new("a", "b__c"),
            new("server", new string('x', 100) + "a"), new("server", new string('x', 100) + "b"), new("字", "💡"), new("ok", "plain")];
        var forward = McpToolNames.Create(names); var reverse = McpToolNames.Create(names.Reverse());
        Assert.Equal(names.Length, forward.Values.Distinct().Count());
        Assert.All(forward, pair => { Assert.Equal(pair.Value, reverse[pair.Key]); Assert.Matches("^[A-Za-z0-9_-]{1,64}$", pair.Value); });
        Assert.Equal("mcp__ok__plain", forward[new McpToolKey("ok", "plain")]);
    }

    internal static async Task WaitForAsync(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (!predicate()) await Task.Delay(20, timeout.Token);
    }
    private sealed class Sink : IDiagnosticsSink
    {
        private readonly List<string> _events = [];
        private readonly List<(string Kind, object Fields)> _records = [];
        public string Text { get { lock (_events) return string.Join("\n", _events); } }
        public (string Kind, object Fields)[] Records { get { lock (_events) return [.. _records]; } }
        public void Write(string kind, JsonObject fields) => Record(kind, fields, fields);
        public void Write(string kind, IDiagnosticFields fields) => Record(kind, fields.ToJsonObject(), fields);
        private void Record(string kind, JsonObject json, object fields)
        {
            lock (_events)
            {
                _events.Add(kind + JsonSerializer.Serialize(json, TestJson.Options));
                _records.Add((kind, fields));
            }
        }
    }
}
