using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The agent modes through the REPL, observed in the requests and the session file: <c>/plan</c> and <c>/edit</c>
/// announce a mode in the next user message only when it changes and record a <c>mode</c> event; the read-only modes
/// gate writes and shell commands (Bash, Zsh and PowerShell); a resume restores the recorded mode unless one is given.
/// </summary>
public sealed class ReplModeTests : IDisposable
{
    /// <summary>The opening of every mode block; the mode's name and a colon follow it.</summary>
    private const string ModeBlock = "<cn-context kind=\"mode\">";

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

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            var chunks = responses[Bodies.Count - 1];
            var sse = string.Concat(chunks.Select(c => $"data: {c}\n\n")) + "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private static string Content(string text) =>
        FakeChatSse.Text(text);

    private static string ToolCall(string id, string name, object arguments) =>
        FakeChatSse.ToolCall(name, arguments, id, finishReason: "tool_calls");

    private static Settings CreateSettings(IReadOnlyList<string>? readOnlyPrefixes = null) => new(
        DefaultProfile: "p",
        Profiles: [
            new Profile("p", Model: "m", Endpoint: "https://p.example.com", ApiKey: "k", PromptVariant: "glm")
        ],
        Tools: new ToolSettings(MaxIterations: 5, Shell: "bash", Bash: readOnlyPrefixes == null ? null : new BashToolSettings(ReadOnlyPrefixes: readOnlyPrefixes)));

    private async Task<Repl> CreateReplAsync(ScriptedHandler handler, string input, AgentMode mode = AgentMode.Ask, Settings? settings = null)
    {
        settings ??= CreateSettings();
        return await TestRepl.CreateAsync(_projectRoot, settings, settings.ProfileNamed("p"),
            new ConsoleTerminal(new StringReader(input), new StringWriter(), new StringWriter()),
            new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p), SessionFolder = _sessionFolder, ProfileName = "p", InitialMode = mode });
    }

    private static string MessageText(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content)) return string.Empty;
        return content.ValueKind == JsonValueKind.String
            ? content.GetString() ?? string.Empty
            : string.Concat(content.EnumerateArray().Select(p => p.TryGetProperty("text", out var t) ? t.GetString() : ""));
    }

    private static List<JsonElement> Messages(string body)
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("messages").EnumerateArray().Select(m => m.Clone()).ToList();
    }

    private static string LastUserText(string body) =>
        MessageText(Messages(body).Last(m => m.GetProperty("role").GetString() == "user"));

    private static List<string?> ModeEvents(string path) =>
        SessionFiles.Events(path, "mode").Select(e => e.GetProperty("mode").GetString()).ToList();

    private static string ToolResult(string path, string callId) =>
        SessionFiles.Transcript(path)
            .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Single(r => r.CallId == callId).Result?.ToString() ?? string.Empty;

    [Fact]
    public async Task ShiftTabWithoutWrite_SkipsPlanInBothPromptAndSession()
    {
        var settings = CreateSettings() with { Harness = new HarnessSettings("custom", Tools: ["Read", "Edit"]) };
        var handler = new ScriptedHandler([Content("one")], [Content("two")]);
        var rotate = new ConsoleKeyInfo('\t', ConsoleKey.Tab, true, false, false);
        var enter = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);
        var keys = new Queue<ConsoleKeyInfo>([new('a', ConsoleKey.A, false, false, false), rotate, enter,
            new('b', ConsoleKey.B, false, false, false), rotate, enter, new('\u0004', ConsoleKey.D, false, false, true)]);
        var output = new StringWriter();
        var errors = new StringWriter();
        using var terminal = new ConsoleTerminal(outWriter: output, errorWriter: errors, width: 80, readKey: keys.Dequeue);
        await using (var repl = await TestRepl.CreateAsync(_projectRoot, settings, settings.ProfileNamed("p"), terminal,
            new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p), SessionFolder = _sessionFolder, ProfileName = "p" }))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Contains("edit> a", output.ToString());
        Assert.Contains("ask> b", output.ToString());
        Assert.DoesNotContain("without Write", errors.ToString());
        Assert.Equal(["edit", "ask"], ModeEvents(SessionFiles.Single(_sessionFolder)));
    }

    [Fact]
    public async Task SlashPlanAndEdit_AnnounceTheModeInTheUserMessageOnlyOnChange_PersistModeEvents_AndKeepTheToolsJson()
    {
        var handler = new ScriptedHandler([Content("a")], [Content("b")], [Content("c")], [Content("d")]);
        await using (var repl = await CreateReplAsync(handler, "/plan\nfirst\nsecond\n/edit\nthere\n/edit\nagain\n/exit\n"))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        // A block only where the mode changed, at the start of that turn's user message.
        Assert.Equal(4, handler.Bodies.Count);
        var sent = handler.Bodies.Select(LastUserText).ToList();
        Assert.StartsWith(ModeBlock + "plan:", sent[0]);
        Assert.EndsWith("</cn-context>\nfirst", sent[0]);
        Assert.Equal("second", sent[1]);
        Assert.StartsWith(ModeBlock + "edit:", sent[2]);
        Assert.EndsWith("</cn-context>\nthere", sent[2]);
        Assert.Equal("again", sent[3]);

        // The block rides in the user message, never in a system message.
        Assert.All(handler.Bodies.SelectMany(Messages).Where(m => m.GetProperty("role").GetString() == "system"),
            m => Assert.DoesNotContain("cn-context", MessageText(m)));

        // Each announcement is one mode event, recorded just before the user message it rides in, which is persisted
        // as sent.
        string path = SessionFiles.Single(_sessionFolder);
        Assert.Equal(["header", "event", "msg", "msg", "msg", "msg", "event", "msg", "msg", "msg", "msg"],
            SessionFiles.Lines(path).Select(l => l.GetProperty("t").GetString()));
        Assert.Equal(["plan", "edit"], ModeEvents(path));
        Assert.Equal(sent, SessionFiles.Transcript(path).Where(m => m.Role == ChatRole.User).Select(m => m.Text));

        // Switching modes never changes the tools the model sees.
        var toolsJson = handler.Bodies.Select(b =>
        {
            using var doc = JsonDocument.Parse(b);
            return doc.RootElement.GetProperty("tools").GetRawText();
        }).ToList();
        Assert.Single(toolsJson.Distinct(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(AgentMode.Ask)]
    [InlineData(AgentMode.Plan)]
    public async Task OneShot_ReadOnlyMode_BlocksWrite_RunsAConfiguredReadOnlyBashPrefix_AndBlocksOtherBash(AgentMode mode)
    {
        string file = Path.Combine(_projectRoot, "x.txt");
        var handler = new ScriptedHandler(
            [ToolCall("call_write", "Write", new { file_path = file, content = "1" })],
            [ToolCall("call_echo", "Bash", new { command = "echo hi" })],
            [ToolCall("call_ls", "Bash", new { command = "ls" })],
            [Content("done")]);
        await using (var repl = await CreateReplAsync(handler, "", mode, CreateSettings(["echo"])))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("write it"));
        }

        Assert.StartsWith(ModeBlock + mode.ToWire() + ":", LastUserText(handler.Bodies[0]));
        string path = SessionFiles.Single(_sessionFolder);
        Assert.Equal([mode.ToWire()], ModeEvents(path));
        Assert.False(File.Exists(file));
        Assert.StartsWith("tool call blocked", ToolResult(path, "call_write"));
        Assert.StartsWith("hi\n", ToolResult(path, "call_echo"));
        Assert.StartsWith("tool call blocked", ToolResult(path, "call_ls"));
    }

    [CodeNinja.Tests.Tools.ZshFact]
    public async Task Zsh_AskMode_UsesOnlyConfiguredZshPrefixes()
    {
        var handler = new ScriptedHandler(
            [ToolCall("print", "Zsh", new { command = "print -r -- hi" })],
            [ToolCall("ls", "Zsh", new { command = "ls" })],
            [Content("done")]);
        var settings = CreateSettings(["ls"]);
        settings = settings with { Tools = settings.Tools! with { Shell = "zsh", Zsh = new(ReadOnlyPrefixes: ["print"]) } };
        await using (var repl = await CreateReplAsync(handler, "", settings: settings))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("test"));
        }

        var path = SessionFiles.Single(_sessionFolder);
        Assert.Equal("hi\nexit code: 0", ToolResult(path, "print"));
        Assert.StartsWith("tool call blocked", ToolResult(path, "ls"));
    }

    [Theory]
    [InlineData("powershell", "PowerShell", "Remove-Item x")]
    [InlineData("zsh", "Zsh", "rm x")]
    public async Task ExplicitShell_FirstRequest_NamesSelectedShell_AndAskModeBlocksRemoval(string shell, string tool, string command)
    {
        string file = Path.Combine(_projectRoot, "x");
        File.WriteAllText(file, "keep");
        var handler = new ScriptedHandler(
            [ToolCall("call_rm", tool, new { command })],
            [Content("done")]);
        var settings = CreateSettings();
        settings = settings with { Tools = settings.Tools! with { Shell = shell } };
        await using (var repl = await CreateReplAsync(handler, "", settings: settings))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("remove x"));
        }

        using var body = JsonDocument.Parse(handler.Bodies[0]);
        var tools = body.RootElement.GetProperty("tools").EnumerateArray()
            .Select(t => t.GetProperty("function").GetProperty("name").GetString()).ToList();
        Assert.Equal(tool, Assert.Single(tools, name => name is "Bash" or "Zsh" or "PowerShell"));

        // The ask block names the session's shell tool.
        string user = LastUserText(handler.Bodies[0]);
        string block = user[..(user.IndexOf("</cn-context>", StringComparison.Ordinal) + "</cn-context>".Length)];
        Assert.StartsWith(ModeBlock + "ask:", block);
        Assert.Contains(tool, block);
        Assert.DoesNotContain("Bash", block);

        Assert.StartsWith("tool call blocked", ToolResult(SessionFiles.Single(_sessionFolder), "call_rm"));
        Assert.Equal("keep", File.ReadAllText(file));
    }

    [Fact]
    public async Task Resume_RestoresRecordedMode_UnlessOverridden()
    {
        await using (var repl = await CreateReplAsync(new ScriptedHandler([Content("a")]), "/plan\nhi\n/exit\n"))
        {
            await repl.RunAsync();
        }

        string path = SessionFiles.Single(_sessionFolder);
        string id = SessionFiles.IdOf(path);

        // The REPL starts in ask, but the recorded plan mode is restored and was already announced: no block, no event.
        var handler = new ScriptedHandler([Content("b")]);
        await using (var resumed = await CreateReplAsync(handler, "again\n/exit\n"))
        {
            Assert.True(await resumed.ResumeAsync(id, profileOverride: null));
            await resumed.RunAsync();
        }

        Assert.Equal("again", LastUserText(Assert.Single(handler.Bodies)));
        Assert.Equal(["plan"], ModeEvents(path));

        // An explicit mode wins and is announced on the next prompt.
        var overridden = new ScriptedHandler([Content("c")]);
        await using (var repl = await CreateReplAsync(overridden, "more\n/exit\n"))
        {
            Assert.True(await repl.ResumeAsync(id, profileOverride: null, modeOverride: AgentMode.Edit));
            await repl.RunAsync();
        }

        string text = LastUserText(Assert.Single(overridden.Bodies));
        Assert.StartsWith(ModeBlock + "edit:", text);
        Assert.EndsWith("</cn-context>\nmore", text);
        Assert.Equal(["plan", "edit"], ModeEvents(path));
        Assert.Equal(path, SessionFiles.Single(_sessionFolder));
    }
}
