using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

public sealed class ReplModeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-mode-").FullName;
    private readonly string _projectRoot;
    private readonly string _sessionFolder;

    public ReplModeTests()
    {
        _projectRoot = Path.Combine(_root, "project");
        _sessionFolder = Path.Combine(_root, "sessions");
        Directory.CreateDirectory(_projectRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class ScriptedHandler(params string[][] responses) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = new();
        public Action<int>? OnRequest { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            OnRequest?.Invoke(Bodies.Count);
            var chunks = responses[Bodies.Count - 1];
            var sse = string.Concat(chunks.Select(c => $"data: {c}\n\n")) + "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private static string Content(string text) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text } } } });

    private static string ToolCall(string id, string name, object arguments) =>
        JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    delta = new
                    {
                        tool_calls = new[]
                        {
                            new { index = 0, id, type = "function", function = new { name, arguments = JsonSerializer.Serialize(arguments) } }
                        }
                    },
                    finish_reason = "tool_calls"
                }
            }
        });

    private static Settings CreateSettings(IReadOnlyList<string>? readOnlyPrefixes = null) => new(
        DefaultProfile: "p",
        Profiles: new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
        {
            ["p"] = new Profile(ModelId: "m", Provider: new ProviderSettings("https://p.example.com", "k"), PromptVariant: "glm")
        },
        Tools: new ToolSettings(MaxIterations: 5, Bash: readOnlyPrefixes == null ? null : new BashToolSettings(ReadOnlyPrefixes: readOnlyPrefixes)));

    private async Task<Repl> CreateReplAsync(ScriptedHandler handler, string input, StringWriter? stdout = null, AgentMode mode = AgentMode.Ask, Settings? settings = null, StringWriter? stderr = null)
    {
        settings ??= CreateSettings();
        return await Repl.CreateAsync(_projectRoot, settings, settings.Profiles!["p"],
            new ConsoleTerminal(new StringReader(input), stdout ?? new StringWriter(), stderr ?? new StringWriter()),
            new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p), SessionFolder = _sessionFolder, ProfileName = "p", InitialMode = mode });
    }

    private static List<JsonElement> Lines(string path) =>
        File.ReadAllLines(path).Where(l => l.Length > 0).Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();

    private static List<string> UserTexts(Repl repl) =>
        repl.Session.Transcript.Where(m => m.Role == ChatRole.User).Select(m => m.Text).ToList();

    private static string MessageText(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content)) return string.Empty;
        return content.ValueKind == JsonValueKind.String
            ? content.GetString() ?? string.Empty
            : string.Concat(content.EnumerateArray().Select(p => p.TryGetProperty("text", out var t) ? t.GetString() : ""));
    }

    private static string ToolResult(Repl repl, string callId) =>
        repl.Session.Transcript
            .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Single(r => r.CallId == callId).Result as string ?? string.Empty;

    [Fact]
    public async Task SlashModePlan_ThenPrompt_PersistsBlockAndEvent_SecondPromptHasNoBlock()
    {
        var handler = new ScriptedHandler([Content("a")], [Content("b")]);
        string path;
        await using (var repl = await CreateReplAsync(handler, "/plan\nfirst\nsecond\n/exit\n"))
        {
            await repl.RunAsync();
            path = repl.SessionFilePath;
            Assert.Equal([AgentMode.Plan.ContextBlock() + "\nfirst", "second"], UserTexts(repl));
        }

        var lines = Lines(path);
        Assert.Equal(["header", "event", "msg", "msg", "msg", "msg"], lines.Select(l => l.GetProperty("t").GetString()));
        Assert.Equal("mode", lines[1].GetProperty("kind").GetString());
        Assert.Equal("plan", lines[1].GetProperty("mode").GetString());
        Assert.Equal("user", lines[2].GetProperty("msg").GetProperty("role").GetString());
        Assert.StartsWith("<cn-context kind=\"mode\">plan: ", lines[2].GetProperty("msg").GetProperty("contents")[0].GetProperty("text").GetString());

        // The block rides in the user message, never in a system message.
        using var body = JsonDocument.Parse(handler.Bodies[0]);
        var messages = body.RootElement.GetProperty("messages").EnumerateArray().ToList();
        Assert.All(messages.Where(m => m.GetProperty("role").GetString() == "system"),
            m => Assert.DoesNotContain("cn-context", MessageText(m)));
        Assert.StartsWith("<cn-context kind=\"mode\">plan: ", MessageText(messages.Last(m => m.GetProperty("role").GetString() == "user")));
    }

    [Fact]
    public async Task ModeSwitch_BlockOnlyOnChange_EventPerAnnouncement_ToolsJsonByteIdentical()
    {
        var handler = new ScriptedHandler([Content("a")], [Content("b")], [Content("c")]);
        string path;
        await using (var repl = await CreateReplAsync(handler, "hi\n/edit\nthere\n/edit\nagain\n/exit\n"))
        {
            await repl.RunAsync();
            path = repl.SessionFilePath;
            Assert.Equal(
                [AgentMode.Ask.ContextBlock() + "\nhi", AgentMode.Edit.ContextBlock() + "\nthere", "again"],
                UserTexts(repl));
            Assert.Equal(AgentMode.Edit, repl.Gate.Mode);
        }

        var modes = Lines(path)
            .Where(l => l.GetProperty("t").GetString() == "event" && l.GetProperty("kind").GetString() == "mode")
            .Select(l => l.GetProperty("mode").GetString());
        Assert.Equal(["ask", "edit"], modes);

        var toolsJson = handler.Bodies.Select(b =>
        {
            using var doc = JsonDocument.Parse(b);
            return doc.RootElement.GetProperty("tools").GetRawText();
        }).ToList();
        Assert.Equal(3, toolsJson.Count);
        Assert.Equal(toolsJson[0], toolsJson[1]);
        Assert.Equal(toolsJson[0], toolsJson[2]);
    }

    [Theory]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(UnauthorizedAccessException))]
    public async Task ModeEventWriteFails_ReportsError_TurnProceedsWithBlock(Type exceptionType)
    {
        var handler = new ScriptedHandler([Content("a")], [Content("b")]);
        var stderr = new StringWriter();
        string path;
        await using (var repl = await CreateReplAsync(handler, "hi\n/edit\nthere\n/exit\n", stderr: stderr))
        {
            // By the first request the store holds the file (created by the ask turn's mode event).
            handler.OnRequest = n =>
            {
                if (n == 1)
                {
                    SessionStoreFaults.FailWrites(repl.Session.Store!, l => l.Contains("\"kind\":\"mode\""),
                        () => (Exception)Activator.CreateInstance(exceptionType, "disk full")!);
                }
            };

            Assert.Equal(0, await repl.RunAsync());
            path = repl.SessionFilePath;
            Assert.Contains($"cannot record mode in {repl.SessionFilePath}: disk full", stderr.ToString());
            Assert.Equal(AgentMode.Edit, repl.Gate.Mode);
        }

        // The second turn's request is sent and carries the edit-mode block.
        Assert.Equal(2, handler.Bodies.Count);
        using (var body = JsonDocument.Parse(handler.Bodies[1]))
        {
            var lastUser = body.RootElement.GetProperty("messages").EnumerateArray().Last(m => m.GetProperty("role").GetString() == "user");
            Assert.Equal(AgentMode.Edit.ContextBlock() + "\nthere", MessageText(lastUser));
        }

        // Its user message is persisted; the failed edit mode event is not.
        var lines = Lines(path);
        var modes = lines
            .Where(l => l.GetProperty("t").GetString() == "event" && l.GetProperty("kind").GetString() == "mode")
            .Select(l => l.GetProperty("mode").GetString());
        Assert.Equal(["ask"], modes);
        var userTexts = lines
            .Where(l => l.GetProperty("t").GetString() == "msg" && l.GetProperty("msg").GetProperty("role").GetString() == "user")
            .Select(l => l.GetProperty("msg").GetProperty("contents")[0].GetProperty("text").GetString());
        Assert.Equal([AgentMode.Ask.ContextBlock() + "\nhi", AgentMode.Edit.ContextBlock() + "\nthere"], userTexts);

        // Unmatched writes went through unchanged: the file still loads.
        var (store, loaded) = SessionStore.Open(path);
        store.Dispose();
        Assert.Equal(4, loaded.Units.Count);
        Assert.Equal("ask", loaded.Mode);
    }

    [Theory]
    [InlineData("/ask now\n/exit\n", "/ask")]
    [InlineData("/plan x\n/exit\n", "/plan")]
    [InlineData("/edit now\n/exit\n", "/edit")]
    [InlineData("/EDIT plan extra\n/exit\n", "/edit")]
    public async Task ModeCommand_WithArgument_PrintsUsage_ChangesNothing(string input, string usage)
    {
        var handler = new ScriptedHandler();
        var stdout = new StringWriter();
        await using var repl = await CreateReplAsync(handler, input, stdout);

        await repl.RunAsync();

        Assert.Empty(handler.Bodies);
        Assert.Contains($"\nask> Usage: {usage}\n", stdout.ToString());
        Assert.DoesNotContain("Current mode", stdout.ToString());
        Assert.Equal(AgentMode.Ask, repl.Mode);
        // The prompt after the usage line still shows ask.
        Assert.EndsWith("Usage: " + usage + "\nask> ", stdout.ToString());
    }

    [Fact]
    public async Task ModeCommand_PrintsNoMessage_TheNextPromptShowsTheMode()
    {
        var handler = new ScriptedHandler([Content("a")]);
        var stdout = new StringWriter();
        await using var repl = await CreateReplAsync(handler, "/plan\nhi\n/edit\n/ask\n/exit\n", stdout);

        await repl.RunAsync();

        string output = stdout.ToString();
        Assert.DoesNotContain("applies from the next prompt", output);
        Assert.DoesNotContain("Current mode", output);
        // The plain reader echoes nothing, so each prompt follows the previous one's output directly.
        Assert.Contains("\nask> plan> ", output);
        Assert.EndsWith("\nplan> edit> ask> ", output);
        Assert.Equal([AgentMode.Plan.ContextBlock() + "\nhi"], UserTexts(repl));
        Assert.Equal(AgentMode.Ask, repl.Mode);
    }

    [Fact]
    public async Task SlashMode_IsAnUnknownCommand()
    {
        var handler = new ScriptedHandler();
        var stdout = new StringWriter();
        await using var repl = await CreateReplAsync(handler, "/mode plan\n/exit\n", stdout);

        await repl.RunAsync();

        Assert.Empty(handler.Bodies);
        Assert.Contains("Unknown command: /mode\n", stdout.ToString());
        Assert.EndsWith("\nask> ", stdout.ToString());
        Assert.Equal(AgentMode.Ask, repl.Mode);
    }

    [Fact]
    public async Task ModeCommand_OnlyRecordsRequest_GateChangesAtNextPrompt()
    {
        await using var repl = await CreateReplAsync(new ScriptedHandler(), "/EDIT\n/exit\n");

        await repl.RunAsync();

        Assert.Equal(AgentMode.Edit, repl.Mode);
        Assert.Equal(AgentMode.Ask, repl.Gate.Mode);
        Assert.False(File.Exists(repl.SessionFilePath));
    }

    [Fact]
    public void Next_RotatesAskPlanEditAsk()
    {
        Assert.Equal(AgentMode.Plan, AgentMode.Ask.Next());
        Assert.Equal(AgentMode.Edit, AgentMode.Plan.Next());
        Assert.Equal(AgentMode.Ask, AgentMode.Edit.Next());
    }

    [Fact]
    public void Next_VisitsEveryModeOnceFromAnyStart()
    {
        var all = Enum.GetValues<AgentMode>();
        foreach (var start in all)
        {
            var visited = new List<AgentMode> { start };
            for (var mode = start.Next(); mode != start; mode = mode.Next())
            {
                Assert.DoesNotContain(mode, visited);
                visited.Add(mode);
            }
            Assert.Equal(all.Order(), visited.Order());
        }
    }

    [Fact]
    public async Task ModeRequestedDuringTurn_CallsInThatTurnUseStartingMode()
    {
        string first = Path.Combine(_projectRoot, "first.txt");
        string second = Path.Combine(_projectRoot, "second.txt");
        var handler = new ScriptedHandler(
            [ToolCall("call_1", "Write", new { file_path = first, content = "1" })],
            [Content("done 1")],
            [ToolCall("call_2", "Write", new { file_path = second, content = "2" })],
            [Content("done 2")]);
        await using var repl = await CreateReplAsync(handler, "go\nagain\n/exit\n", mode: AgentMode.Edit);
        handler.OnRequest = n => { if (n == 1) repl.RequestMode(AgentMode.Ask); };

        await repl.RunAsync();

        Assert.Equal("1", File.ReadAllText(first));
        Assert.False(File.Exists(second));
        Assert.Equal("tool call blocked: not available in ask mode", ToolResult(repl, "call_2"));
        Assert.Equal([AgentMode.Edit.ContextBlock() + "\ngo", AgentMode.Ask.ContextBlock() + "\nagain"], UserTexts(repl));
    }

    [Fact]
    public async Task ConfiguredReadOnlyPrefixes_ReachTheGate()
    {
        var handler = new ScriptedHandler(
            [ToolCall("call_echo", "Bash", new { command = "echo hi" })],
            [ToolCall("call_ls", "Bash", new { command = "ls" })],
            [Content("done")]);
        await using var repl = await CreateReplAsync(handler, "", settings: CreateSettings(["echo"]));

        int exit = await repl.RunOneShotAsync("run them");

        Assert.Equal(0, exit);
        Assert.Equal("hi\nexit code: 0", ToolResult(repl, "call_echo"));
        Assert.StartsWith("tool call blocked: not available in ask mode", ToolResult(repl, "call_ls"));
    }

    private static (List<string> Tools, string System, string User, string SkillDescription) FirstRequest(ScriptedHandler handler)
    {
        using var body = JsonDocument.Parse(handler.Bodies[0]);
        var tools = body.RootElement.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("function")).ToList();
        var messages = body.RootElement.GetProperty("messages").EnumerateArray().ToList();
        return (
            tools.Select(t => t.GetProperty("name").GetString()!).ToList(),
            MessageText(messages.Single(m => m.GetProperty("role").GetString() == "system")),
            MessageText(messages.Last(m => m.GetProperty("role").GetString() == "user")),
            tools.Single(t => t.GetProperty("name").GetString() == "Skill").GetProperty("description").GetString()!);
    }

    [Fact]
    public async Task AskBlock_NamesTheShellTool_BashByDefault()
    {
        Assert.Equal(
            "<cn-context kind=\"mode\">ask: read-only. Write, Edit and Delete are unavailable; Bash runs only read-only commands.</cn-context>",
            AgentMode.Ask.ContextBlock());
        Assert.Equal(AgentMode.Ask.ContextBlock(), AgentMode.Ask.ContextBlock("Bash"));
        Assert.Equal(
            "<cn-context kind=\"mode\">ask: read-only. Write, Edit and Delete are unavailable; PowerShell runs only read-only commands.</cn-context>",
            AgentMode.Ask.ContextBlock("PowerShell"));
        Assert.Equal(AgentMode.Plan.ContextBlock(), AgentMode.Plan.ContextBlock("PowerShell"));
        Assert.Equal(AgentMode.Edit.ContextBlock(), AgentMode.Edit.ContextBlock("PowerShell"));
    }

    [Fact]
    public async Task ShellPowerShell_FirstRequest_NamesPowerShell_AndAskModeBlocksRemoveItem()
    {
        string file = Path.Combine(_projectRoot, "x");
        File.WriteAllText(file, "keep");
        var handler = new ScriptedHandler(
            [ToolCall("call_rm", "PowerShell", new { command = "Remove-Item x" })],
            [Content("done")]);
        var settings = CreateSettings();
        settings = settings with { Tools = settings.Tools! with { Shell = "powershell" } };
        await using var repl = await CreateReplAsync(handler, "", settings: settings);

        Assert.Equal(0, await repl.RunOneShotAsync("remove x"));

        var (tools, system, user, skill) = FirstRequest(handler);
        Assert.Contains("PowerShell", tools);
        Assert.DoesNotContain("Bash", tools);
        string shipped = CodeNinja.Prompts.PromptVariants.GetVariant("glm").Trim();
        // The variant names PowerShell wherever the shipped prompt says `Bash`.
        Assert.Contains("`Bash`", shipped);
        Assert.StartsWith(shipped.Replace("`Bash`", "`PowerShell`", StringComparison.Ordinal) + "\n\n", system);
        Assert.StartsWith("<cn-context kind=\"mode\">ask: read-only. Write, Edit and Delete are unavailable; PowerShell runs only read-only commands.</cn-context>\n", user);
        Assert.Equal(SkillToolFactory.Description("PowerShell"), skill);
        Assert.StartsWith("tool call blocked: not available in ask mode: PowerShell runs only read-only commands starting with one of: git log,",
            ToolResult(repl, "call_rm"));
        Assert.Equal("keep", File.ReadAllText(file));
    }

    [Fact]
    public async Task ShellUnset_OffWindows_FirstRequestIsTheBashOne()
    {
        var handler = new ScriptedHandler([Content("done")]);
        await using var repl = await CreateReplAsync(handler, "");

        Assert.Equal(0, await repl.RunOneShotAsync("hi"));

        var (tools, system, user, skill) = FirstRequest(handler);
        Assert.Contains("Bash", tools);
        Assert.DoesNotContain("PowerShell", tools);
        Assert.StartsWith(CodeNinja.Prompts.PromptVariants.GetVariant("glm").Trim() + "\n\n", system);
        Assert.Equal(AgentMode.Ask.ContextBlock() + "\nhi", user);
        Assert.Equal(SkillToolFactory.DefaultDescription, skill);
    }

    [Fact]
    public async Task ShellPowerShell_SlashProfile_TheNextRequestNamesPowerShellInTheOtherVariant()
    {
        var handler = new ScriptedHandler([Content("a")], [Content("b")]);
        var settings = CreateSettings();
        settings.Profiles!["q"] = new Profile(ModelId: "q", Provider: new ProviderSettings("https://p.example.com", "k"), PromptVariant: "openai");
        settings = settings with { Tools = settings.Tools! with { Shell = "powershell" } };
        await using var repl = await CreateReplAsync(handler, "hi\n/profile q\nagain\n/exit\n", settings: settings);

        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(2, handler.Bodies.Count);
        string openai = CodeNinja.Prompts.PromptVariants.GetVariant("openai").Trim();
        Assert.Contains("run commands only with `Bash`", openai);
        using var second = JsonDocument.Parse(handler.Bodies[1]);
        var system = second.RootElement.GetProperty("messages").EnumerateArray().Single(m => m.GetProperty("role").GetString() == "system");
        Assert.StartsWith(openai.Replace("`Bash`", "`PowerShell`", StringComparison.Ordinal) + "\n\n", MessageText(system));
    }

    [Fact]
    public async Task ConfiguredPowerShellPrefixes_ReachTheGate()
    {
        var handler = new ScriptedHandler(
            [ToolCall("call_ls", "PowerShell", new { command = "ls" })],
            [Content("done")]);
        var settings = CreateSettings();
        settings = settings with
        {
            Tools = settings.Tools! with { Shell = "powershell", PowerShell = new PowerShellToolSettings(ReadOnlyPrefixes: ["Get-Date"]) }
        };
        await using var repl = await CreateReplAsync(handler, "", settings: settings);

        Assert.Equal(0, await repl.RunOneShotAsync("run it"));

        Assert.StartsWith("tool call blocked: not available in ask mode: PowerShell runs only read-only commands starting with one of: Get-Date (",
            ToolResult(repl, "call_ls"));
        Assert.Equal(["Get-Date"], repl.Gate.PowerShellReadOnlyPrefixes);
    }

    [Fact]
    public async Task Resume_ReportsResultingMode()
    {
        string id;
        await using (var repl = await CreateReplAsync(new ScriptedHandler([Content("a")]), "/plan\nhi\n/exit\n"))
        {
            await repl.RunAsync();
            id = repl.Session.SessionId;
        }

        var stdout = new StringWriter();
        await using var resumed = await CreateReplAsync(new ScriptedHandler(), "/edit\n/resume " + id + "\n/exit\n", stdout);
        await resumed.RunAsync();

        Assert.Contains("profile 'p', mode 'plan').", stdout.ToString());
        Assert.Equal(AgentMode.Plan, resumed.Mode);
    }

    [Fact]
    public async Task OneShot_AnnouncesModeAndGatesWrites()
    {
        string file = Path.Combine(_projectRoot, "x.txt");
        var handler = new ScriptedHandler(
            [ToolCall("call_1", "Write", new { file_path = file, content = "1" })],
            [Content("done")]);
        await using var repl = await CreateReplAsync(handler, "", mode: AgentMode.Plan);

        int exit = await repl.RunOneShotAsync("write it");

        Assert.Equal(0, exit);
        Assert.False(File.Exists(file));
        Assert.Equal("tool call blocked: not available in plan mode", ToolResult(repl, "call_1"));
        Assert.Equal([AgentMode.Plan.ContextBlock() + "\nwrite it"], UserTexts(repl));
    }

    [Fact]
    public async Task Resume_RestoresRecordedMode_UnlessOverridden()
    {
        string id;
        await using (var repl = await CreateReplAsync(new ScriptedHandler([Content("a")]), "/plan\nhi\n/exit\n"))
        {
            await repl.RunAsync();
            id = repl.Session.SessionId;
        }

        // Recorded mode restored and already announced: no new block.
        var handler = new ScriptedHandler([Content("b")]);
        await using (var resumed = await CreateReplAsync(handler, "again\n/exit\n"))
        {
            Assert.True(await resumed.ResumeAsync(id, profileOverride: null));
            Assert.Equal(AgentMode.Plan, resumed.Mode);
            await resumed.RunAsync();
            Assert.Equal("again", UserTexts(resumed)[^1]);
            Assert.Equal(AgentMode.Plan, resumed.Gate.Mode);
        }

        // An explicit mode wins and is announced on the next prompt.
        await using (var overridden = await CreateReplAsync(new ScriptedHandler([Content("c")]), "more\n/exit\n"))
        {
            Assert.True(await overridden.ResumeAsync(id, profileOverride: null, modeOverride: AgentMode.Edit));
            Assert.Equal(AgentMode.Edit, overridden.Mode);
            await overridden.RunAsync();
            Assert.Equal(AgentMode.Edit.ContextBlock() + "\nmore", UserTexts(overridden)[^1]);
        }

        var (store, loaded) = SessionStore.Open(SessionStore.PathFor(_sessionFolder, id));
        store.Dispose();
        Assert.Equal("edit", loaded.Mode);
    }

    [Fact]
    public async Task Resume_NoRecordedMode_KeepsCurrentMode()
    {
        string id = Guid.CreateVersion7().ToString();
        using (var store = SessionStore.Create(_sessionFolder, id,
                   () => new SessionHeader(id, _projectRoot, "p", PrefixHashes.Compute([], "v", "i"))))
        {
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "old")));
        }

        await using var repl = await CreateReplAsync(new ScriptedHandler(), "", mode: AgentMode.Edit);
        Assert.True(await repl.ResumeAsync(id, profileOverride: null));
        Assert.Equal(AgentMode.Edit, repl.Mode);
    }
}
