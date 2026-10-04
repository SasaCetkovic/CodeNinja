using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Session;
using CodeNinja.Tests.Contracts;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// End-to-end Program tests of the interactive wiring (DW-7): <c>--mode</c> on a fresh launch, <c>--resume --mode</c>,
/// and the typed <c>/resume</c>, driven through <see cref="ProgramHarness"/>'s virtual terminal.
/// </summary>
[Collection("SequentialCli")]
public sealed class ProgramInteractiveTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cn-cli-interactive-" + Guid.NewGuid().ToString("N"));
    private readonly string _projectRoot;
    private readonly string _stateHome;
    private readonly string? _originalStateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private readonly ScriptedChatClient _client = new();

    public ProgramInteractiveTests()
    {
        _projectRoot = Path.Combine(_root, "project");
        _stateHome = Path.Combine(_root, "state");
        Directory.CreateDirectory(Path.Combine(_projectRoot, ".codeninja"));
        File.WriteAllText(Path.Combine(_projectRoot, ".codeninja", "settings.json"), """
        {
            "defaultProfile": "t",
            "profiles": {
                "t": { "modelId": "tm", "provider": { "endpoint": "https://t.example.com", "apiKey": "k" } }
            }
        }
        """);
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _projectRoot);
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", _stateHome);

        _client.OnGetStreamingResponse = (_, _) => TextStream("ok");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", _originalStateHome);
        if (Directory.Exists(_root))
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch
            {
            }
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> TextStream(string text)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, text);
    }

    private string SessionFolder => SessionPaths.GetSessionFolder(_projectRoot, _stateHome);

    private ProgramHarness.Result Run(string[] args, params string[] typedLines) =>
        ProgramHarness.Run(args, typedLines, _ => _client, stateHome: _stateHome);

    private string SeedSession(string mode)
    {
        string id = Guid.CreateVersion7().ToString();
        using var store = SessionStore.Create(SessionFolder, id,
            () => new SessionHeader(id, _projectRoot, "t", PrefixHashes.Compute([], "", "")));
        store.AppendModeEvent(mode);
        store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "earlier")));
        return id;
    }

    private string FirstRequestUserText()
    {
        Assert.NotEmpty(_client.RequestsReceived);
        return _client.RequestsReceived[0].Last(m => m.Role == ChatRole.User).Text;
    }

    private static List<JsonElement> Records(string path) =>
        File.ReadAllLines(path)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .ToList();

    private static bool IsModeEvent(JsonElement e) =>
        e.GetProperty("t").GetString() == "event" && e.GetProperty("kind").GetString() == "mode";

    private static List<string> ModeEvents(string path) =>
        Records(path).Where(IsModeEvent).Select(e => e.GetProperty("mode").GetString()!).ToList();

    [Fact]
    public void Fresh_DefaultMode_IsAsk()
    {
        var result = Run([], "/mode", "hi");

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Contains("Current mode: ask", result.Stdout);
        Assert.StartsWith(AgentMode.Ask.ContextBlock(), FirstRequestUserText());

        string? path = SessionStore.FindLatest(SessionFolder, null);
        Assert.NotNull(path);
        Assert.Equal(["ask"], ModeEvents(path!));
    }

    [Fact]
    public void Fresh_ModePlan_IsPlan()
    {
        var result = Run(["--mode", "plan"], "/mode", "hi");

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Contains("Current mode: plan", result.Stdout);
        Assert.StartsWith(AgentMode.Plan.ContextBlock(), FirstRequestUserText());

        string? path = SessionStore.FindLatest(SessionFolder, null);
        Assert.NotNull(path);
        Assert.Equal(["plan"], ModeEvents(path!));
    }

    [Fact]
    public void Resume_WithModeOverride_SendsOverrideAndRecordsIt()
    {
        string id = SeedSession("ask");

        var result = Run(["--resume", id, "--mode", "edit"], "hi");

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Contains($"Resumed session {id} (", result.Stdout);
        Assert.Contains("mode 'edit')", result.Stdout);
        Assert.StartsWith(AgentMode.Edit.ContextBlock(), FirstRequestUserText());
        Assert.Equal(["ask", "edit"], ModeEvents(SessionStore.PathFor(SessionFolder, id)));
    }

    [Fact]
    public void Resume_WithoutMode_RestoresRecordedModeWithoutNewEvent()
    {
        string id = SeedSession("plan");

        var result = Run(["--resume", id], "hi");

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Contains($"Resumed session {id} (", result.Stdout);
        Assert.Contains("mode 'plan')", result.Stdout);

        string userText = FirstRequestUserText();
        Assert.DoesNotContain("<cn-context kind=\"mode\">", userText);
        Assert.EndsWith("hi", userText);

        var records = Records(SessionStore.PathFor(SessionFolder, id));
        int promptIndex = records.FindIndex(e =>
            e.GetProperty("t").GetString() == "msg" && e.GetRawText().Contains("\"hi\""));
        Assert.True(promptIndex > 0, "the prompt's user message was not persisted to the resumed session");
        Assert.Single(records.Take(promptIndex), IsModeEvent);
        Assert.Equal(["plan"], ModeEvents(SessionStore.PathFor(SessionFolder, id)));
    }

    [Fact]
    public void TypedResume_RestoresRecordedMode_IgnoringLaunchMode()
    {
        string olderId = SeedSession("plan");
        string olderPath = SessionStore.PathFor(SessionFolder, olderId);
        int linesBefore = File.ReadAllLines(olderPath).Length;

        var result = Run(["--mode", "edit"], "/resume", "hi");

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Contains($"Resumed session {olderId} (", result.Stdout);
        Assert.Contains("mode 'plan')", result.Stdout);
        Assert.DoesNotContain("<cn-context kind=\"mode\">", FirstRequestUserText());

        var lines = File.ReadAllLines(olderPath);
        Assert.True(lines.Length > linesBefore, "the prompt was not appended to the resumed session");
        Assert.Contains(lines.Skip(linesBefore), l =>
        {
            var e = JsonDocument.Parse(l).RootElement;
            return e.GetProperty("t").GetString() == "msg" && e.GetRawText().Contains("\"hi\"");
        });
        Assert.Equal(["plan"], ModeEvents(olderPath));
    }

    [Fact]
    public void TypedResume_UnknownId_ReportsErrorAndStaysOnCurrentSession()
    {
        string olderId = SeedSession("plan");
        string olderPath = SessionStore.PathFor(SessionFolder, olderId);
        int linesBefore = File.ReadAllLines(olderPath).Length;
        string unknownId = Guid.CreateVersion7().ToString();

        var result = Run([], $"/resume {unknownId}", "hi");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains($"session not found: {unknownId}", result.Stderr);
        Assert.DoesNotContain("Resumed session", result.Stdout);
        Assert.StartsWith(AgentMode.Ask.ContextBlock(), FirstRequestUserText());

        Assert.Equal(linesBefore, File.ReadAllLines(olderPath).Length);
        string? current = SessionStore.FindLatest(SessionFolder, excludeId: olderId);
        Assert.NotNull(current);
        Assert.Equal(["ask"], ModeEvents(current!));
    }

    [Fact]
    public void Eof_Immediately_PrintsBannerAndExitsZero()
    {
        var result = Run([]);

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Contains("CodeNinja initialized for repository", result.Stdout);
        Assert.Contains("CodeNinja interactive session started", result.Stdout);
        Assert.Empty(_client.RequestsReceived);
    }

    [Fact]
    public void NoTerminalOverride_RedirectedStdout_SkipsRepl()
    {
        // Production behavior: without a terminal override, redirected stdout means no REPL.
        if (!Console.IsOutputRedirected)
        {
            return;
        }

        var result = ProgramHarness.Run([]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("CodeNinja initialized for repository", result.Stdout);
        Assert.DoesNotContain("CodeNinja interactive session started", result.Stdout);
    }

    [Fact]
    public void NoTerminalOverride_RedirectedStdout_Resume_SkipsRepl()
    {
        // Production behavior: without a terminal override, --resume validates and binds, then skips the REPL.
        if (!Console.IsOutputRedirected)
        {
            return;
        }

        string id = SeedSession("ask");

        var result = ProgramHarness.Run(["--resume", id], stateHome: _stateHome);

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Contains($"Resumed session {id}", result.Stdout);
        Assert.DoesNotContain("CodeNinja interactive session started", result.Stdout);
    }

    [Fact]
    public void Harness_RestoresStatics_WhenRunThrows()
    {
        var originalIn = Console.In;
        var originalOut = Console.Out;
        var originalErr = Console.Error;
        var originalRedirect = Program.IsInputRedirectedOverride;
        var originalTerminalFactory = Program.TerminalFactoryOverride;
        var originalClientFactory = Program.ClientFactoryOverride;
        Func<bool> redirect = () => true;
        Func<ITerminal> terminalFactory = () => throw new InvalidOperationException("unused");
        Func<Profile, IChatClient> clientFactory = _ => throw new InvalidOperationException("unused");
        Program.IsInputRedirectedOverride = redirect;
        Program.TerminalFactoryOverride = terminalFactory;
        Program.ClientFactoryOverride = clientFactory;
        try
        {
            // The model factory throws while Main builds the REPL; the CLI's handler may surface it as an exit code
            // rather than let it propagate, so accept either outcome.
            ProgramHarness.Result? result = null;
            var ex = Record.Exception(() =>
                result = ProgramHarness.Run([], ["hi"], _ => throw new InvalidOperationException("model unavailable")));
            Assert.True(ex != null || result!.ExitCode != 0, "the failing run was expected to fail");

            Assert.Same(redirect, Program.IsInputRedirectedOverride);
            Assert.Same(terminalFactory, Program.TerminalFactoryOverride);
            Assert.Same(clientFactory, Program.ClientFactoryOverride);
            Assert.Same(originalIn, Console.In);
            Assert.Same(originalOut, Console.Out);
            Assert.Same(originalErr, Console.Error);
            Assert.Equal(_stateHome, Environment.GetEnvironmentVariable("XDG_STATE_HOME"));
        }
        finally
        {
            Program.IsInputRedirectedOverride = originalRedirect;
            Program.TerminalFactoryOverride = originalTerminalFactory;
            Program.ClientFactoryOverride = originalClientFactory;
        }
    }
}
