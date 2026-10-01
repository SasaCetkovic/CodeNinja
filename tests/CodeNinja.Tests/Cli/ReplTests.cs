using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Cli;

public sealed class ReplTests : IDisposable
{
    private readonly string _projectRoot = Directory.CreateTempSubdirectory("cn-repl-project-").FullName;
    private readonly string _sessionFolder = Path.Combine(Path.GetTempPath(), "cn-repl-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Directory.Delete(_projectRoot, recursive: true);
        if (Directory.Exists(_sessionFolder)) Directory.Delete(_sessionFolder, recursive: true);
    }

    private class MockChatClient : IChatClient
    {
        public int InvocationCount { get; private set; }
        public string LastPrompt { get; private set; } = string.Empty;

        public ChatClientMetadata Metadata { get; } = new("mock", new Uri("https://example.com"), "mock-model");

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            throw new NotImplementedException();
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            InvocationCount++;
            var last = chatMessages.LastOrDefault();
            LastPrompt = last?.Text ?? string.Empty;

            yield return new ChatResponseUpdate
            {
                Contents = [new TextContent($"Echo: {LastPrompt}")],
                Role = ChatRole.Assistant
            };
            await Task.Yield();
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static Settings CreateTestSettings()
    {
        var profiles = new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
        {
            ["test-profile-1"] = new Profile(
                ModelId: "test-model-1",
                Provider: new ProviderSettings("https://p1.example.com", "key1"),
                Protocol: "chat-completions",
                PromptVariant: "glm"
            ),
            ["test-profile-2"] = new Profile(
                ModelId: "test-model-2",
                Provider: new ProviderSettings("https://p2.example.com", "key2"),
                Protocol: "chat-completions",
                PromptVariant: "qwen"
            )
        };

        return new Settings(
            DefaultProfile: "test-profile-1",
            Profiles: profiles
        );
    }

    [Fact]
    public async Task Repl_SlashHelp_PrintsHelpCommands_WithoutSendingToModel()
    {
        // Scenario 7: /help command
        string input = "/help\n/exit\n";
        using var inReader = new StringReader(input);
        using var outWriter = new StringWriter();
        using var errWriter = new StringWriter();

        var terminal = new ConsoleTerminal(inReader, outWriter, errWriter);
        var settings = CreateTestSettings();
        var client = new MockChatClient();

        using var repl = new Repl(_projectRoot, settings, settings.Profiles!["test-profile-1"], terminal, p => client, sessionFolder: _sessionFolder);
        int exitCode = await repl.RunAsync();

        Assert.Equal(0, exitCode);
        Assert.Equal(0, client.InvocationCount); // No request sent to model (AC)

        string output = outWriter.ToString();
        Assert.Contains("/profile", output);
        Assert.Contains("/reasoning", output);
        Assert.Contains("/help", output);
        Assert.Contains("/exit", output);
    }

    [Fact]
    public async Task Repl_UnknownSlashCommand_PrintsHelp_WithoutSendingToModel()
    {
        // Scenario 8: Unknown slash command
        string input = "/foobar\n/exit\n";
        using var inReader = new StringReader(input);
        using var outWriter = new StringWriter();
        using var errWriter = new StringWriter();

        var terminal = new ConsoleTerminal(inReader, outWriter, errWriter);
        var settings = CreateTestSettings();
        var client = new MockChatClient();

        using var repl = new Repl(_projectRoot, settings, settings.Profiles!["test-profile-1"], terminal, p => client, sessionFolder: _sessionFolder);
        int exitCode = await repl.RunAsync();

        Assert.Equal(0, exitCode);
        Assert.Equal(0, client.InvocationCount); // No request sent to model (AC)

        string output = outWriter.ToString();
        Assert.Contains("Unknown command: /foobar", output);
        Assert.Contains("Available commands:", output);
    }

    [Fact]
    public async Task Repl_SlashProfile_ValidProfile_SwitchesActiveProfile()
    {
        // Scenario 4: Valid /profile switch
        string input = "/profile test-profile-2\n/exit\n";
        using var inReader = new StringReader(input);
        using var outWriter = new StringWriter();
        using var errWriter = new StringWriter();

        var terminal = new ConsoleTerminal(inReader, outWriter, errWriter);
        var settings = CreateTestSettings();
        var client = new MockChatClient();

        using var repl = new Repl(_projectRoot, settings, settings.Profiles!["test-profile-1"], terminal, p => client, sessionFolder: _sessionFolder);
        int exitCode = await repl.RunAsync();

        Assert.Equal(0, exitCode);
        Assert.Equal("test-model-2", repl.CurrentProfile.ModelId);

        string output = outWriter.ToString();
        Assert.Contains("Switched to profile 'test-profile-2' for the next turn", output);
    }

    [Fact]
    public async Task Repl_SlashProfile_MultiWordProfileName_SwitchesActiveProfile()
    {
        var settings = CreateTestSettings();
        var profiles = new Dictionary<string, Profile>(settings.Profiles!, StringComparer.OrdinalIgnoreCase)
        {
            ["Kimi K3"] = new Profile(
                ModelId: "kimi-k3",
                Provider: new ProviderSettings("https://kimi.example.com", "key3"),
                Protocol: "chat-completions",
                PromptVariant: "kimi"
            )
        };
        var settingsWithKimi = settings with { Profiles = profiles };

        string input = "/profile Kimi K3\n/exit\n";
        using var inReader = new StringReader(input);
        using var outWriter = new StringWriter();
        using var errWriter = new StringWriter();

        var terminal = new ConsoleTerminal(inReader, outWriter, errWriter);
        var client = new MockChatClient();

        using var repl = new Repl(_projectRoot, settingsWithKimi, settingsWithKimi.Profiles!["test-profile-1"], terminal, p => client, sessionFolder: _sessionFolder);
        int exitCode = await repl.RunAsync();

        Assert.Equal(0, exitCode);
        Assert.Equal("kimi-k3", repl.CurrentProfile.ModelId);
        Assert.Contains("Switched to profile 'Kimi K3' for the next turn", outWriter.ToString());
    }

    [Fact]
    public async Task Repl_SlashProfile_InvalidProfile_PrintsErrorAndAvailableProfiles()
    {
        // Scenario 5: Invalid /profile
        string input = "/profile nonexistent-profile\n/exit\n";
        using var inReader = new StringReader(input);
        using var outWriter = new StringWriter();
        using var errWriter = new StringWriter();

        var terminal = new ConsoleTerminal(inReader, outWriter, errWriter);
        var settings = CreateTestSettings();
        var client = new MockChatClient();

        using var repl = new Repl(_projectRoot, settings, settings.Profiles!["test-profile-1"], terminal, p => client, sessionFolder: _sessionFolder);
        int exitCode = await repl.RunAsync();

        Assert.Equal(0, exitCode);
        // Profile remains unchanged
        Assert.Equal("test-model-1", repl.CurrentProfile.ModelId);

        string errOutput = errWriter.ToString();
        Assert.Contains("nonexistent-profile", errOutput);

        string output = outWriter.ToString();
        Assert.Contains("Available profiles:", output);
        Assert.Contains("test-profile-1", output);
        Assert.Contains("test-profile-2", output);
    }

    [Fact]
    public async Task Repl_SlashReasoning_TogglesVisibility()
    {
        // Scenario 6: /reasoning on and off
        string input = "/reasoning off\n/reasoning on\n/reasoning invalid\n/exit\n";
        using var inReader = new StringReader(input);
        using var outWriter = new StringWriter();
        using var errWriter = new StringWriter();

        var terminal = new ConsoleTerminal(inReader, outWriter, errWriter);
        var settings = CreateTestSettings();
        var client = new MockChatClient();

        using var repl = new Repl(_projectRoot, settings, settings.Profiles!["test-profile-1"], terminal, p => client, sessionFolder: _sessionFolder);
        int exitCode = await repl.RunAsync();

        Assert.Equal(0, exitCode);
        string output = outWriter.ToString();
        Assert.Contains("Reasoning display turned OFF", output);
        Assert.Contains("Reasoning display turned ON", output);
        Assert.Contains("Usage: /reasoning on|off", output);
    }

    [Fact]
    public async Task Repl_SessionExit_OnCtrlD_Or_ExitCommand()
    {
        // Scenario 9: /exit and Ctrl+D (EOF)
        // 1. /exit command
        {
            using var inReader = new StringReader("/exit\n");
            using var outWriter = new StringWriter();
            var terminal = new ConsoleTerminal(inReader, outWriter);
            var settings = CreateTestSettings();
            using var repl = new Repl(_projectRoot, settings, settings.Profiles!["test-profile-1"], terminal, p => new MockChatClient(), sessionFolder: _sessionFolder);

            int exitCode = await repl.RunAsync();
            Assert.Equal(0, exitCode);
        }

        // 2. Ctrl+D (empty reader returns null)
        {
            using var inReader = new StringReader("");
            using var outWriter = new StringWriter();
            var terminal = new ConsoleTerminal(inReader, outWriter);
            var settings = CreateTestSettings();
            using var repl = new Repl(_projectRoot, settings, settings.Profiles!["test-profile-1"], terminal, p => new MockChatClient(), sessionFolder: _sessionFolder);

            int exitCode = await repl.RunAsync();
            Assert.Equal(0, exitCode);
        }
    }

    [Fact]
    public async Task Repl_UserPrompt_DispatchesToTurnLoopAndStreamsAnswer()
    {
        string input = "What is this repo about?\n/exit\n";
        using var inReader = new StringReader(input);
        using var outWriter = new StringWriter();
        using var errWriter = new StringWriter();

        var terminal = new ConsoleTerminal(inReader, outWriter, errWriter);
        var settings = CreateTestSettings();
        var client = new MockChatClient();

        using var repl = new Repl(_projectRoot, settings, settings.Profiles!["test-profile-1"], terminal, p => client, sessionFolder: _sessionFolder);
        int exitCode = await repl.RunAsync();

        Assert.Equal(0, exitCode);
        Assert.Equal(1, client.InvocationCount);
        // A fresh session announces its launch mode on the first prompt.
        string sent = AgentMode.Ask.ContextBlock() + "\nWhat is this repo about?";
        Assert.Equal(sent, client.LastPrompt);

        string output = outWriter.ToString();
        Assert.Contains("Echo: " + sent, output);

        // Verify transcript updated with exchange units
        Assert.Equal(2, repl.Session.Transcript.Count);
        Assert.Equal(sent, repl.Session.Transcript[0].Text);
        Assert.Equal("Echo: " + sent, repl.Session.Transcript[1].Text);
    }
}
