using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Prompts;
using CodeNinja.Tests.Providers.ChatGpt;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The built-in <c>chatgpt/gpt-6.1-sol</c> profile through <see cref="Program.Main"/> (Story 14.3): its listing, its
/// <c>openai</c> prompt, and the sign-in check at session start, resume and <c>/profile</c>. Every run isolates
/// <c>HOME</c>, <c>XDG_CONFIG_HOME</c>, <c>XDG_STATE_HOME</c> and <c>CODEX_HOME</c> to one temporary user root, so the
/// developer's state and <c>~/.codex</c> folders are never read. The provider is a fake client: no request leaves the
/// process, and no OpenAI host is ever named in a request.
/// </summary>
[Collection("SequentialCli")]
public sealed class ChatGptProfileCliTests : IDisposable
{
    private const string ProfileName = "chatgpt/gpt-6.1-sol";
    private const string NotSignedIn = "not signed in to ChatGPT; run codeninja login chatgpt";

    private readonly string _root = Directory.CreateTempSubdirectory("cn-chatgpt-profile-").FullName;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private readonly SeededSecrets _secrets = new();
    private readonly List<(string Model, string System)> _requests = [];

    private string Project => Path.Combine(_root, "project");
    private string UserRoot => Path.Combine(_root, "user");
    private string StateHome => Path.Combine(UserRoot, "state");
    private string AuthFile => Path.Combine(StateHome, "codeninja", "auth.json");
    private string CodexHome => Path.Combine(UserRoot, "home", ".codex");
    private string CodexAuthFile => Path.Combine(CodexHome, "auth.json");
    private string Marker => Path.Combine(_root, "mcp-started");
    private string SessionFolder => SessionPaths.GetSessionFolder(Project, StateHome);

    public ChatGptProfileCliTests()
    {
        Directory.CreateDirectory(Path.Combine(Project, ".codeninja"));
        WriteSettings();
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Project);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        Directory.Delete(_root, recursive: true);
    }

    /// <summary>
    /// Project settings with a key-signed <c>mock</c> profile and a stdio MCP server whose start leaves
    /// <see cref="Marker"/> behind. The ChatGPT profile is the built-in one unless <paramref name="extraProfiles"/>
    /// adds more.
    /// </summary>
    private void WriteSettings(string? defaultProfile = null, Dictionary<string, object>? extraProfiles = null)
    {
        var profiles = new Dictionary<string, object>
        {
            ["mock"] = new
            {
                modelId = "mock-model",
                provider = new { endpoint = "https://mock.example.com", apiKey = "mock-key" },
                promptVariant = "glm"
            }
        };
        foreach (var (name, profile) in extraProfiles ?? []) profiles[name] = profile;
        var settings = new Dictionary<string, object>
        {
            ["profiles"] = profiles,
            ["mcp"] = new
            {
                connectTimeout = 5,
                servers = new { marker = new { type = "stdio", command = "/bin/sh", args = new[] { "-c", $"touch '{Marker}'" } } }
            }
        };
        if (defaultProfile != null) settings["defaultProfile"] = defaultProfile;
        File.WriteAllText(Path.Combine(Project, ".codeninja", "settings.json"), JsonSerializer.Serialize(settings));
    }

    private async Task<ProgramHarness.Result> RunAsync(string[] args, IReadOnlyList<string>? typedLines = null) =>
        await ProgramHarness.RunAsync(args, typedLines, profile => new CapturingClient(profile.ModelId ?? "", _requests), userRoot: UserRoot);

    /// <summary>The default sign-in runs on the real clock, so seeded expiries are relative to now.</summary>
    private void SeedOwn(bool expired = false) =>
        _secrets.WriteOwn(AuthFile, DateTimeOffset.UtcNow.AddHours(expired ? -2 : 2));

    private void SeedCodex(bool expired = false) =>
        _secrets.WriteCodex(CodexHome, DateTimeOffset.UtcNow.AddHours(expired ? -2 : 2));

    private string[] SessionFiles() =>
        Directory.Exists(SessionFolder) ? Directory.GetFiles(SessionFolder, "*", SearchOption.AllDirectories) : [];

    private static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private void AssertNoSecretIn(params string[] texts)
    {
        foreach (string secret in _secrets.All)
        {
            Assert.All(texts, text => Assert.DoesNotContain(secret, text));
        }
    }

    /// <summary>Records the model and the system message of every request and answers <c>ok</c>.</summary>
    private sealed class CapturingClient(string model, List<(string Model, string System)> requests) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            lock (requests) requests.Add((model, messages.First(m => m.Role == ChatRole.System).Text));
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    // ---- Listing ----

    [Theory]
    [InlineData("profiles")]
    [InlineData("--list-profiles")]
    public async Task Listing_FreshInstall_ShowsTheChatGptProfile_AndReadsNoCredentials(string command)
    {
        // A corrupt credentials file and a keyring-backed Codex folder: reading either would print a warning or fail.
        Directory.CreateDirectory(Path.GetDirectoryName(AuthFile)!);
        File.WriteAllText(AuthFile, "{ not json");
        Directory.CreateDirectory(CodexHome);
        File.WriteAllText(Path.Combine(CodexHome, "config.toml"), "cli_auth_credentials_store = \"keyring\"\n");

        var result = await RunAsync([command]);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("", result.Stderr);
        string[] lines = result.Stdout.Split('\n');
        int start = Array.IndexOf(lines, "  - chatgpt/gpt-6.1-sol:");
        Assert.True(start >= 0, result.Stdout);
        int end = start + 1;
        while (end < lines.Length && lines[end].StartsWith("      ", StringComparison.Ordinal)) end++;
        Assert.Equal(
            [
                "  - chatgpt/gpt-6.1-sol:",
                "      Model ID: gpt-6.1-sol",
                "      Provider Endpoint: https://chatgpt.com/backend-api/codex",
                "      Provider Auth: chatgpt",
                "      Needs: codeninja login chatgpt",
                "      Protocol: responses",
                "      Reasoning Effort: high",
                "      Prompt Variant: openai",
                "      Edit Format: searchReplace",
                "      Context Window: 272000",
                "      Loop Limit: 3"
            ],
            lines[start..end]);

        // Only the ChatGPT profile needs the sign-in; every built-in profile prints Loop Limit: 3 (Story 13.1).
        Assert.Single(lines, l => l.Contains("Needs:", StringComparison.Ordinal));
        foreach (string name in BuiltInProfiles.StartCandidates)
        {
            int header = Array.IndexOf(lines, $"  - {name}:");
            Assert.True(header >= 0, result.Stdout);
            Assert.Contains("      Loop Limit: 3", lines.Skip(header + 1).TakeWhile(l => l.StartsWith("      ", StringComparison.Ordinal)));
        }
        // The settings-only mock profile sets none.
        Assert.Equal(BuiltInProfiles.StartCandidates.Count, lines.Count(l => l.Contains("Loop Limit:", StringComparison.Ordinal)));
        Assert.Equal("{ not json", File.ReadAllText(AuthFile));
        Assert.Empty(_requests);
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task Listing_SettingsProfiles_PrintLoopLimitWhenSet_AndNeedsForEveryChatGptAuthProfile()
    {
        WriteSettings(extraProfiles: new()
        {
            ["limited"] = new { modelId = "limited-model", provider = new { endpoint = "https://e.test/v1", apiKey = "k" }, loopLimit = 5 },
            ["sub"] = new { modelId = "gpt-fixture", protocol = "responses", provider = new { auth = "chatgpt" } }
        });

        var result = await RunAsync(["profiles"]);

        Assert.Equal(0, result.ExitCode);
        string[] lines = result.Stdout.Split('\n');
        string[] Block(string header)
        {
            int start = Array.IndexOf(lines, header);
            Assert.True(start >= 0, result.Stdout);
            int end = start + 1;
            while (end < lines.Length && lines[end].StartsWith("      ", StringComparison.Ordinal)) end++;
            return lines[start..end];
        }

        string[] limited = Block("  - limited:");
        Assert.Contains("      Loop Limit: 5", limited);
        Assert.DoesNotContain(limited, l => l.Contains("Needs:", StringComparison.Ordinal));
        string[] sub = Block("  - sub:");
        Assert.Equal(Array.IndexOf(sub, "      Provider Auth: chatgpt") + 1, Array.IndexOf(sub, "      Needs: codeninja login chatgpt"));
        Assert.DoesNotContain(sub, l => l.Contains("Loop Limit:", StringComparison.Ordinal));
        Assert.DoesNotContain(Block("  - mock:"), l => l.Contains("Loop Limit:", StringComparison.Ordinal) || l.Contains("Needs:", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("\"3\"")]
    [InlineData("true")]
    public async Task BadLoopLimit_IsASettingsError_NamingFileAndKey_WithExitCode2(string value)
    {
        string path = Path.Combine(Project, ".codeninja", "settings.json");
        File.WriteAllText(path, $$"""{ "defaultProfile": "p", "profiles": { "p": { "modelId": "m", "loopLimit": {{value}} } } }""");

        foreach (string[] args in new[] { new[] { "-p", "x" }, ["profiles"] })
        {
            var result = await RunAsync(args);

            Assert.Equal(2, result.ExitCode);
            Assert.Contains($"Error in settings file '{path}'", result.Stderr);
            Assert.Contains("(key 'profiles.p.loopLimit')", result.Stderr);
        }
        Assert.Empty(_requests);
    }

    // ---- The openai prompt ----

    [Fact]
    public async Task PromptListAndShow_ServeOpenAiLikeTheOtherShippedPrompts()
    {
        var list = await RunAsync(["prompt", "list"]);
        Assert.Equal(0, list.ExitCode);
        Assert.Contains("openai    user    unedited\n", list.Stdout);

        var show = await RunAsync(["prompt", "show", "openai"]);
        Assert.Equal(0, show.ExitCode);
        Assert.Equal(new UTF8Encoding(false).GetBytes(PromptVariants.GetVariant("openai")), show.RawStdout);
        Assert.Equal("", show.Stderr);

        string copy = Path.Combine(UserRoot, "config", "codeninja", "prompts", "openai.md");
        File.WriteAllText(copy, "EDITED OPENAI");
        Assert.Equal("EDITED OPENAI", Encoding.UTF8.GetString((await RunAsync(["prompt", "show", "openai"])).RawStdout));
        Assert.Equal(0, (await RunAsync(["prompt", "reset", "openai"])).ExitCode);
        Assert.Equal(PromptVariants.GetVariant("openai"), File.ReadAllText(copy));
    }

    // ---- Session start ----

    public static TheoryData<string[], bool> StartCommands => new()
    {
        { ["--profile", ProfileName, "-p", "x"], false },
        { ["--profile", "CHATGPT/GPT-6.1-SOL", "-p", "x"], false },
        { ["--profile", ProfileName], true },
        { ["-p", "x"], false },
        { [], true }
    };

    [Theory]
    [MemberData(nameof(StartCommands))]
    public async Task Start_WithoutASignIn_Exits2_WithOneLine_BeforeAnyMcpServerOrRequest(string[] args, bool interactive)
    {
        // Without --profile the profile is the settings' defaultProfile.
        if (!args.Contains("--profile")) WriteSettings(defaultProfile: ProfileName);

        var result = await RunAsync(args, interactive ? ["hi"] : null);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal($"Cannot use profile '{ProfileName}': {NotSignedIn}",
            Assert.Single(Lines(result.Stderr), l => l.Contains("ChatGPT", StringComparison.Ordinal)));
        Assert.DoesNotContain("interactive session started", result.Stdout);
        Assert.Empty(_requests);
        Assert.Empty(SessionFiles());
        Assert.False(File.Exists(Marker));
        Assert.False(File.Exists(AuthFile));
        Assert.False(Directory.Exists(CodexHome));
    }

    [Fact]
    public async Task Start_CodexInTheKeyring_Exits2_SayingSo()
    {
        Directory.CreateDirectory(CodexHome);
        File.WriteAllText(Path.Combine(CodexHome, "config.toml"), "cli_auth_credentials_store = \"keyring\"\n");

        var result = await RunAsync(["--profile", ProfileName, "-p", "x"]);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains($"Cannot use profile '{ProfileName}': not signed in to ChatGPT: Codex keeps its sign-in in the OS keyring, " +
            "which CodeNinja doesn't read; run codeninja login chatgpt\n", result.Stderr);
        Assert.Empty(_requests);
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task Start_UnusableCodexFile_Exits2_NamingIt_AndLeavesItAlone()
    {
        SeededSecrets.WriteCodexFile(CodexHome, "{ broken");
        var before = FileSnapshot.Of(CodexAuthFile);

        var result = await RunAsync(["--profile", ProfileName, "-p", "x"]);

        Assert.Equal(2, result.ExitCode);
        string line = Assert.Single(Lines(result.Stderr), l => l.StartsWith("Cannot use profile", StringComparison.Ordinal));
        Assert.StartsWith($"Cannot use profile '{ProfileName}': not signed in to ChatGPT: the Codex CLI sign-in in {CodexAuthFile} is unusable (", line);
        Assert.EndsWith("); run codeninja login chatgpt", line);
        Assert.Empty(_requests);
        Assert.False(File.Exists(Marker));
        before.AssertUnchanged(CodexAuthFile);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Start_ExpiredCodexSignIn_Exits2_NamingLoginAndTheCodexCli(bool interactive)
    {
        SeedCodex(expired: true);
        var before = FileSnapshot.Of(CodexAuthFile);

        var result = await RunAsync(["--profile", ProfileName, .. interactive ? Array.Empty<string>() : ["-p", "x"]], interactive ? ["hi"] : null);

        Assert.Equal(2, result.ExitCode);
        string line = Assert.Single(Lines(result.Stderr), l => l.StartsWith("Cannot use profile", StringComparison.Ordinal));
        Assert.StartsWith($"Cannot use profile '{ProfileName}': the Codex CLI sign-in in {CodexAuthFile} expired ", line);
        Assert.EndsWith("; run codeninja login chatgpt or refresh the sign-in through the Codex CLI", line);
        Assert.Empty(_requests);
        Assert.Empty(SessionFiles());
        Assert.False(File.Exists(Marker));
        before.AssertUnchanged(CodexAuthFile);
        AssertNoSecretIn(result.Stdout, result.Stderr);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Start_WithOwnSignIn_EvenExpired_StartsTheSession_OnTheOpenAiPrompt(bool expired, bool interactive)
    {
        SeedOwn(expired);
        var before = FileSnapshot.Of(AuthFile);

        var result = await RunAsync(["--profile", ProfileName, .. interactive ? Array.Empty<string>() : ["-p", "x"]], interactive ? ["hi"] : null);

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain("Cannot use profile", result.Stderr);
        var (model, system) = Assert.Single(_requests);
        Assert.Equal("gpt-6.1-sol", model);
        Assert.StartsWith(PromptVariants.GetVariant("openai").Trim() + "\n\n", system);
        Assert.True(File.Exists(Marker));
        Assert.Contains(SessionFiles(), f => f.EndsWith(".jsonl", StringComparison.Ordinal) && !f.EndsWith(".log.jsonl", StringComparison.Ordinal));

        // The check and the fake provider never refresh, rewrite or print the credentials.
        before.AssertUnchanged(AuthFile);
        AssertNoSecretIn([result.Stdout, result.Stderr, .. SessionFiles().Select(File.ReadAllText)]);
    }

    [Fact]
    public async Task Start_WithAUsableCodexSignIn_StartsTheSession_AndOnlyReadsTheCodexFile()
    {
        SeedCodex();
        var before = FileSnapshot.Of(CodexAuthFile);

        var result = await RunAsync(["--profile", ProfileName, "-p", "x"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("gpt-6.1-sol", Assert.Single(_requests).Model);
        before.AssertUnchanged(CodexAuthFile);
        Assert.False(File.Exists(AuthFile));
        AssertNoSecretIn([result.Stdout, result.Stderr, .. SessionFiles().Select(File.ReadAllText)]);
    }

    [Fact]
    public async Task Start_OnAnotherProfile_NeverReadsTheCredentials()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AuthFile)!);
        File.WriteAllText(AuthFile, "{ not json");

        var result = await RunAsync(["--profile", "mock", "-p", "x"]);

        Assert.Equal(0, result.ExitCode);
        // A read would warn about the corrupt file, naming it.
        Assert.DoesNotContain(AuthFile, result.Stderr);
        Assert.DoesNotContain("ChatGPT", result.Stderr);
        Assert.Equal("mock-model", Assert.Single(_requests).Model);
    }

    // ---- The one sign-in object and its warnings ----

    private void CorruptOwnCredentials()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AuthFile)!);
        File.WriteAllText(AuthFile, "{ not json");
    }

    private string[] CredentialWarnings(string stderr) =>
        [.. Lines(stderr).Where(l => l.Contains("warning:", StringComparison.Ordinal) && l.Contains(AuthFile, StringComparison.Ordinal))];

    [Fact]
    public async Task Start_CorruptOwnFile_WithAUsableCodexSignIn_StartsTheSession_AndWarnsOnce_AcrossTheStartCheckAndTheRepl()
    {
        // The start check and the REPL's /profile check both read the corrupt file. One sign-in object warns about it
        // once; a second object made by the REPL would warn again.
        CorruptOwnCredentials();
        SeedCodex();

        var result = await RunAsync(["--profile", ProfileName], [$"/profile {ProfileName}", "hi"]);

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain("Cannot use profile", result.Stderr);
        Assert.DoesNotContain("Cannot switch", result.Stderr);
        Assert.Contains($"Switched to profile '{ProfileName}'", result.Stdout);
        Assert.Equal("gpt-6.1-sol", Assert.Single(_requests).Model);
        Assert.Single(CredentialWarnings(result.Stderr));
        Assert.Equal("{ not json", File.ReadAllText(AuthFile));
        AssertNoSecretIn(result.Stdout, result.Stderr);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Start_CorruptOwnFile_WithoutACodexSignIn_Exits2_AndWarnsOnce(bool interactive)
    {
        CorruptOwnCredentials();

        var result = await RunAsync(["--profile", ProfileName, .. interactive ? Array.Empty<string>() : ["-p", "x"]], interactive ? ["hi"] : null);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains($"Cannot use profile '{ProfileName}': {NotSignedIn}\n", result.Stderr);
        Assert.Single(CredentialWarnings(result.Stderr));
        Assert.Empty(_requests);
        Assert.False(File.Exists(Marker));
        Assert.Equal("{ not json", File.ReadAllText(AuthFile));
    }

    // ---- Resume ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resume_OfASessionRecordedOnTheProfile_WithoutASignIn_Exits2(bool interactive)
    {
        SeedOwn();
        Assert.Equal(0, (await RunAsync(["--profile", ProfileName, "-p", "first"])).ExitCode);
        Assert.Single(_requests);
        File.Delete(AuthFile);
        string[] recorded = SessionFiles();

        var result = await RunAsync(["--resume", .. interactive ? Array.Empty<string>() : ["-p", "again"]], interactive ? ["again"] : null);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains($"Cannot use profile '{ProfileName}': {NotSignedIn}\n", result.Stderr);
        Assert.Single(_requests);
        Assert.Equal(recorded.Order(), SessionFiles().Where(f => recorded.Contains(f)).Order());
        Assert.DoesNotContain(SessionFiles().Except(recorded), f => !f.EndsWith(".log.jsonl", StringComparison.Ordinal));

        // With the sign-in back, the same session resumes.
        SeedOwn(expired: true);
        var resumed = await RunAsync(["--resume", "-p", "again"]);
        Assert.Equal(0, resumed.ExitCode);
        Assert.Equal(2, _requests.Count);
        Assert.Equal("gpt-6.1-sol", _requests[1].Model);
    }

    [Fact]
    public async Task Resume_OntoTheProfile_WithoutASignIn_Exits2_AndWithAnExpiredCodexSignIn_NamesTheCodexCli()
    {
        Assert.Equal(0, (await RunAsync(["--profile", "mock", "-p", "first"])).ExitCode);

        var missing = await RunAsync(["--resume", "--profile", ProfileName, "-p", "again"]);
        Assert.Equal(2, missing.ExitCode);
        Assert.Contains($"Cannot use profile '{ProfileName}': {NotSignedIn}\n", missing.Stderr);

        SeedCodex(expired: true);
        var expired = await RunAsync(["--resume", "--profile", ProfileName, "-p", "again"]);
        Assert.Equal(2, expired.ExitCode);
        Assert.Contains($"Cannot use profile '{ProfileName}': the Codex CLI sign-in in {CodexAuthFile} expired ", expired.Stderr);
        Assert.Contains("or refresh the sign-in through the Codex CLI\n", expired.Stderr);

        Assert.Single(_requests);
    }

    // ---- /profile and /resume in the REPL ----

    [Fact]
    public async Task ProfileCommand_WithoutASignIn_KeepsTheCurrentProfile_AndSwitchesOnceSignedIn()
    {
        var refused = await RunAsync(["--profile", "mock"], [$"/profile {ProfileName}", "hi"]);

        Assert.Equal(0, refused.ExitCode);
        Assert.Contains($"Cannot switch to profile '{ProfileName}': {NotSignedIn}\n", refused.Stderr);
        Assert.DoesNotContain("Switched to profile", refused.Stdout);
        Assert.Equal("mock-model", Assert.Single(_requests).Model);

        SeedOwn(expired: true);
        var switched = await RunAsync(["--profile", "mock"], [$"/profile {ProfileName}", "hi"]);

        Assert.Equal(0, switched.ExitCode);
        Assert.DoesNotContain("Cannot switch", switched.Stderr);
        Assert.Contains($"Switched to profile '{ProfileName}'", switched.Stdout);
        Assert.Equal("gpt-6.1-sol", _requests[1].Model);
        Assert.StartsWith(PromptVariants.GetVariant("openai").Trim() + "\n\n", _requests[1].System);
    }

    [Fact]
    public async Task ResumeCommand_OfASessionRecordedOnTheProfile_WithoutASignIn_KeepsTheCurrentSession()
    {
        SeedOwn();
        Assert.Equal(0, (await RunAsync(["--profile", ProfileName, "-p", "first"])).ExitCode);
        File.Delete(AuthFile);

        var result = await RunAsync(["--profile", "mock"], ["/resume", "hi"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains($"Cannot use profile '{ProfileName}': {NotSignedIn}\n", result.Stderr);
        Assert.Equal(["gpt-6.1-sol", "mock-model"], _requests.Select(r => r.Model));
    }
}
