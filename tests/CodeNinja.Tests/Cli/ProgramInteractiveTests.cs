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
        Assert.StartsWith(mode.ContextBlock(), FirstRequestUserText(client));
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
    }
}
