using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Session;
using CodeNinja.Tests.Config;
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

        await using var repl = await Repl.CreateAsync(_projectRoot, settings, settings.Profiles!["test-profile-1"], terminal, new ReplOptions { ClientFactory = p => client, SessionFolder = _sessionFolder });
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

        await using var repl = await Repl.CreateAsync(_projectRoot, settings, settings.Profiles!["test-profile-1"], terminal, new ReplOptions { ClientFactory = p => client, SessionFolder = _sessionFolder });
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

        await using var repl = await Repl.CreateAsync(_projectRoot, settings, settings.Profiles!["test-profile-1"], terminal, new ReplOptions { ClientFactory = p => client, SessionFolder = _sessionFolder });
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

        await using var repl = await Repl.CreateAsync(_projectRoot, settingsWithKimi, settingsWithKimi.Profiles!["test-profile-1"], terminal, new ReplOptions { ClientFactory = p => client, SessionFolder = _sessionFolder });
        int exitCode = await repl.RunAsync();

        Assert.Equal(0, exitCode);
        Assert.Equal("kimi-k3", repl.CurrentProfile.ModelId);
        Assert.Contains("Switched to profile 'Kimi K3' for the next turn", outWriter.ToString());
    }

    // DW-148: a name typed in a different case than the settings key switches to that key, and the switch line prints
    // the stored key, like the bare /profile reply, rather than the typed text.
    [Fact]
    public async Task Repl_SlashProfile_MixedCaseName_PrintsStoredSettingsKey()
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

        using var inReader = new StringReader("/profile kimi k3\n/profile\n/exit\n");
        using var outWriter = new StringWriter();
        using var errWriter = new StringWriter();
        var terminal = new ConsoleTerminal(inReader, outWriter, errWriter);
        var client = new MockChatClient();

        await using var repl = await Repl.CreateAsync(_projectRoot, settingsWithKimi, settingsWithKimi.Profiles!["test-profile-1"], terminal, new ReplOptions { ClientFactory = p => client, SessionFolder = _sessionFolder });
        int exitCode = await repl.RunAsync();

        Assert.Equal(0, exitCode);
        string output = outWriter.ToString();
        string[] stdout = Lines(output);
        // A prompt ("> ") precedes a reply on the same line, so each expected line is matched as a line suffix.
        Assert.Contains(stdout, line => line.EndsWith("Switched to profile 'Kimi K3' for the next turn.", StringComparison.Ordinal));
        Assert.Contains(stdout, line => line.EndsWith("Current profile: Kimi K3 (kimi-k3)", StringComparison.Ordinal));
        Assert.DoesNotContain("Switched to profile 'kimi k3'", output, StringComparison.Ordinal);
        Assert.Equal("Kimi K3", repl.CurrentProfileName);
        Assert.Equal("kimi-k3", repl.CurrentProfile.ModelId);
    }

    // Splits captured terminal output into lines without their line terminators.
    private static string[] Lines(string output) =>
        output.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();

    // The test settings plus a "Kimi K3" profile (model kimi-k3) whose provider API key is apiKey.
    private static Settings CreateSettingsWithKimi(string apiKey)
    {
        var settings = CreateTestSettings();
        var profiles = new Dictionary<string, Profile>(settings.Profiles!, StringComparer.OrdinalIgnoreCase)
        {
            ["Kimi K3"] = new Profile(
                ModelId: "kimi-k3",
                Provider: new ProviderSettings("https://kimi.example.com", apiKey),
                Protocol: "chat-completions",
                PromptVariant: "kimi"
            )
        };
        return settings with { Profiles = profiles };
    }

    // DW-152: a failed switch to a name typed in a different case than the settings key names the stored key, both in
    // the failure line and in the unset-variable text; an unknown name still prints the typed text.
    [Fact]
    public async Task Repl_SlashProfile_MixedCaseName_UnsetKeyVariable_FailureNamesStoredSettingsKey()
    {
        string unsetVar = "DW152_UNSET_" + Guid.NewGuid().ToString("N");
        var settings = CreateSettingsWithKimi("${" + unsetVar + "}");

        using var inReader = new StringReader("/profile kimi k3\n/profile NoSuch\n/exit\n");
        using var outWriter = new StringWriter();
        using var errWriter = new StringWriter();
        var terminal = new ConsoleTerminal(inReader, outWriter, errWriter);
        var client = new MockChatClient();

        await using var repl = await Repl.CreateAsync(_projectRoot, settings, settings.Profiles!["test-profile-1"], terminal, new ReplOptions { ClientFactory = p => client, SessionFolder = _sessionFolder });
        int exitCode = await repl.RunAsync();

        Assert.Equal(0, exitCode);
        string errors = errWriter.ToString();
        string[] stderr = Lines(errors);
        Assert.Contains($"Cannot switch to profile 'Kimi K3': Environment variable '{unsetVar}' referenced in profile 'Kimi K3' is not set.", stderr);
        Assert.Contains("Cannot switch to profile 'NoSuch': Profile 'NoSuch' not found in settings.", stderr);
        Assert.DoesNotContain("'kimi k3'", errors, StringComparison.Ordinal);
        string output = outWriter.ToString();
        string[] stdout = Lines(output);
        // A prompt ("> ") precedes a reply on the same line, so each expected line is matched as a line suffix.
        Assert.Contains(stdout, line => line.EndsWith("Available profiles:", StringComparison.Ordinal));
        Assert.Contains(stdout, line => line.EndsWith("  - Kimi K3", StringComparison.Ordinal));
        Assert.DoesNotContain("Switched", output, StringComparison.Ordinal);
        Assert.Equal("test-profile-1", repl.CurrentProfileName);
        Assert.Equal("test-model-1", repl.CurrentProfile.ModelId);
    }

    // DW-152: a client factory failure for a name typed in a different case names the stored settings key.
    [Fact]
    public async Task Repl_SlashProfile_MixedCaseName_FactoryThrows_FailureNamesStoredSettingsKey()
    {
        var settings = CreateSettingsWithKimi("key3");

        using var inReader = new StringReader("/profile kimi k3\n/exit\n");
        using var outWriter = new StringWriter();
        using var errWriter = new StringWriter();
        var terminal = new ConsoleTerminal(inReader, outWriter, errWriter);
        var client = new MockChatClient();

        await using var repl = await Repl.CreateAsync(_projectRoot, settings, settings.Profiles!["test-profile-1"], terminal,
            new ReplOptions { ClientFactory = p => p.ModelId == "kimi-k3" ? throw new InvalidOperationException("factory boom") : client,
            SessionFolder = _sessionFolder });
        int exitCode = await repl.RunAsync();

        Assert.Equal(0, exitCode);
        Assert.Contains("Cannot switch to profile 'Kimi K3': factory boom", Lines(errWriter.ToString()));
        Assert.DoesNotContain("Switched", outWriter.ToString(), StringComparison.Ordinal);
        Assert.Equal("test-profile-1", repl.CurrentProfileName);
        Assert.Equal("test-model-1", repl.CurrentProfile.ModelId);
    }

    // DW-153: a startup profile name typed in a different case than the settings key is stored as that key, so the
    // bare /profile reply and the session header name the key.
    [Fact]
    public async Task Repl_StartupProfileName_MixedCase_StoresSettingsKey()
    {
        var settings = CreateSettingsWithKimi("key3");

        using var inReader = new StringReader("hello\n/profile\n/exit\n");
        using var outWriter = new StringWriter();
        using var errWriter = new StringWriter();
        var terminal = new ConsoleTerminal(inReader, outWriter, errWriter);
        var client = new MockChatClient();

        string path;
        await using (var repl = await Repl.CreateAsync(_projectRoot, settings, settings.Profiles!["Kimi K3"], terminal, new ReplOptions { ClientFactory = p => client,
            SessionFolder = _sessionFolder, ProfileName = "kimi k3" }))
        {
            Assert.Equal(0, await repl.RunAsync());
            path = repl.SessionFilePath;

            string output = outWriter.ToString();
            Assert.Contains(Lines(output), line => line.EndsWith("Current profile: Kimi K3 (kimi-k3)", StringComparison.Ordinal));
            Assert.DoesNotContain("Current profile: kimi k3", output, StringComparison.Ordinal);
            Assert.Equal("Kimi K3", repl.CurrentProfileName);
        }

        var (store, loaded) = SessionStore.Open(path);
        using (store) Assert.Equal("Kimi K3", loaded.Header.Profile);
    }

    // DW-144: the banner, the bare /profile reply and the switch line label the model id and profile name; the stored
    // name and id stay unchanged.
    [Fact]
    public async Task Repl_ProfileText_LabelsModelIdAndProfileName()
    {
        const string first = "p\u001b\u202e";
        const string second = "q\u0007";
        var settings = CreateTestSettings();
        settings.Profiles![first] = new Profile(
            ModelId: "m\u001bid",
            Provider: new ProviderSettings("https://p.example.com", "key-p"),
            Protocol: "chat-completions",
            PromptVariant: "glm");
        settings.Profiles[second] = new Profile(
            ModelId: "n\u0007id",
            Provider: new ProviderSettings("https://q.example.com", "key-q"),
            Protocol: "chat-completions",
            PromptVariant: "qwen");

        using var inReader = new StringReader($"/profile\n/profile {second}\n/profile\n/exit\n");
        using var outWriter = new StringWriter();
        using var errWriter = new StringWriter();
        var terminal = new ConsoleTerminal(inReader, outWriter, errWriter);
        var client = new MockChatClient();

        await using var repl = await Repl.CreateAsync(_projectRoot, settings, settings.Profiles[first], terminal, new ReplOptions { ClientFactory = p => client, SessionFolder = _sessionFolder });
        int exitCode = await repl.RunAsync();

        Assert.Equal(0, exitCode);
        string[] stdout = Lines(outWriter.ToString());
        // A prompt ("> ") precedes a reply on the same line, so each expected line is matched as a line suffix.
        foreach (string expected in new[]
        {
            "CodeNinja interactive session started (m_id). Type /help for commands, Ctrl+D or /exit to quit.",
            "Current profile: p__ (m_id)",
            "Switched to profile 'q_' for the next turn.",
            "Current profile: q_ (n_id)",
        })
        {
            Assert.Contains(stdout, line => line.EndsWith(expected, StringComparison.Ordinal));
        }
        foreach (string line in stdout.Concat(Lines(errWriter.ToString())))
            McpSettingsTests.AssertSafeLabelText(line);
        Assert.Equal(second, repl.CurrentProfileName);
        Assert.Equal("n\u0007id", repl.CurrentProfile.ModelId);
    }

    // DW-144: a profile without a model id still prints an empty id in the banner and the bare /profile reply.
    [Fact]
    public async Task Repl_ProfileWithoutModelId_PrintsEmptyModelId()
    {
        var settings = CreateTestSettings();
        settings.Profiles!["nomodel"] = new Profile(
            Provider: new ProviderSettings("https://n.example.com", "key-n"),
            Protocol: "chat-completions",
            PromptVariant: "glm");

        using var inReader = new StringReader("/profile\n/exit\n");
        using var outWriter = new StringWriter();
        using var errWriter = new StringWriter();
        var terminal = new ConsoleTerminal(inReader, outWriter, errWriter);
        var client = new MockChatClient();

        await using var repl = await Repl.CreateAsync(_projectRoot, settings, settings.Profiles["nomodel"], terminal, new ReplOptions { ClientFactory = p => client, SessionFolder = _sessionFolder });
        int exitCode = await repl.RunAsync();

        Assert.Equal(0, exitCode);
        string[] stdout = Lines(outWriter.ToString());
        Assert.Contains(stdout, line => line.EndsWith(
            "CodeNinja interactive session started (). Type /help for commands, Ctrl+D or /exit to quit.", StringComparison.Ordinal));
        Assert.Contains(stdout, line => line.EndsWith("Current profile: nomodel ()", StringComparison.Ordinal));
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

        await using var repl = await Repl.CreateAsync(_projectRoot, settings, settings.Profiles!["test-profile-1"], terminal, new ReplOptions { ClientFactory = p => client, SessionFolder = _sessionFolder });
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

        await using var repl = await Repl.CreateAsync(_projectRoot, settings, settings.Profiles!["test-profile-1"], terminal, new ReplOptions { ClientFactory = p => client, SessionFolder = _sessionFolder });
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
            await using var repl = await Repl.CreateAsync(_projectRoot, settings, settings.Profiles!["test-profile-1"], terminal, new ReplOptions { ClientFactory = p => new MockChatClient(), SessionFolder = _sessionFolder });

            int exitCode = await repl.RunAsync();
            Assert.Equal(0, exitCode);
        }

        // 2. Ctrl+D (empty reader returns null)
        {
            using var inReader = new StringReader("");
            using var outWriter = new StringWriter();
            var terminal = new ConsoleTerminal(inReader, outWriter);
            var settings = CreateTestSettings();
            await using var repl = await Repl.CreateAsync(_projectRoot, settings, settings.Profiles!["test-profile-1"], terminal, new ReplOptions { ClientFactory = p => new MockChatClient(), SessionFolder = _sessionFolder });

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

        await using var repl = await Repl.CreateAsync(_projectRoot, settings, settings.Profiles!["test-profile-1"], terminal, new ReplOptions { ClientFactory = p => client, SessionFolder = _sessionFolder });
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
