using System.Text;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Mcp;
using CodeNinja.Tests.Mcp;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodeNinja.Tests.Cli;

public sealed partial class ReplMcpTests
{
    private static string[] McpNames(string request) => Tools(request).EnumerateArray()
        .Select(tool => tool.GetProperty("function").GetProperty("name").GetString()!)
        .Where(name => name.StartsWith("mcp", StringComparison.OrdinalIgnoreCase)).ToArray();

    private static string[] Matches(string result) => JsonElement.Parse(result).GetProperty("matches").EnumerateArray()
        .Select(entry => entry.GetProperty("alias").GetString()!).ToArray();

    private static (string, object) Invoke(string alias, string value) => ("McpCall", new { alias, arguments = new { value } });

    private static JsonElement[] StdioCalls(StdioMcpFixture server) => server.Messages
        .Where(m => m.TryGetProperty("method", out var method) && method.GetString() == "tools/call")
        .Select(m => m.GetProperty("params")).ToArray();

    [Fact]
    public async Task DiscoveryReplacesOneHundredSchemasWithTwoFrozenToolsAcrossSearchLookupAndProfileSwitch()
    {
        var names = Enumerable.Range(0, 100).Select(n => $"op{n:D2}").ToArray();
        using var server = new StdioMcpFixture(names.Reverse().ToArray());
        var servers = new Dictionary<string, McpServerSettings> { ["server"] = server.Settings with { Access = "read" } };
        var aliases = names.Select(name => $"mcp__server__{name}").ToArray();
        var direct = new Handler { Calls = [(aliases[0], new { value = "ok" })] };
        await using (var repl = await CreateAsync(Settings(servers), direct))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("test"));
        }
        Assert.Equal(aliases, McpNames(direct.Bodies[0]));
        Assert.Equal("op00:ok", Assert.Single(Results(direct.Bodies[1])));
        var explicitDirect = new Handler();
        await using (var repl = await CreateAsync(Settings(servers, "direct"), explicitDirect))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("test"));
        }
        var directSchemas = Tools(direct.Bodies[0]).GetRawText();
        Assert.Equal(directSchemas, Tools(Assert.Single(explicitDirect.Bodies)).GetRawText());

        var handler = new Handler
        {
            Rounds = [
                [("McpDiscover", new { query = "FIXTURE TOOL", limit = 3 })],
                [("McpDiscover", new { limit = 3, offset = 3 }), ("McpDiscover", new { query = "OP0", offset = 8, limit = 2 })],
                [("McpDiscover", new { alias = aliases[0] })],
                [Invoke(aliases[0], "ok")]
            ]
        };
        await using (var repl = await CreateAsync(Settings(servers, "discovery"), handler, "test\n/profile second\nagain\n/exit\n", background: true))
        {
            Assert.Equal(0, await repl.RunAsync());
        }
        Assert.Equal(6, handler.Bodies.Count);
        var discoverySchemas = Assert.Single(handler.Bodies.Select(b => Tools(b).GetRawText()).Distinct());
        Assert.True(Encoding.UTF8.GetByteCount(discoverySchemas) < Encoding.UTF8.GetByteCount(directSchemas));
        Assert.True(Encoding.UTF8.GetByteCount(handler.Bodies[0]) < Encoding.UTF8.GetByteCount(direct.Bodies[0]));
        Assert.Equal(["McpCall", "McpDiscover"], McpNames(handler.Bodies[0]));
        Assert.DoesNotContain("mcp__server__", handler.Bodies[0]);
        Assert.DoesNotContain("fixture tool", handler.Bodies[0]);
        var results = Results(handler.Bodies[4]);
        Assert.Equal(aliases[..3], Matches(results[0]));
        Assert.Equal(3, JsonElement.Parse(results[0]).GetProperty("nextOffset").GetInt32());
        Assert.Equal(aliases[3..6], Matches(results[1]));
        Assert.Equal(aliases[8..10], Matches(results[2]));
        Assert.DoesNotContain("nextOffset", results[2]);
        Assert.All(results[..3], result => Assert.DoesNotContain("inputSchema", result));
        var detail = JsonElement.Parse(results[3]);
        Assert.Equal("read", detail.GetProperty("access").GetString());
        var original = Assert.Single(Tools(direct.Bodies[0]).EnumerateArray(),
            t => t.GetProperty("function").GetProperty("name").GetString() == aliases[0]);
        Assert.Equal(original.GetProperty("function").GetProperty("parameters").GetRawText(), detail.GetProperty("inputSchema").GetRawText());
        Assert.Equal("op00:ok", results[4]);
        Assert.Equal(2, StdioCalls(server).Length); // One direct and one through McpCall, none for search or lookup.
        Assert.Equal(3, server.Messages.Count(m => m.TryGetProperty("method", out var method) && method.GetString() == "tools/list"));
    }

    [Fact]
    public async Task CollidingAndTruncatedAliasesRetrieveAndCallTheOriginalOperation()
    {
        var longName = new string('x', 100);
        string[] names = ["a.b", "a_b", longName + "one", longName + "two"];
        using var server = new StdioMcpFixture(names, schemaTitles: true);
        var keys = names.Select(name => new McpToolKey("server", name)).ToArray();
        var aliases = McpToolNames.Create(keys);
        var handler = new Handler
        {
            Rounds = [
                [("McpDiscover", new { query = "a.b" })],
                keys.Select(k => ("McpDiscover", (object)new { alias = aliases[k] })).ToArray(),
                keys.Select(k => Invoke(aliases[k], "ok")).ToArray()
            ]
        };
        await using var repl = await CreateAsync(Settings(new() { ["server"] = server.Settings }, "discovery"), handler, mode: AgentMode.Edit);
        Assert.Equal(0, await repl.RunOneShotAsync("lookup"));
        var results = Results(handler.Bodies[^1]);
        Assert.Equal([aliases[keys[0]]], Matches(results[0]));
        for (var index = 0; index < names.Length; index++)
        {
            var detail = JsonElement.Parse(results[index + 1]);
            Assert.Equal(aliases[keys[index]], detail.GetProperty("alias").GetString());
            Assert.Equal(names[index], detail.GetProperty("inputSchema").GetProperty("title").GetString());
            Assert.Equal(names[index] + ":ok", results[index + names.Length + 1]);
        }
        Assert.Equal(names, StdioCalls(server).Select(c => c.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task DeniedUnknownAndMalformedAliasesNeverInvokeAndSecretsNeverEnterDiscovery()
    {
        using var server = new StdioMcpFixture(["secret", "notAllowed", "visible"]);
        using var broken = new StdioMcpFixture(failList: true);
        await using var http = new HttpMcpFixture();
        var settings = Settings(new()
        {
            ["local"] = server.Settings with
            {
                Tools = new(Allow: ["visible", "secret"], Deny: ["secret"]), Env = new() { ["CN_MCP_TEST_VALUE"] = "ENV_PRIVATE" }
            },
            ["broken"] = broken.Settings,
            ["remote"] = new(Type: "http", Url: http.Url.ToString(), Headers: new() { ["X-Fixture"] = "HEADER_PRIVATE" }, Access: "read")
        }, "discovery") with { Tools = new(TimeoutSeconds: 2) };
        var handler = new Handler { Calls = [
            ("McpDiscover", new { }), ("McpDiscover", new { alias = "mcp__remote__remote" }),
            ("McpDiscover", new { alias = "mcp__local__secret" }), Invoke("mcp__local__secret", "hidden"),
            Invoke("mcp__local__notAllowed", "hidden"), Invoke("mcp__local__VISIBLE", "wrong case"),
            Invoke("McpDiscover", "wrapper"), Invoke("Read", "builtin"),
            ("McpCall", new { alias = "mcp__remote__remote", arguments = "bad" }),
            ("McpCall", new { alias = "mcp__remote__remote", arguments = new { value = "bad" }, extra = true }),
            ("McpDiscover", new { offset = -1 }), ("McpDiscover", new { limit = 21 }),
            ("McpDiscover", new { alias = "mcp__local__visible", query = "visible" }),
            Invoke("mcp__local__visible", "blocked"), Invoke("mcp__remote__remote", "allowed")
        ] };
        var errors = new StringWriter();
        await using var repl = await CreateAsync(settings, handler, errors: errors);
        Assert.Equal(0, await repl.RunOneShotAsync("test"));
        var results = Results(handler.Bodies[1]);
        Assert.Equal(["mcp__local__visible", "mcp__remote__remote"], Matches(results[0]));
        Assert.Contains("inputSchema", results[1]);
        Assert.All(results[2..8], text => Assert.Contains("Use McpDiscover", text));
        Assert.All(results[8..12], text => Assert.StartsWith("error: invalid arguments", text));
        Assert.StartsWith("error: use alias alone", results[12]);
        Assert.StartsWith("tool call blocked", results[13]);
        Assert.Equal("remote:allowed", results[14]);
        Assert.Empty(StdioCalls(server));
        Assert.Single(Calls(server, http));
        Assert.Contains("MCP server 'broken'", errors.ToString());
        foreach (var secret in new[] { "ENV_PRIVATE", "HEADER_PRIVATE", "SECRET_ERROR", "SECRET_STDERR", http.Url.ToString() })
        {
            Assert.DoesNotContain(secret, errors + string.Join("", handler.Bodies));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmptyCatalogOrExcludedPresetHasNoWrappersOrCallableGuessedNames(bool lean)
    {
        using var server = new StdioMcpFixture();
        var settings = Settings(new() { ["s"] = lean ? server.Settings : server.Settings with { Tools = new(Allow: []) } }, "discovery")
            with { Harness = new(Preset: lean ? "lean" : "standard") };
        var handler = new Handler { Calls = [("McpDiscover", new { }), Invoke("mcp__s__echo", "ok"), ("mcp__s__echo", new { value = "ok" })] };
        await using var repl = await CreateAsync(settings, handler, mode: AgentMode.Edit);
        Assert.Equal(0, await repl.RunOneShotAsync("guess"));
        Assert.Empty(McpNames(handler.Bodies[0]));
        Assert.DoesNotContain("mcp__", handler.Bodies[0], StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("McpDiscover", handler.Bodies[0]);
        Assert.DoesNotContain("McpCall", handler.Bodies[0]);
        Assert.Empty(StdioCalls(server));
        Assert.Equal(!lean, File.Exists(server.Pid));
    }

    [Theory]
    [InlineData("fresh", true)]
    [InlineData("fork", true)]
    [InlineData("fresh", false)]
    [InlineData("fork", false)]
    public async Task ChildCatalogIntersectsTheNamedAgentAllowlistByAlias(string context, bool allowOne)
    {
        using var server = new StdioMcpFixture(["visible", "hidden"]);
        var settings = Settings(new() { ["s"] = server.Settings with { Access = "read" } }, "discovery");
        var types = Directory.CreateDirectory(Path.Combine(Project, ".agents", "agents"));
        var allowed = allowOne ? "mcp__s__visible" : "Read";
        File.WriteAllText(Path.Combine(types.FullName, "limited.md"),
            $"---\nname: limited\ndescription: test agent\ntools: [{allowed}]\n---\nTest agent.");
        var handler = new Handler { Rounds = [
            [("Agent", new { description = "delegate", prompt = "test", subagent_type = "limited", context })],
            [("McpDiscover", new { }), ("McpDiscover", new { alias = "mcp__s__hidden" }),
                Invoke("mcp__s__hidden", "bad"), Invoke("mcp__s__visible", "ok")]
        ] };
        var errors = new StringWriter();
        await using (var repl = await CreateAsync(settings, handler, errors: errors))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("agent"));
        }
        Assert.DoesNotContain("unknown tool", errors.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["McpCall", "McpDiscover"], McpNames(handler.Bodies[0]));
        var root = SessionFiles.Single(Sessions);
        var child = Path.Combine(Sessions, SessionFiles.IdOf(root) + ".1.jsonl");
        static string? SchemaHash(string path) => SessionFiles.Lines(path)[0].GetProperty("prefix").GetProperty("tools").GetString();
        Assert.Equal(allowOne, SchemaHash(root) == SchemaHash(child));
        Assert.DoesNotContain("unknown tool", File.ReadAllText(Path.ChangeExtension(root, "log.jsonl")), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(allowOne, handler.Bodies[1].Contains("McpDiscover", StringComparison.Ordinal));
        Assert.Equal(allowOne, handler.Bodies[1].Contains("McpCall", StringComparison.Ordinal));
        Assert.DoesNotContain("mcp__", handler.Bodies[1]);
        if (allowOne)
        {
            Assert.Equal(["McpCall", "McpDiscover"], McpNames(handler.Bodies[1]));
            var results = Results(handler.Bodies[2]);
            Assert.Equal(["mcp__s__visible"], Matches(results[0]));
            Assert.Contains("Use McpDiscover", results[1]);
            Assert.Contains("Use McpDiscover", results[2]);
            Assert.Equal("visible:ok", results[3]);
            Assert.Equal("visible", Assert.Single(StdioCalls(server)).GetProperty("name").GetString());
        }
        else
        {
            Assert.Empty(McpNames(handler.Bodies[1]));
            Assert.Empty(StdioCalls(server));
        }
    }

    [Theory]
    [InlineData("direct", "mcp__s__visible")]
    [InlineData("discovery", "McpDiscover, McpCall")]
    public async Task NamedChildGetsNoExcludedSchemasAndWrapperNamesDoNotGrantOperations(string exposure, string allow)
    {
        using var server = new StdioMcpFixture(["visible", "hidden"]);
        var settings = Settings(new() { ["s"] = server.Settings with { Access = "read" } }, exposure);
        var types = Directory.CreateDirectory(Path.Combine(Project, ".agents", "agents"));
        File.WriteAllText(Path.Combine(types.FullName, "limited.md"),
            $"---\nname: limited\ndescription: test agent\ntools: [{allow}]\n---\nTest agent.");
        var handler = new Handler { Rounds = [
            [("Agent", new { description = "delegate", prompt = "test", subagent_type = "limited" })],
            [("mcp__s__visible", new { value = "ok" })],
            [("mcp__s__hidden", new { value = "bad" })],
            [("McpDiscover", new { }), Invoke("mcp__s__hidden", "bad")]
        ] };
        await using var repl = await CreateAsync(settings, handler);
        Assert.Equal(0, await repl.RunOneShotAsync("agent"));
        if (exposure == "direct")
        {
            Assert.Equal(["mcp__s__visible"], McpNames(handler.Bodies[1]));
            Assert.Equal("visible", Assert.Single(StdioCalls(server)).GetProperty("name").GetString());
        }
        else
        {
            Assert.Empty(McpNames(handler.Bodies[1]));
            Assert.Empty(StdioCalls(server));
        }
    }

    [Fact]
    public async Task RewrittenInputRepeatsTheModeCheckAndReportsOnlyTheResolvedOperation()
    {
        using var server = new StdioMcpFixture();
        var settings = Settings(new() { ["s"] = server.Settings }, "discovery");
        await using var connections = await new McpConnector(NullLogger<McpConnector>.Instance).ConnectAsync(server.Root, settings.Mcp);
        var wrapper = Assert.Single(McpTools.Create(connections, settings.Mcp!.Exposure), t => t.Name == "McpCall");
        var gate = new ModeGate(server.Root) { Mode = AgentMode.Edit };
        var executor = new Executor((_, _) =>
        {
            // Make the second gate check observable: the rewrite is schema-valid but can no longer run.
            gate.Mode = AgentMode.Ask;
            return new(0, """{"hookSpecificOutput":{"hookEventName":"PreToolUse","updatedInput":{"value":"changed"}}}""", "", false, TimeSpan.Zero);
        });
        var hooks = new HookRunner(new HookSettings(PreToolUse: [new("*", [new(Command: "pre")])],
            PostToolUse: [new("*", [new(Command: "post")])]), executor, NullLogger<HookRunner>.Instance);
        var recorder = new RecordingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Debug).AddProvider(recorder));
        var invoker = new ToolInvoker(Sessions, "session", new ToolSettings(), new DisplayReadBudget(), factory.CreateLogger<ToolInvoker>(), gate, hooks);
        var completed = new List<ToolCallCompleted>();
        invoker.CallCompleted += completed.Add;
        const string alias = "mcp__s__echo";
        var args = new AIFunctionArguments { ["alias"] = alias, ["arguments"] = JsonElement.Parse("""{"value":"original"}""") };
        var context = new FunctionInvocationContext { Function = wrapper, Arguments = args, CallContent = new("original-id", wrapper.Name, args) };
        Assert.StartsWith("tool call blocked", Assert.IsType<string>(await invoker.InvokeAsync(context, default)));
        Assert.Empty(StdioCalls(server));
        Assert.Equal(alias, Assert.Single(executor.Invocations).Payload.GetProperty("tool_name").GetString());
        var report = Assert.Single(completed);
        Assert.Equal(alias, report.Function.Name);
        Assert.Equal("changed", report.Arguments["value"]);
        Assert.Equal(ToolCallOutcome.BlockedByGate, report.Outcome);
        var finished = Assert.Single(recorder.Entries, entry => entry.EventId.Name == "tool-call-finished");
        Assert.Equal(alias, finished.Pairs.Single(p => p.Key == "tool").Value);
        Assert.Equal("blockedByGate", finished.Pairs.Single(p => p.Key == "outcome").Value);
        Assert.DoesNotContain("changed", finished.Message);
    }

    [Fact]
    public async Task MixedBatchSequencesResolvedWritesButNotReadsAndReportsCanceledOperationsByAlias()
    {
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var schema = JsonElement.Parse("""{"type":"object"}""");
        var catalog = new McpCatalog([
            new("s", "first", "mcp__s__first", "", schema, ToolAccess.Write, (_, _) => release.Task),
            new("s", "read", "mcp__s__read", "", schema, ToolAccess.Read, (_, _) => Task.FromResult("read")),
            new("s", "last", "mcp__s__last", "", schema, ToolAccess.Exec, (_, _) => Task.FromResult("last"))
        ]);
        var wrapper = Assert.Single(catalog.Wrappers(), t => t.Name == "McpCall");
        var invoker = new ToolInvoker(Sessions, "session", new ToolSettings(TimeoutSeconds: 3), new DisplayReadBudget(), NullLogger<ToolInvoker>.Instance);
        var completed = new System.Collections.Concurrent.ConcurrentBag<ToolCallCompleted>();
        invoker.CallCompleted += completed.Add;
        var calls = new[] { "first", "read", "last", "last" }.Select((name, i) => new FunctionCallContent($"call-{i}", wrapper.Name,
            new Dictionary<string, object?> { ["alias"] = "mcp__s__" + name, ["arguments"] = JsonElement.Parse("{}") })).ToArray();
        var messages = new List<ChatMessage> { new(ChatRole.Assistant, [.. calls]) };
        Task<object?> Run(int i, CancellationToken token = default) => invoker.InvokeAsync(new FunctionInvocationContext
        {
            Function = wrapper, Arguments = new(calls[i].Arguments), CallContent = calls[i], FunctionCallIndex = i,
            Messages = messages, Options = new ChatOptions { Tools = [wrapper] }
        }, token).AsTask();
        using var cancel = new CancellationTokenSource();
        var first = Run(0);
        Assert.Equal("read", await Run(1));
        var canceled = Run(2, cancel.Token);
        var last = Run(3);
        Assert.False(canceled.IsCompleted);
        cancel.Cancel();
        Assert.Equal("error: canceled", await canceled);
        Assert.False(last.IsCompleted);
        release.SetResult("first");
        Assert.Equal("first", await first);
        Assert.Equal("last", await last);
        Assert.Equal(4, completed.Count);
        var report = Assert.Single(completed, c => c.Context.CallContent.CallId == "call-2");
        Assert.False(report.Started);
        Assert.Equal("mcp__s__last", report.Function.Name);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("discovery")]
    public async Task ProtocolFailureTruncationAndSpillUseTheProviderCallId(string? exposure)
    {
        using var server = new StdioMcpFixture();
        var settings = Settings(new() { ["s"] = server.Settings }, exposure) with { Tools = new(MaxResultChars: 80) };
        const string alias = "mcp__s__echo";
        (string, object) Call(string value) => exposure == "discovery" ? Invoke(alias, value) : (alias, new { value });
        var longValue = new string('x', 300);
        var handler = new Handler { Calls = [Call("protocol-error"), Call(longValue), Call("ok")] };
        await using var repl = await CreateAsync(settings, handler, mode: AgentMode.Edit);
        Assert.Equal(0, await repl.RunOneShotAsync("test"));
        var results = Results(handler.Bodies[1]);
        Assert.Equal("error: remote protocol error (-32602)", results[0]);
        Assert.DoesNotContain("SECRET_REMOTE_ERROR", handler.Bodies[1]);
        Assert.Contains("[output truncated", results[1]);
        var path = Assert.Single(Directory.EnumerateFiles(Sessions, "mcp-call-1-1.txt", SearchOption.AllDirectories));
        Assert.Contains(path, results[1]);
        Assert.Equal("echo:" + longValue, File.ReadAllText(path));
        Assert.Equal("echo:ok", results[2]);
        Assert.Equal(3, StdioCalls(server).Length);
    }
}
