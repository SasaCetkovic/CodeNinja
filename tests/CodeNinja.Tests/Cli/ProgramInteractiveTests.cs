using CodeNinja.Config;
using CodeNinja.Tests.Contracts;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// End-to-end Program tests of the interactive wiring (DW-7): <c>--mode</c> on a fresh launch and on <c>--resume</c>,
/// driven through <see cref="ProgramHarness"/>'s virtual terminal.
/// </summary>
[Collection("SequentialCli")]
public sealed class ProgramInteractiveTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cn-cli-interactive-" + Guid.NewGuid().ToString("N"));
    private readonly string _projectRoot;
    private readonly string _stateHome;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");

    public ProgramInteractiveTests()
    {
        _projectRoot = Path.Combine(_root, "project");
        _stateHome = Path.Combine(_root, "state");
        Directory.CreateDirectory(Path.Combine(_projectRoot, ".codeninja"));
        File.WriteAllText(Path.Combine(_projectRoot, ".codeninja", "settings.json"), """
        {
            "defaultProfile": "t",
            "providers": {
                "t": {"endpoint": "https://t.example.com", "apiKey": "k"}
            },
            "profiles": [
                {"name": "t", "type": "main", "provider": "t", "model": "tm"}
            ]
        }
        """);
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _projectRoot);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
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

    /// <summary>Runs Main on <paramref name="typedLines"/> (one-shot when there are none) with a client that answers <c>ok</c>.</summary>
    private async Task<(ProgramHarness.Result Result, ScriptedChatClient Client)> RunAsync(string[] args, params string[] typedLines)
    {
        var client = new ScriptedChatClient { OnGetStreamingResponse = (_, _) => TextStream("ok") };
        var result = await ProgramHarness.RunAsync(args, typedLines.Length > 0 ? typedLines : null, _ => client, stateHome: _stateHome);
        Assert.True(result.ExitCode == 0, result.Stderr);
        return (result, client);
    }

    private static string FirstRequestUserText(ScriptedChatClient client)
    {
        Assert.NotEmpty(client.RequestsReceived);
        return client.RequestsReceived[0].Last(m => m.Role == ChatRole.User).Text;
    }

    private static string[] ModeEvents(string path) =>
        SessionFiles.Events(path, "mode").Select(e => e.GetProperty("mode").GetString()!).ToArray();

    // A fresh session shows its mode in the prompt, announces it to the model in the first message and records it.
    [Theory]
    [InlineData(AgentMode.Ask)]
    [InlineData(AgentMode.Plan, "--mode", "plan")]
    public async Task Fresh_StartsInAskOrTheModeGiven_PromptContextBlockAndModeEvent(AgentMode mode, params string[] args)
    {
        string name = mode.ToString().ToLowerInvariant();

        var (result, client) = await RunAsync(args, "hi");

        Assert.Contains($"\n{name}> ", result.Stdout);
        string shell = OperatingSystem.IsWindows() ? PowerShellTool.Name : BashTool.Name;
        Assert.StartsWith(mode.ContextBlock(shell), FirstRequestUserText(client));
        Assert.Equal([name], ModeEvents(SessionFiles.Single(SessionFolder)));
    }

    // Without --mode, the resumed session goes on in its recorded mode, announced already, so no new block or event;
    // with one, the override is sent and recorded.
    [Theory]
    [InlineData("plan", null)]
    [InlineData("ask", "edit")]
    public async Task Resume_RestoresTheRecordedMode_AndModeOverridesAndRecordsANewEvent(string recorded, string? mode)
    {
        await RunAsync(["-p", "earlier", "--mode", recorded]);
        string path = SessionFiles.Single(SessionFolder);
        string id = SessionFiles.IdOf(path);

        var (result, client) = await RunAsync(["--resume", id, .. mode is null ? Array.Empty<string>() : ["--mode", mode]], "hi");

        Assert.Contains(id, result.Stdout);
        Assert.Contains($"\n{mode ?? recorded}> ", result.Stdout);
        string userText = FirstRequestUserText(client);
        Assert.EndsWith("hi", userText);
        if (mode is null) Assert.DoesNotContain("<cn-context kind=\"mode\">", userText);
        else Assert.StartsWith(Enum.Parse<AgentMode>(mode, ignoreCase: true).ContextBlock(), userText);
        string[] events = mode is null ? [recorded] : [recorded, mode];
        Assert.Equal(events, ModeEvents(path));
        // The prompt went to the resumed session's file; no other session was started.
        Assert.Equal(path, SessionFiles.Single(SessionFolder));
        Assert.EndsWith("hi", SessionFiles.Transcript(path).Last(m => m.Role == ChatRole.User).Text);
        Assert.Contains($"Session {id}. Resume with: codeninja --resume {id}", result.Stdout);
    }

    [Fact]
    public async Task Resume_DisplaysPreviewBetweenLogoAndBanner_ThenDetails_RestoresHistory_AndOutputsSessionIdOnExit()
    {
        var firstClient = new ScriptedChatClient
        {
            OnGetStreamingResponse = (messages, _) =>
            {
                string prompt = messages.Last(m => m.Role == ChatRole.User).Text;
                return TextStream(prompt.EndsWith("second prompt", StringComparison.Ordinal)
                    ? "Line one of last answer.\nLine two of last answer."
                    : "First answer.");
            }
        };
        var first = await ProgramHarness.RunAsync([], ["first prompt", "second prompt", "/exit"], _ => firstClient, stateHome: _stateHome);
        Assert.True(first.ExitCode == 0, first.Stderr);
        string path = SessionFiles.Single(SessionFolder);
        string id = SessionFiles.IdOf(path);
        Assert.Contains($"Session {id}. Resume with: codeninja --resume {id}", first.Stdout);

        var up = new ConsoleKeyInfo('\0', ConsoleKey.UpArrow, false, false, false);
        var enter = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);
        var keys = new Queue<ConsoleKeyInfo>(
            new object[] { up, up, enter, "/exit", enter }.SelectMany(k => k switch
            {
                string text => text.Select(c => new ConsoleKeyInfo(c, 0, false, false, false)),
                ConsoleKeyInfo key => [key],
                _ => throw new ArgumentException("key")
            }));

        var secondClient = new ScriptedChatClient { OnGetStreamingResponse = (_, _) => TextStream("Replayed answer.") };
        var resumed = await ProgramHarness.RunAsync(["--resume", id], clientFactory: _ => secondClient, stateHome: _stateHome,
            readKey: () => keys.Count > 0 ? keys.Dequeue() : throw new InvalidOperationException("stdin closed"));

        Assert.True(resumed.ExitCode == 0, resumed.Stderr);
        int logoAt = resumed.Stdout.IndexOf("___/", StringComparison.Ordinal);
        int promptPreviewAt = resumed.Stdout.IndexOf("> second prompt", StringComparison.Ordinal);
        int lastOutputAt = resumed.Stdout.IndexOf("Line one of last answer.", StringComparison.Ordinal);
        int bannerAt = resumed.Stdout.IndexOf("interactive session started", StringComparison.Ordinal);
        int statusAt = resumed.Stdout.IndexOf($"Resumed session {id} (4 messages, profile 't', mode 'ask').", StringComparison.Ordinal);
        int firstAskAt = resumed.Stdout.IndexOf("ask> ", StringComparison.Ordinal);
        Assert.True(logoAt >= 0 && logoAt < promptPreviewAt && promptPreviewAt < lastOutputAt &&
                    lastOutputAt < bannerAt && bannerAt < statusAt && statusAt < firstAskAt, resumed.Stdout);
        Assert.Contains("Line two of last answer.", resumed.Stdout);

        // Up, Up recalled the first prompt from the resumed session and sent it.
        Assert.Single(secondClient.RequestsReceived);
        Assert.Equal("first prompt", secondClient.RequestsReceived[0].Last(m => m.Role == ChatRole.User).Text);
        Assert.Contains($"Session {id}. Resume with: codeninja --resume {id}", resumed.Stdout);
    }
}
