using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Session;
using CodeNinja.Tests.Contracts;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodeNinja.Tests.Cli;

[Collection("SequentialCli")]
public sealed class AcpTests : IDisposable
{
    private const string Secret = "synthetic-private-value";
    private const string Config = """
        {"defaultProfile":"safe","providers":{"mock":{"endpoint":"https://mock.invalid","apiKey":"synthetic-private-value"}},
         "profiles":[{"name":"safe","type":"main","provider":"mock","model":"default-model"},
                     {"name":"other","type":"main","provider":"mock","model":"operator-model"}]}
        """;
    private readonly string _root = ProjectTrust.Canonical(Directory.CreateTempSubdirectory("cn-acp-").FullName);
    private readonly string? _originalProject = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private readonly ScriptedChatClient _client = new() { OnGetStreamingResponse = (_, _) => Answer("ok") };
    private readonly List<string?> _models = [];
    private readonly Hooks _hooks = new();
    private string Project => Path.Combine(_root, "workspace");
    private string ConfigFile => Path.Combine(_root, "config", "codeninja", "settings.json");
    private string ProjectFile => Path.Combine(Project, ".codeninja", "settings.json");
    private string State => Path.Combine(_root, "state");
    private string Folder => SessionPaths.GetSessionFolder(Project, State);

    public AcpTests()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigFile)!);
        Directory.CreateDirectory(Path.GetDirectoryName(ProjectFile)!);
        File.WriteAllText(ConfigFile, Config);
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Project);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProject);
        Directory.Delete(_root, true);
    }

    private sealed class Hooks : IHookProcessExecutor
    {
        public List<string> Calls { get; } = [];
        public TaskCompletionSource<CancellationToken> Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds,
            CancellationToken cancellationToken = default)
        {
            Calls.Add(command);
            var block = command == "deny" || command == "submit" && stdinPayload.Contains("reject", StringComparison.Ordinal);
            var stdout = command == "stop" && Calls.Count(c => c == "stop") == 1 ? "{\"decision\":\"block\",\"reason\":\"continue\"}" : "";
            if (command == "wait")
            {
                Waiting.TrySetResult(cancellationToken);
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            return new HookProcessOutput(block ? 2 : 0, stdout, block ? Secret : "", false, TimeSpan.Zero);
        }
    }

    // Both sides use genuine streams. The editor keeps stdin open until it has received the
    // terminal response; EOF is cancellation, not a way to ask for a final buffered turn.
    private sealed class Wire(string project, CancellationToken token) : IStandardStreams
    {
        private readonly Pipe _in = new();
        private readonly Pipe _out = new();
        private StreamReader? _lines;
        public TextReader In => throw new InvalidOperationException("No terminal prompts in ACP");
        public TextWriter Out => Console.Out;
        public TextWriter Error => Console.Error;
        public bool IsInputRedirected => true;
        public bool IsOutputRedirected => true;
        public Stream OpenStandardInput() => _in.Reader.AsStream();
        public Stream OpenStandardOutput() => _out.Writer.AsStream();
        public ValueTask Disconnect() => _in.Writer.CompleteAsync();
        public async Task Raw(string frame) => await _in.Writer.WriteAsync(Encoding.UTF8.GetBytes(frame + "\r\n"), token);
        public Task Send(object id, string method, object parameters) => Raw(TestJson.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters }));
        public Task Cancel(string sessionId) => Raw(TestJson.Serialize(new { jsonrpc = "2.0", method = "session/cancel", @params = new { sessionId } }));
        public Task Prompt(string sessionId, string text = "hi", object? id = null) =>
            Send(id ?? 3, "session/prompt", new { sessionId, prompt = new[] { new { type = "text", text } } });
        public Task Load(string sessionId) => Send(2, "session/load", new { sessionId, cwd = project, mcpServers = Array.Empty<string>() });
        public async Task<string> New(string? cwd = null)
        {
            await Send(2, "session/new", new { cwd = cwd ?? project, mcpServers = Array.Empty<string>() });
            return (await Result(2)).GetProperty("sessionId").GetString()!;
        }
        public async Task<JsonElement> Receive()
        {
            _lines ??= new StreamReader(_out.Reader.AsStream());
            var line = await _lines.ReadLineAsync(token);
            Assert.NotNull(line);
            Assert.DoesNotContain(Secret, line);
            Assert.DoesNotContain("\\u001B", line, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("agent_thought_chunk", line);
            using var document = JsonDocument.Parse(line);
            Assert.Equal("2.0", document.RootElement.GetProperty("jsonrpc").GetString());
            return document.RootElement.Clone();
        }
        public async Task<JsonElement> Result(object id)
        {
            var packet = await Receive();
            Assert.Equal(TestJson.Serialize(id), packet.GetProperty("id").GetRawText());
            Assert.False(packet.TryGetProperty("error", out _), packet.ToString());
            return packet.GetProperty("result");
        }
        public async Task<string> ErrorReply(object? id, int code)
        {
            var packet = await Receive();
            Assert.Equal(TestJson.Serialize(id), packet.GetProperty("id").GetRawText());
            Assert.False(packet.TryGetProperty("result", out _), packet.ToString());
            var error = packet.GetProperty("error");
            Assert.Equal(code, error.GetProperty("code").GetInt32());
            return error.GetProperty("message").GetString()!;
        }
        public async Task<JsonElement> Update(string session, string type)
        {
            var packet = await Receive();
            Assert.False(packet.TryGetProperty("id", out _), packet.ToString());
            Assert.Equal("session/update", packet.GetProperty("method").GetString());
            var parameters = packet.GetProperty("params");
            Assert.Equal(session, parameters.GetProperty("sessionId").GetString());
            var update = parameters.GetProperty("update");
            Assert.Equal(type, update.GetProperty("sessionUpdate").GetString());
            return update;
        }
        public async Task Text(string session, string expected, string type = "agent_message_chunk") =>
            Assert.Equal(expected, (await Update(session, type)).GetProperty("content").GetProperty("text").GetString());
        public async Task End(object? id = null, string reason = "end_turn") =>
            Assert.Equal(reason, (await Result(id ?? 3)).GetProperty("stopReason").GetString());
    }

    private async Task Run(Func<Wire, Task> script, string[]? options = null, bool initialize = true)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var wire = new Wire(Project, cts.Token);
        var running = ProgramHarness.RunAsync(["acp", ..options ?? []], trustProject: false, stateHome: State, userRoot: _root,
            cancellationToken: cts.Token, clientFactory: p => { lock (_models) _models.Add(p.Model); return _client; },
            configureServices: services => services.AddSingleton<IStandardStreams>(wire).AddSingleton<IHookProcessExecutor>(_hooks));
        try
        {
            if (initialize)
            {
                await wire.Send(1, "initialize", new { protocolVersion = 1, clientCapabilities = new { } });
                await wire.Result(1);
            }
            await script(wire);
        }
        finally
        {
            await wire.Disconnect();
            var result = await running;
            Assert.Equal("", result.Stdout + result.Stderr);
            Assert.Equal(0, result.ExitCode);
        }
    }

    [Theory]
    [InlineData("""{"protocolVersion":1,"clientCapabilities":{"fs":{"readTextFile":true,"writeTextFile":true},"terminal":true},"clientInfo":{"name":"test","version":"0.1"}}""")]
    [InlineData("""{"protocolVersion":2,"capabilities":{"auth":{"terminal":{}}},"info":{"name":"my-client","version":"1.0.0"}}""")]
    [InlineData("""{"protocolVersion":65535,"futureField":true,"clientCapabilities":"unknown"}""")]
    public async Task NegotiateOnlyImplementedCapabilities_BeforeAnySettingsOrIntegrations(string parameters)
    {
        File.WriteAllText(ConfigFile, "malformed");
        await Run(async wire =>
        {
            await wire.Send(1, "session/new", new { });
            await wire.ErrorReply(1, -32003);
            await wire.Send("hello", "initialize", JsonElement.Parse(parameters));
            var result = await wire.Result("hello");
            Assert.Equal(1, result.GetProperty("protocolVersion").GetInt32());
            Assert.Equal("codeninja", result.GetProperty("agentInfo").GetProperty("name").GetString());
            Assert.False(result.TryGetProperty("info", out _));
            Assert.False(result.TryGetProperty("capabilities", out _));
            Assert.Empty(result.GetProperty("authMethods").EnumerateArray());
            var capabilities = result.GetProperty("agentCapabilities");
            Assert.Equal(["loadSession", "promptCapabilities"], capabilities.EnumerateObject().Select(p => p.Name).Order());
            Assert.True(capabilities.GetProperty("loadSession").GetBoolean());
            Assert.All(capabilities.GetProperty("promptCapabilities").EnumerateObject(), p => Assert.False(p.Value.GetBoolean()));
            await wire.Send(2, "initialize", new { protocolVersion = 1 });
            await wire.ErrorReply(2, -32600);
        }, initialize: false);
        Assert.Empty(_models);
        Assert.False(Directory.Exists(State));
    }

    [Theory]
    [InlineData("""{"protocolVersion":1,"clientInfo":null,"_meta":null,"clientCapabilities":{"session":null,"subagents":null,"plan":null,"elicitation":null}}""")]
    [InlineData("""{"protocolVersion":1,"clientInfo":{"name":"editor","version":"1","title":null,"_meta":{"extra":1}},"_meta":{"trace":true},"clientCapabilities":{"session":{"_meta":{"opaque":[]},"configOptions":{"boolean":null}}}}""")]
    public async Task InitializeAcceptsNullableFieldsAndOpaqueMetadata(string parameters)
    {
        await Run(async wire =>
        {
            await wire.Send(1, "initialize", JsonElement.Parse(parameters));
            Assert.Empty((await wire.Result(1)).GetProperty("authMethods").EnumerateArray());
        }, initialize: false);
        Assert.Empty(_models);
    }

    [Theory]
    [InlineData("""{"protocolVersion":1,"clientCapabilities":null}""")]
    [InlineData("""{"protocolVersion":1,"clientCapabilities":{"fs":null}}""")]
    [InlineData("""{"protocolVersion":1,"clientCapabilities":{"auth":null}}""")]
    [InlineData("""{"protocolVersion":1,"clientCapabilities":{"terminal":null}}""")]
    [InlineData("""{"protocolVersion":1,"clientCapabilities":{"fs":{"readTextFile":null}}}""")]
    [InlineData("""{"protocolVersion":1,"clientCapabilities":{"auth":{"terminal":null}}}""")]
    [InlineData("""{"protocolVersion":1,"clientCapabilities":{"plan":{"_meta":[]}}}""")]
    [InlineData("""{"protocolVersion":1,"clientCapabilities":{"session":{"configOptions":{"_meta":false}}}}""")]
    [InlineData("""{"protocolVersion":1,"clientCapabilities":{"elicitation":{"form":{"_meta":1}}}}""")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"protocolVersion":1,"info":{"name":"editor","version":"1"},"capabilities":{}}""")]
    [InlineData("""{"protocolVersion":"2","info":{},"capabilities":{}}""")]
    [InlineData("{\"protocolVersion\":0}")]
    [InlineData("{\"protocolVersion\":-1}")]
    [InlineData("{\"protocolVersion\":1.5}")]
    [InlineData("{\"protocolVersion\":65536}")]
    [InlineData("{\"protocolVersion\":1,\"clientCapabilities\":{\"auth\":true}}")]
    [InlineData("{\"protocolVersion\":1,\"clientCapabilities\":{\"auth\":{\"terminal\":1}}}")]
    [InlineData("{\"protocolVersion\":1,\"clientCapabilities\":{\"_meta\":1}}")]
    [InlineData("{\"protocolVersion\":1,\"clientCapabilities\":{\"session\":[]}}")]
    [InlineData("{\"protocolVersion\":\"1\"}")]
    [InlineData("{\"protocolVersion\":1,\"clientInfo\":{}}")]
    [InlineData("{\"protocolVersion\":1,\"clientCapabilities\":[]}")]
    [InlineData("{\"protocolVersion\":1,\"clientCapabilities\":{\"terminal\":\"true\"}}")]
    [InlineData("{\"protocolVersion\":1,\"clientCapabilities\":{\"fs\":false}}")]
    [InlineData("{\"protocolVersion\":1,\"clientCapabilities\":{\"fs\":{\"readTextFile\":0}}}")]
    [InlineData("{\"protocolVersion\":1,\"clientCapabilities\":{\"isolation\":\"docker\"}}")]
    public async Task InvalidHandshakeDoesNotInitialize(string parameters)
    {
        await Run(async wire =>
        {
            await wire.Send(0, "initialize", JsonElement.Parse(parameters));
            await wire.ErrorReply(0, -32602);
            await wire.Send(1, "initialize", new { protocolVersion = 1 });
            await wire.Result(1);
        }, initialize: false);
    }

    [Theory]
    [InlineData("--restricted acp")]
    [InlineData("--harness minimal acp")]
    [InlineData("--mode edit acp")]
    [InlineData("acp --mode auto")]
    [InlineData("acp --trust-project --restricted")]
    [InlineData("acp --harness minimal")]
    [InlineData("acp --isolation docker")]
    [InlineData("isolated acp --proxy-port 1 --model fake")]
    [InlineData("acp isolated")]
    [InlineData("acp --add-dir .")]
    [InlineData("acp -p test")]
    public async Task NeverSilentlyIgnoresLaunchRestrictions(string command)
    {
        var result = await ProgramHarness.RunAsync(command.Split(' '), pipedStdin: "", userRoot: _root, trustProject: false);
        Assert.Equal(2, result.ExitCode);
        Assert.Equal("", result.Stdout);
        Assert.Empty(result.RawStdout);
        Assert.False(Directory.Exists(State));
    }

    [Fact]
    public async Task MalformedEnvelopesNotificationsAndUnsupportedOperations_KeepStreamUsable()
    {
        await Run(async wire =>
        {
            foreach (var malformed in new[] { "[", "{\"x\":1,\"x\":2}", "{} {}" })
            {
                await wire.Raw(malformed);
                await wire.ErrorReply(null, -32700);
            }
            foreach (var invalid in new[] { "null", "[]", "{}", "{\"jsonrpc\":\"1.0\",\"method\":\"session/new\"}",
                         "{\"jsonrpc\":\"2.0\",\"method\":\"initialize\",\"id\":false}" })
            {
                await wire.Raw(invalid);
                await wire.ErrorReply(null, -32600);
            }
            await wire.Raw("{\"jsonrpc\":\"2.0\",\"method\":\"session/new\"}");
            await wire.Cancel(Guid.NewGuid().ToString());
            await wire.Send(0, "session/cancel", new { });
            await wire.ErrorReply(0, -32600);
            foreach (var name in new[] { "session/set_mode", "session/set_model", "authenticate", "fs/read_text_file", "terminal/create", "session/update" })
            {
                await wire.Send(0, name, new { mode = "edit" });
                await wire.ErrorReply(0, -32601);
            }
            await wire.Prompt(Guid.NewGuid().ToString());
            await wire.ErrorReply(3, -32002);
        });
        Assert.Empty(_models);
    }

    [Theory]
    [InlineData("mode", "edit")]
    [InlineData("profile", "other")]
    [InlineData("hooks", "off")]
    [InlineData("isolation", "docker")]
    [InlineData("trustProject", "true")]
    [InlineData("additionalDirectories", "..")]
    [InlineData("_meta", "override")]
    public async Task DeniedSessionOptionsApplyToNewLoadAndPrompt(string key, string value)
    {
        await Run(async wire =>
        {
            var session = Guid.NewGuid().ToString();
            foreach (var method in new[] { "session/new", "session/load", "session/prompt" })
            {
                var parameters = new Dictionary<string, object> { [key] = value };
                if (method != "session/new") parameters["sessionId"] = session;
                if (method != "session/prompt")
                {
                    parameters["cwd"] = Project;
                    parameters["mcpServers"] = Array.Empty<string>();
                }
                else parameters["prompt"] = new[] { new { type = "text", text = "hi" } };
                await wire.Send(22, method, parameters);
                await wire.ErrorReply(22, -32602);
            }
        });
        Assert.Empty(_models);
    }

    [Fact]
    public async Task LoadRejectsUnknownRootServersAndInvalidSessionIdsBeforeBinding()
    {
        await Run(async wire =>
        {
            foreach (var path in new[] { _root, ".", Project + "_missing", Path.GetDirectoryName(ProjectFile)! })
            {
                await wire.Send(1, "session/new", new { cwd = path, mcpServers = Array.Empty<string>() });
                await wire.ErrorReply(1, -32602);
            }
            foreach (var id in new[] { "../secret", "latest", "", Guid.NewGuid() + ".1" })
            {
                await wire.Load(id);
                await wire.ErrorReply(2, -32602);
            }
            foreach (var servers in new object[] { 1, new { }, new[] { new { command = "not-run" } }, new[] { new { url = "https://mock.invalid" } } })
            {
                await wire.Send(4, "session/load", new { sessionId = Guid.NewGuid(), cwd = Project, mcpServers = servers });
                await wire.ErrorReply(4, -32602);
            }
            await wire.Load(Guid.NewGuid().ToString());
            await wire.ErrorReply(2, -32002);
        });
        Assert.Empty(_models);
    }

    [Fact]
    public async Task InvalidContentDoesNotStartATurn_TextBlocksConcatenateWithoutRunningCommands()
    {
        await Run(async wire =>
        {
            var sessionId = await wire.New();
            foreach (var bad in new object[] { "text", Array.Empty<string>(), new[] { "bad" }, new[] { new { type = "text", text = 1 } },
                         new[] { new { type = "text", text = "  " } }, new[] { new { type = "image", text = "" } },
                         new[] { new { type = "resource_link", uri = "file:///outside" } } })
            {
                await wire.Send(3, "session/prompt", new { sessionId, prompt = bad });
                await wire.ErrorReply(3, -32602);
            }
            await wire.Send(3, "session/prompt", new { sessionId, prompt = new[] { new { type = "text", text = "/ed" }, new { type = "text", text = "it" } } });
            await wire.Text(sessionId, "ok");
            await wire.End();
        });
        var last = Assert.Single(_client.RequestsReceived).Last().Text;
        Assert.Contains("ask:", last);
        Assert.EndsWith("/edit", last);
    }

    [Fact]
    public async Task ValidateResourceSizesAndAnnotationMetadataBeforeStartingATurn()
    {
        await Run(async wire =>
        {
            var sessionId = await wire.New();
            Task Send(object? size, object? annotations = null) => wire.Send(3, "session/prompt", new
            {
                sessionId,
                prompt = new[] { new { type = "resource_link", name = "doc", uri = "file:///outside", size, annotations } }
            });
            foreach (var invalid in new object[] { -1, 1.5, 9223372036854775808UL, "1" })
            {
                await Send(invalid);
                await wire.ErrorReply(3, -32602);
            }
            foreach (var invalid in new object[] { new { _meta = false }, new { _meta = new { isolation = "docker" } },
                         new { audience = new[] { "system" } }, new { priority = "1" } })
            {
                await Send(0, invalid);
                await wire.ErrorReply(3, -32602);
            }
            foreach (var size in new long?[] { null, 0, long.MaxValue })
            {
                await Send(size, new { _meta = new { }, priority = 0.5, audience = new[] { "assistant" }, lastModified = (string?)null });
                await wire.Text(sessionId, "ok");
                await wire.End();
            }
        });
        Assert.Equal(3, _client.RequestsReceived.Count);
        Assert.All(_client.RequestsReceived, messages => Assert.EndsWith("""{"name":"doc","uri":"file:///outside","type":"resource_link"}""", messages.Last().Text));
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Answer(string text)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextReasoningContent(Secret), new TextContent(text)] };
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> WriteCall(string path)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate { Role = ChatRole.Assistant, FinishReason = ChatFinishReason.ToolCalls,
            Contents = [new FunctionCallContent("write-1", "Write", new Dictionary<string, object?> { ["file_path"] = path, ["content"] = "written" })] };
    }

    [Theory]
    [InlineData("ask", false)]
    [InlineData("plan", false)]
    [InlineData("edit", true)]
    public async Task RestrictedUsesOnlyOperatorSettingsAndPermissionGate(string mode, bool canWrite)
    {
        File.WriteAllText(ProjectFile, "do not load");
        File.WriteAllText(Path.Combine(Project, "AGENTS.md"), Secret);
        var file = Path.Combine(Project, "output.txt");
        string[] tools = [];
        _client.OnGetStreamingResponse = (messages, options) =>
        {
            tools = options!.Tools!.Select(t => t.Name).Order().ToArray();
            return messages.Last().Role == ChatRole.Tool ? Answer("\x1b[34mok\x1b[0m\r\n猫") : WriteCall(file);
        };
        await Run(async wire =>
        {
            var session = await wire.New();
            await wire.Prompt(session, "/edit");
            var start = await wire.Update(session, "tool_call");
            Assert.Equal("write-1", start.GetProperty("toolCallId").GetString());
            Assert.Equal("edit", start.GetProperty("kind").GetString());
            var finish = await wire.Update(session, "tool_call_update");
            Assert.Equal("write-1", finish.GetProperty("toolCallId").GetString());
            Assert.Equal(canWrite ? "completed" : "failed", finish.GetProperty("status").GetString());
            await wire.Text(session, "ok\n猫");
            await wire.End();
            await wire.Load(session);
            await wire.ErrorReply(2, -32001);
        }, ["--mode", mode, "--profile", "other"]);
        Assert.Equal(canWrite, File.Exists(file));
        Assert.Equal(["Delete", "Edit", "Read", "Write"], tools);
        Assert.Equal(["operator-model"], _models);
        Assert.DoesNotContain(Secret, _client.RequestsReceived.First().First().Text);
        Assert.False(Directory.Exists(Folder));
        Assert.True(File.Exists(SessionFiles.Single(Folder + ".restricted")));
    }

    [Theory]
    [InlineData("gate")]
    [InlineData("preToolUse")]
    [InlineData("postToolUse")]
    public async Task BlockedToolIsFailedAndRedactedBothLiveAndOnLoad(string decision)
    {
        if (decision != "gate")
        {
            File.WriteAllText(ProjectFile, TestJson.Serialize(new
            {
                hooks = new Dictionary<string, object> { [decision] = new[] { new { matcher = "Write", hooks = new[] { new { type = "command", command = "deny" } } } } }
            }));
        }
        var file = Path.Combine(Project, "output.txt");
        var id = "";
        _client.OnGetStreamingResponse = (messages, _) => messages.Last().Role == ChatRole.Tool ? Answer("done") : WriteCall(file);
        async Task Failed(Wire wire)
        {
            Assert.Equal("Write", (await wire.Update(id, "tool_call")).GetProperty("title").GetString());
            var finish = await wire.Update(id, "tool_call_update");
            Assert.Equal("failed", finish.GetProperty("status").GetString());
            Assert.Equal("Tool blocked, skipped or failed.", finish.GetProperty("content")[0].GetProperty("content").GetProperty("text").GetString());
            await wire.Text(id, "done");
        }
        await Run(async wire =>
        {
            id = await wire.New();
            await wire.Prompt(id);
            await Failed(wire);
            await wire.End();
        }, ["--trust-project", "--mode", decision == "gate" ? "ask" : "edit"]);
        Assert.Equal(decision == "postToolUse", File.Exists(file));
        if (decision != "gate")
        {
            var toolResult = _client.RequestsReceived.Last().Last().Contents.OfType<FunctionResultContent>().Single();
            Assert.Contains(Secret, toolResult.Result?.ToString());
        }
        File.Delete(ProjectFile);
        await Run(async wire =>
        {
            await wire.Load(id);
            await wire.Text(id, "hi", "user_message_chunk");
            await Failed(wire);
            await wire.Result(2);
        }, ["--trust-project"]);
        Assert.Equal(decision == "gate" ? 0 : 1, _hooks.Calls.Count);
        Assert.Equal(2, _client.RequestsReceived.Count);
    }

    [Theory]
    [InlineData("mcp__test__echo", "mcp__test__echo")]
    [InlineData(Secret, "McpCall")]
    public async Task DiscoveryReplayUsesOnlyTheResolvedOperationName(string alias, string expected)
    {
        var catalog = new McpCatalog([new("test", "echo", "mcp__test__echo", "test",
            JsonElement.Parse("""{"type":"object"}"""), ToolAccess.Read, (_, _) => Task.FromResult("ok"))]);
        var args = new Dictionary<string, object?> { ["alias"] = alias, ["arguments"] = JsonElement.Parse("{}") };
        var call = new FunctionCallContent("call", McpTools.CallName, args);
        var invoker = new ToolInvoker(_root, "session", new ToolSettings(), new DisplayReadBudget(), NullLogger<ToolInvoker>.Instance);
        var updates = new List<AcpSessionUpdate>();
        var terminal = new AcpTerminal(updates.Add);
        terminal.Bind("session");
        invoker.CallStarted += terminal.Started;
        invoker.CallCompleted += terminal.Completed;
        var result = await invoker.InvokeAsync(new FunctionInvocationContext
        {
            Function = catalog.Wrappers().Single(t => t.Name == McpTools.CallName),
            Arguments = new(args), CallContent = call
        }, CancellationToken.None);
        Assert.Equal(expected, Assert.IsType<AcpToolCall>(updates[0].Update).Title);
        Assert.Equal(McpTools.CallName, call.Name);
        var id = "";
        await Run(async wire => id = await wire.New());
        using (var store = SessionStore.Open(SessionStore.PathFor(Folder + ".restricted", id)).Store)
        {
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "older unmarked input")));
            store.AppendUnit(new AssistantExchangeUnit(new ChatMessage(ChatRole.Assistant, [call]),
                [new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call", result)])]));
        }
        await Run(async wire =>
        {
            await wire.Load(id);
            Assert.Equal(expected, (await wire.Update(id, "tool_call")).GetProperty("title").GetString());
            await wire.Update(id, "tool_call_update");
            await wire.Result(2);
        });
    }

    [Theory]
    [InlineData("")]
    [InlineData("<cn-context>literal output</cn-context>\n")]
    public async Task LiveAndReplayedToolPreviewsExcludeAppendedContextEvenWhenTheResultIsEmpty(string body)
    {
        var catalog = new McpCatalog([new("test", "echo", "mcp__test__echo", "test",
            JsonElement.Parse("""{"type":"object"}"""), ToolAccess.Read, (_, _) => Task.FromResult(body))]);
        var args = new Dictionary<string, object?> { ["alias"] = "mcp__test__echo", ["arguments"] = JsonElement.Parse("{}") };
        var call = new FunctionCallContent("call", McpTools.CallName, args);
        var invoker = new ToolInvoker(_root, "session", new ToolSettings(), new DisplayReadBudget(), NullLogger<ToolInvoker>.Instance) { ResultSuffix = () => "unread chat" };
        var updates = new List<AcpSessionUpdate>();
        var terminal = new AcpTerminal(updates.Add);
        terminal.Bind("session");
        invoker.CallStarted += terminal.Started;
        invoker.CallCompleted += terminal.Completed;
        var result = await invoker.InvokeAsync(new FunctionInvocationContext
        {
            Function = catalog.Wrappers().Single(t => t.Name == McpTools.CallName),
            Arguments = new(args), CallContent = call
        }, CancellationToken.None);
        Assert.EndsWith("unread chat", Assert.IsType<string>(result));
        terminal.Replay([new ChatMessage(ChatRole.Assistant, [call]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call", result)])], CancellationToken.None);
        Assert.Equal([body, body], updates.Select(u => u.Update).OfType<AcpToolUpdate>().Select(u => u.Content.Single().Content.Text));
    }

    [Fact]
    public void ToolPreviewCapIncludesMarkerAndNeverSplitsSurrogatePairs()
    {
        const string suffix = "\n[truncated]";
        var prefix = new string('x', 16384 - suffix.Length - 1);
        var updates = new List<AcpSessionUpdate>();
        var terminal = new AcpTerminal(updates.Add);
        terminal.Bind("session");
        terminal.Replay([new ChatMessage(ChatRole.Tool, [
            new FunctionResultContent("excess", prefix + "🐈" + new string('x', 10) + "🐈"),
            new FunctionResultContent("exact", new string('x', 16382) + "🐈")])], CancellationToken.None);
        Assert.Equal(prefix + suffix, Assert.IsType<AcpToolUpdate>(updates[0].Update).Content[0].Content.Text);
        Assert.Equal(new string('x', 16382) + "🐈", Assert.IsType<AcpToolUpdate>(updates[1].Update).Content[0].Content.Text);
    }

    [Fact]
    public async Task TrustedStartupWarningsRespectAcpDiagnosticSink()
    {
        File.WriteAllText(ProjectFile, """{"jev":{"enabled":true}}""");
        await Run(async wire => await wire.New(), ["--trust-project"]);
        Assert.Single(_models);
    }

    [Fact]
    public async Task LoadHonorsSavedProfileButNotSavedEditModeOrCrossTrustHistory()
    {
        var id = "";
        await Run(async wire =>
        {
            id = await wire.New();
            await wire.Prompt(id, "first");
            await wire.Text(id, "ok");
            await wire.End();
        }, ["--mode", "edit", "--profile", "other"]);
        await Run(async wire =>
        {
            await wire.Load(id);
            await wire.ErrorReply(2, -32002);
        }, ["--trust-project"]);
        var file = Path.Combine(Project, "no-write.txt");
        _client.OnGetStreamingResponse = (messages, _) => messages.Last().Role == ChatRole.Tool ? Answer("ok") : WriteCall(file);
        await Run(async wire =>
        {
            await wire.Load(id);
            await wire.Text(id, "first", "user_message_chunk");
            await wire.Text(id, "ok");
            await wire.Result(2);
            await wire.Prompt(id);
            await wire.Update(id, "tool_call");
            var result = await wire.Update(id, "tool_call_update");
            Assert.Equal("failed", result.GetProperty("status").GetString());
            await wire.Text(id, "ok");
            await wire.End();
        });
        Assert.False(File.Exists(file));
        Assert.All(_models, m => Assert.Equal("operator-model", m));
        Assert.Contains("ask:", _client.RequestsReceived[1].Last().Text);
    }

    [Fact]
    public async Task TrustedKeepsStartSubmitAndStopHooks_RejectsBlockedPromptWithoutEchoingTheReason()
    {
        File.WriteAllText(ProjectFile, """
            {"hooks":{
              "sessionStart":[{"hooks":[{"type":"command","command":"start"}]}],
              "userPromptSubmit":[{"hooks":[{"type":"command","command":"submit"}]}],
              "stop":[{"hooks":[{"type":"command","command":"stop"}]}]}}
            """);
        await Run(async wire =>
        {
            var id = await wire.New();
            await wire.Prompt(id, "reject");
            await wire.ErrorReply(3, -32008);
            await wire.Prompt(id);
            await wire.Text(id, "ok");
            await wire.Text(id, "ok");
            await wire.End();
        }, ["--trust-project"]);
        Assert.Equal(["start", "submit", "submit", "stop", "stop"], _hooks.Calls);
        Assert.Equal(2, _client.RequestsReceived.Count);
        Assert.EndsWith("continue", _client.RequestsReceived.Last().Last().Text);
    }

    [Fact]
    public async Task SavedTrustCannotPromoteRunningAdapterAndRevocationBlocksNewAttachments()
    {
        File.WriteAllText(ProjectFile, """{"defaultProfile":"other"}""");
        await Run(async wire =>
        {
            ProjectTrust.Set(Project, true);
            await wire.New();
        });
        await Run(async wire => await wire.New(), ["--restricted"]);
        await Run(async wire =>
        {
            await wire.New();
            ProjectTrust.Set(Project, false);
            await wire.Send(2, "session/new", new { cwd = Project, mcpServers = Array.Empty<string>() });
            await wire.ErrorReply(2, -32006);
        });
        Assert.Equal(["default-model", "default-model", "operator-model"], _models);
    }

    [Fact]
    public async Task AdditionalDirectoryHistoryStillRequiresSeparateTrustAndFailureDoesNotLockTheStore()
    {
        var id = "";
        await Run(async wire => id = await wire.New(), ["--trust-project"]);
        var path = SessionStore.PathFor(Folder, id);
        var extra = Directory.CreateDirectory(Path.Combine(_root, "extra")).FullName;
        using (var store = SessionStore.Open(path).Store)
        {
            store.AppendDirsEvent([extra]);
            store.AppendDirsEvent([]);
        }
        await Run(async wire =>
        {
            await wire.Load(id);
            await wire.ErrorReply(2, -32006);
            ProjectTrust.Set(extra, true);
            await wire.Load(id);
            await wire.Result(2);
        }, ["--trust-project"]);
    }

    [Fact]
    public async Task LoadDoesNotSilentlyActivateAdditionalRootsOrChangeTheirSavedScope()
    {
        var id = "";
        await Run(async wire => id = await wire.New(), ["--trust-project"]);
        var path = SessionStore.PathFor(Folder, id);
        var extra = Directory.CreateDirectory(Path.Combine(_root, "extra")).FullName;
        using (var store = SessionStore.Open(path).Store) store.AppendDirsEvent([extra]);
        var original = File.ReadAllBytes(path);
        await Run(async wire =>
        {
            ProjectTrust.Set(extra, true);
            await wire.Load(id);
            Assert.Contains("active additional directories", await wire.ErrorReply(2, -32006));
            await wire.Prompt(id);
            await wire.ErrorReply(3, -32002);
            Assert.Equal(original, File.ReadAllBytes(path));
            using (var store = SessionStore.Open(path).Store) store.AppendDirsEvent([]);
            await wire.Load(id);
            await wire.Result(2);
        }, ["--trust-project", "--mode", "edit"]);
        Assert.Empty(_client.RequestsReceived);
    }

    [Fact]
    public async Task MinimalInUserSettingsFailsClosedAndCustomPolicyFiltersTheRegistry()
    {
        File.WriteAllText(ConfigFile, Config[..^1] + ""","harness":{"preset":"minimal"}}""");
        await Run(async wire =>
        {
            await wire.Send(2, "session/new", new { cwd = Project, mcpServers = Array.Empty<string>() });
            Assert.Contains("Docker", await wire.ErrorReply(2, -32006));
        });
        Assert.Empty(_models);
        File.WriteAllText(ConfigFile, Config[..^1] + ""","harness":{"preset":"custom","tools":["Read"]}}""");
        string[] tools = [];
        _client.OnGetStreamingResponse = (_, options) =>
        {
            tools = options!.Tools!.Select(t => t.Name).ToArray();
            return Answer("limited");
        };
        await Run(async wire =>
        {
            var id = await wire.New();
            await wire.Prompt(id);
            await wire.Text(id, "limited");
            await wire.End();
        });
        Assert.Equal(["Read"], tools);
    }

    [Fact]
    public async Task InvalidToolPairInSavedHistoryCannotBeReplayedOrModified()
    {
        var id = "";
        _client.OnGetStreamingResponse = (messages, _) => messages.Last().Role == ChatRole.Tool ? Answer("done") : WriteCall(Path.Combine(Project, "output.txt"));
        await Run(async wire =>
        {
            id = await wire.New();
            await wire.Prompt(id);
            await wire.Update(id, "tool_call");
            await wire.Update(id, "tool_call_update");
            await wire.Text(id, "done");
            await wire.End();
        });
        var file = SessionStore.PathFor(Folder + ".restricted", id);
        var lines = File.ReadAllLines(file);
        var result = Array.FindLastIndex(lines, line => line.Contains("write-1", StringComparison.Ordinal));
        Assert.True(result > 0);
        lines[result] = lines[result].Replace("write-1", "wrong-id");
        File.WriteAllLines(file, lines);
        var damaged = File.ReadAllBytes(file);
        await Run(async wire =>
        {
            await wire.Load(id);
            await wire.ErrorReply(2, -32005);
            await wire.Prompt(id);
            await wire.ErrorReply(3, -32002);
        });
        Assert.Equal(damaged, File.ReadAllBytes(file));
        Assert.Single(_models);
    }

    [Theory]
    [InlineData("--profile", "unknown")]
    [InlineData("--effort", "unsupported")]
    public async Task BadOperatorSettingsDoNotSignalAcpAuthenticationRequired(string option, string value)
    {
        await Run(async wire =>
        {
            await wire.Send(2, "session/new", new { cwd = Project, mcpServers = Array.Empty<string>() });
            Assert.Contains("main profile", await wire.ErrorReply(2, -32010));
        }, [option, value]);
        Assert.Empty(_models);
    }

    [Fact]
    public async Task MissingCredentialsBeforeNewOrLoad_NoLoginNoLeakNoOrphanLock()
    {
        var id = "";
        await Run(async wire => id = await wire.New());
        var file = SessionStore.PathFor(Folder + ".restricted", id);
        var original = File.ReadAllBytes(file);
        File.WriteAllText(ConfigFile, Config.Replace(Secret, Secret + "${CN_ACP_TEST_UNSET_9F91C253}"));
        await Run(async wire =>
        {
            await wire.Send(2, "session/new", new { cwd = Project, mcpServers = Array.Empty<string>() });
            Assert.Contains("credentials", await wire.ErrorReply(2, -32000));
            await wire.Load(id);
            Assert.Contains("codeninja login", await wire.ErrorReply(2, -32000));
            Assert.Equal(original, File.ReadAllBytes(file));
            using var unlocked = SessionStore.Open(file).Store;
        });
        Assert.Single(_models);
    }

    [Fact]
    public async Task ProviderFailureDoesNotEchoRawErrorAndDoesNotPoisonNextPrompt()
    {
        _client.OnGetStreamingResponse = (_, _) => throw new InvalidOperationException(Secret);
        await Run(async wire =>
        {
            var id = await wire.New();
            await wire.Prompt(id);
            await wire.ErrorReply(3, -32009);
            _client.OnGetStreamingResponse = (_, _) => Answer("again");
            await wire.Prompt(id);
            await wire.Text(id, "again");
            await wire.End();
        });
    }

    [Theory]
    [InlineData("sessionStart")]
    [InlineData("userPromptSubmit")]
    public async Task DisconnectCancelsOpenOrTurnAndReleasesSessionLock(string eventName)
    {
        File.WriteAllText(ProjectFile, TestJson.Serialize(new
        {
            hooks = new Dictionary<string, object> { [eventName] = new[] { new { hooks = new[] { new { type = "command", command = "wait" } } } } }
        }));
        await Run(async wire =>
        {
            if (eventName == "sessionStart") await wire.Send(2, "session/new", new { cwd = Project, mcpServers = Array.Empty<string>() });
            else await wire.Prompt(await wire.New());
            var token = await _hooks.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(token.IsCancellationRequested);
            Assert.Throws<SessionInUseException>(() => SessionStore.Open(SessionFiles.Single(Folder)));
        }, ["--trust-project"]);
        Assert.True((await _hooks.Waiting.Task).IsCancellationRequested);
        using var unlocked = SessionStore.Open(SessionFiles.Single(Folder)).Store;
        Assert.Empty(_client.RequestsReceived);
    }

    private sealed class StalledOutput(bool cooperative) : MemoryStream
    {
        internal TaskCompletionSource<CancellationToken> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult(cancellationToken);
            await Release.Task.WaitAsync(cooperative ? cancellationToken : CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisconnectCancelsStalledOutputWithoutWaitingForAFlush(bool cooperative)
    {
        var pipe = new Pipe();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        using var input = pipe.Reader.AsStream();
        using var output = new StalledOutput(cooperative);
        var connection = new AcpConnection(input, output, lifetime);
        var running = connection.RunAsync(_ => { }, timeout.Token);
        try
        {
            connection.Reply(new(null, new AcpResult()));
            var write = await output.Started.Task.WaitAsync(timeout.Token);
            await pipe.Writer.CompleteAsync();
            await running.WaitAsync(timeout.Token);
            Assert.True(write.IsCancellationRequested);
            Assert.False(timeout.IsCancellationRequested);
        }
        finally { output.Release.TrySetResult(); }
    }

    [Fact]
    public async Task ConcurrentSessionsHaveIndependentCancellationAndBusySlots()
    {
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<ChatResponseUpdate> Wait([EnumeratorCancellation] CancellationToken token = default)
        {
            waiting.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { canceled.SetResult(); }
            yield break;
        }
        _client.OnGetStreamingResponse = (messages, _) => messages.Last().Text.EndsWith("wait", StringComparison.Ordinal) ? Wait() : Answer("ready");
        await Run(async wire =>
        {
            var a = await wire.New();
            await wire.Prompt(a, "wait", id: 8);
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await wire.Prompt(a, "do not enqueue", 9);
            await wire.ErrorReply(9, -32001);
            await wire.Prompt(a, "duplicate ID", 8);
            await wire.ErrorReply(null, -32600);
            var b = await wire.New();
            await wire.Cancel(b);
            await wire.Prompt(b, "run concurrently", "8");
            await wire.Text(b, "ready");
            await wire.End("8");
            Assert.False(canceled.Task.IsCompleted);
            await wire.Cancel(a);
            await wire.End(8, "cancelled");
            Assert.True(canceled.Task.IsCompletedSuccessfully);
            await wire.Prompt(a, "run again");
            await wire.Text(a, "ready");
            await wire.End();
        });
        Assert.Equal(3, _client.RequestsReceived.Count);
        Assert.DoesNotContain(_client.RequestsReceived.Last(), m => m.Text.Contains("run concurrently", StringComparison.Ordinal));
    }
}
