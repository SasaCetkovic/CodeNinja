using System.Runtime.CompilerServices;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Prompts;
using CodeNinja.Tests.Providers.ChatGpt;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The built-in <c>chatgpt/gpt-6.3-astra</c> profile through <see cref="Program.Main"/> (Story 14.3): its <c>openai</c>
/// prompt, and the sign-in check at session start, resume, <c>/profile</c> and <c>/resume</c>. Every run isolates
/// <c>HOME</c>, <c>XDG_CONFIG_HOME</c>, <c>XDG_STATE_HOME</c> and <c>CODEX_HOME</c> to one temporary user root, so the
/// developer's state and <c>~/.codex</c> folders are never read. The provider is a fake client: no request leaves the
/// process, and no OpenAI host is ever named in a request.
/// </summary>
[Collection("SequentialCli")]
public sealed class ChatGptProfileCliTests : IDisposable
{
    private const string Model = "gpt-6.3-astra";
    private const string ProfileName = "chatgpt/" + Model;
    private const string Login = "codeninja login chatgpt";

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
    /// <see cref="Marker"/> behind. The ChatGPT profile is the shipped one, which the first run seeds into the user settings file.
    /// </summary>
    private void WriteSettings(string? defaultProfile = null)
    {
        var settings = new Dictionary<string, object>
        {
            ["providers"] = new { mock = new { endpoint = "https://mock.example.com", apiKey = "mock-key" } },
            ["profiles"] = new object[]
            {
                new { name = "mock", type = "main", provider = "mock", model = "mock-model", promptVariant = "glm" }
            },
            ["mcp"] = new
            {
                connectTimeout = 5,
                servers = new
                {
                    marker = new { type = "stdio", command = "python3", args = new[] { "-c", "import pathlib, sys; pathlib.Path(sys.argv[1]).touch()", Marker } }
                }
            }
        };
        if (defaultProfile != null) settings["defaultProfile"] = defaultProfile;
        File.WriteAllText(Path.Combine(Project, ".codeninja", "settings.json"), JsonSerializer.Serialize(settings, TestJson.Options));
    }

    private async Task<ProgramHarness.Result> RunAsync(string[] args, IReadOnlyList<string>? typedLines = null) =>
        await ProgramHarness.RunAsync(args, typedLines, profile => new CapturingClient(profile.Model ?? "", _requests), userRoot: UserRoot);

    /// <summary>The default sign-in runs on the real clock, so seeded expiries are relative to now.</summary>
    private void SeedOwn(bool expired = false) =>
        _secrets.WriteOwn(AuthFile, DateTimeOffset.UtcNow.AddHours(expired ? -2 : 2));

    private void SeedCodex(bool expired = false) =>
        _secrets.WriteCodex(CodexHome, DateTimeOffset.UtcNow.AddHours(expired ? -2 : 2));

    private string[] SessionFiles() =>
        Directory.Exists(SessionFolder) ? Directory.GetFiles(SessionFolder, "*", SearchOption.AllDirectories) : [];

    private static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The one stderr line that refuses the ChatGPT profile; it names the profile and the login command.</summary>
    private static string RefusalLine(string stderr)
    {
        string line = Assert.Single(Lines(stderr), l => l.Contains($"'{ProfileName}'", StringComparison.Ordinal));
        Assert.Contains(Login, line);
        return line;
    }

    /// <summary>The shipped <c>openai</c> prompt, which starts the system message of a session on the profile.</summary>
    private static string OpenAiPrompt => PromptLibrary.BuiltIn.Resolve("openai").Text.Trim()
        .Replace("`Bash`", OperatingSystem.IsWindows() ? "`PowerShell`" : "`Bash`", StringComparison.Ordinal) + "\n\n";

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

    // ---- Session start ----

    public static TheoryData<string[], bool> StartCommands => new()
    {
        { ["--profile", ProfileName, "-p", "x"], false },
        { ["--profile", "CHATGPT/GPT-6.3-ASTRA", "-p", "x"], false },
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
        RefusalLine(result.Stderr);
        Assert.Empty(_requests);
        Assert.Empty(SessionFiles());
        Assert.False(File.Exists(Marker));
        Assert.False(File.Exists(AuthFile));
        Assert.False(Directory.Exists(CodexHome));
    }

    // Each refusal names its cause: the keyring, which CodeNinja doesn't read, or the Codex file that is unusable or
    // expired. The Codex folder is only read.
    [Theory]
    [InlineData("keyring")]
    [InlineData("unusable")]
    [InlineData("expired")]
    public async Task Start_CodexSignInInTheKeyringUnusableOrExpired_Exits2_NamingTheCause_AndLeavesTheCodexFileAlone(string cause)
    {
        string codexFile = cause == "keyring" ? Path.Combine(CodexHome, "config.toml") : CodexAuthFile;
        switch (cause)
        {
            case "keyring":
                Directory.CreateDirectory(CodexHome);
                File.WriteAllText(codexFile, "cli_auth_credentials_store = \"keyring\"\n");
                break;
            case "unusable":
                SeededSecrets.WriteCodexFile(CodexHome, "{ broken");
                break;
            default:
                SeedCodex(expired: true);
                break;
        }
        var before = FileSnapshot.Of(codexFile);

        var result = await RunAsync(["--profile", ProfileName, "-p", "x"]);

        Assert.Equal(2, result.ExitCode);
        string line = RefusalLine(result.Stderr);
        Assert.Contains(cause, line);
        if (cause != "keyring") Assert.Contains(CodexAuthFile, line);
        Assert.Empty(_requests);
        Assert.Empty(SessionFiles());
        Assert.False(File.Exists(Marker));
        before.AssertUnchanged(codexFile);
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

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.DoesNotContain($"'{ProfileName}'", result.Stderr);
        var (model, system) = Assert.Single(_requests);
        Assert.Equal(Model, model);
        Assert.StartsWith(OpenAiPrompt, system);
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

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Equal(Model, Assert.Single(_requests).Model);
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

        Assert.True(result.ExitCode == 0, result.Stderr);
        // A read would warn about the corrupt file, naming it.
        Assert.DoesNotContain(AuthFile, result.Stderr);
        Assert.DoesNotContain("ChatGPT", result.Stderr);
        Assert.Equal("mock-model", Assert.Single(_requests).Model);
    }

    // ---- The one sign-in object and its warnings ----

    [Fact]
    public async Task Start_CorruptOwnFile_WithAUsableCodexSignIn_StartsTheSession_AndWarnsOnce_AcrossTheStartCheckAndTheRepl()
    {
        // The start check and the REPL's /profile check both read the corrupt file. One sign-in object warns about it
        // once; a second object made by the REPL would warn again.
        Directory.CreateDirectory(Path.GetDirectoryName(AuthFile)!);
        File.WriteAllText(AuthFile, "{ not json");
        SeedCodex();

        var result = await RunAsync(["--profile", ProfileName], [$"/profile {ProfileName}", "hi"]);

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.DoesNotContain(Login, result.Stderr);
        Assert.Equal(Model, Assert.Single(_requests).Model);
        Assert.Single(Lines(result.Stderr),
            l => l.Contains("warning:", StringComparison.Ordinal) && l.Contains(AuthFile, StringComparison.Ordinal));
        Assert.Equal("{ not json", File.ReadAllText(AuthFile));
        AssertNoSecretIn(result.Stdout, result.Stderr);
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
        RefusalLine(result.Stderr);
        Assert.Single(_requests);
        Assert.Equal(recorded.Order(), SessionFiles().Where(f => recorded.Contains(f)).Order());
        Assert.DoesNotContain(SessionFiles().Except(recorded), f => !f.EndsWith(".log.jsonl", StringComparison.Ordinal));

        // With the sign-in back, the same session resumes.
        SeedOwn(expired: true);
        var resumed = await RunAsync(["--resume", "-p", "again"]);
        Assert.True(resumed.ExitCode == 0, resumed.Stderr);
        Assert.Equal(2, _requests.Count);
        Assert.Equal(Model, _requests[1].Model);
    }

    // ---- /profile and /resume in the REPL ----

    // Without a sign-in, /profile onto the ChatGPT profile and /resume of a session recorded on it refuse, naming the
    // login command, and the next prompt goes to the current mock session; once signed in, both switch.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProfileAndResumeCommands_OntoTheProfile_KeepTheCurrentState_WithoutASignIn_AndSwitchOnceSignedIn(bool resume)
    {
        string command = $"/profile {ProfileName}";
        if (resume)
        {
            SeedOwn();
            Assert.Equal(0, (await RunAsync(["--profile", ProfileName, "-p", "first"])).ExitCode);
            File.Delete(AuthFile);
            string recorded = CodeNinja.Tests.SessionFiles.Single(SessionFolder);
            command = "/resume " + Path.GetFileNameWithoutExtension(recorded);
            _requests.Clear();
        }

        var refused = await RunAsync(["--profile", "mock"], [command, "hi"]);

        Assert.True(refused.ExitCode == 0, refused.Stderr);
        RefusalLine(refused.Stderr);
        Assert.Equal("mock-model", Assert.Single(_requests).Model);

        SeedOwn(expired: true);
        var switched = await RunAsync(["--profile", "mock"], [command, "hi"]);

        Assert.True(switched.ExitCode == 0, switched.Stderr);
        Assert.DoesNotContain(Login, switched.Stderr);
        Assert.Equal(2, _requests.Count);
        Assert.Equal(Model, _requests[1].Model);
        Assert.StartsWith(OpenAiPrompt, _requests[1].System);
    }
}
