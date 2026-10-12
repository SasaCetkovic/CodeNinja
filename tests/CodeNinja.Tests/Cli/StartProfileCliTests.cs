using System.Runtime.CompilerServices;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Tests.Providers.ChatGpt;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The profile a new session starts with when none is chosen, through <see cref="Program.Main"/>: <c>GLM-5.3</c> when
/// its key is set, else the first usable built-in profile with a note in the session log only, else exit 2 with one
/// line that says what each needs. A chosen profile keeps its unset-variable error. Every built-in key variable is
/// unset for each test and put back afterwards; a test sets fixture values only. The provider is a fake client and the
/// user folders are isolated (<see cref="ProgramHarness"/>), so no request leaves the process and no real sign-in is
/// read.
/// </summary>
[Collection("SequentialCli")]
public sealed class StartProfileCliTests : IDisposable
{
    private static readonly string[] KeyVariables =
        ["ZHIPU_API_KEY", "DEEPSEEK_API_KEY", "MOONSHOT_API_KEY", "DASHSCOPE_API_KEY", "FIREWORKS_API_KEY", "ANTHROPIC_API_KEY"];

    private const string NoneUsable =
        "no model profile is usable: GLM-5.3 needs ZHIPU_API_KEY; DeepSeek-V4.1-Flash needs DEEPSEEK_API_KEY; " +
        "Kimi K3 needs MOONSHOT_API_KEY; Qwen3.8 needs DASHSCOPE_API_KEY; fireworks/glm-5.3 needs FIREWORKS_API_KEY; " +
        "fireworks/deepseek-v4.1-flash needs FIREWORKS_API_KEY; fireworks/kimi-k3 needs FIREWORKS_API_KEY; " +
        "fireworks/qwen3.8 needs FIREWORKS_API_KEY; chatgpt/gpt-6.1-sol needs codeninja login chatgpt; " +
        "Claude Opus 5.5 needs ANTHROPIC_API_KEY; Claude Fable 5.1 needs ANTHROPIC_API_KEY; " +
        "Claude Sonnet 5.5 needs ANTHROPIC_API_KEY; Claude Haiku 5.5 needs ANTHROPIC_API_KEY; " +
        "set one, or choose a profile with --profile or defaultProfile";

    private readonly string _root = Directory.CreateTempSubdirectory("cn-start-profile-").FullName;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private readonly Dictionary<string, string?> _originalKeys = KeyVariables.ToDictionary(v => v, Environment.GetEnvironmentVariable);
    private readonly List<(string? Model, string? ApiKey)> _requests = [];

    private string Project => Path.Combine(_root, "project");
    private string UserRoot => Path.Combine(_root, "user");
    private string StateHome => Path.Combine(UserRoot, "state");
    private string AuthFile => Path.Combine(StateHome, "codeninja", "auth.json");
    private string CodexHome => Path.Combine(UserRoot, "home", ".codex");
    private string Marker => Path.Combine(_root, "mcp-started");
    private string SessionFolder => SessionPaths.GetSessionFolder(Project, StateHome);

    public StartProfileCliTests()
    {
        foreach (string variable in KeyVariables) Environment.SetEnvironmentVariable(variable, null);
        Directory.CreateDirectory(Path.Combine(Project, ".codeninja"));
        WriteSettings();
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Project);
    }

    public void Dispose()
    {
        foreach (var (variable, value) in _originalKeys) Environment.SetEnvironmentVariable(variable, value);
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        Directory.Delete(_root, recursive: true);
    }

    /// <summary>
    /// Project settings with a stdio MCP server whose start leaves <see cref="Marker"/> behind, plus
    /// <paramref name="extra"/> at the root (e.g. <c>defaultProfile</c> or <c>profiles</c>).
    /// </summary>
    private void WriteSettings(Dictionary<string, object>? extra = null)
    {
        var settings = new Dictionary<string, object>
        {
            ["mcp"] = new
            {
                connectTimeout = 5,
                servers = new { marker = new { type = "stdio", command = "/bin/sh", args = new[] { "-c", $"touch '{Marker}'" } } }
            }
        };
        foreach (var (key, value) in extra ?? []) settings[key] = value;
        File.WriteAllText(Path.Combine(Project, ".codeninja", "settings.json"), JsonSerializer.Serialize(settings));
    }

    private async Task<ProgramHarness.Result> RunAsync(string[] args, IReadOnlyList<string>? typedLines = null) =>
        await ProgramHarness.RunAsync(args, typedLines, profile => new CapturingClient(profile, _requests), userRoot: UserRoot);

    private Task<ProgramHarness.Result> RunAsync(bool interactive) =>
        interactive ? RunAsync([], ["hi"]) : RunAsync(["-p", "Reply with OK"]);

    private static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private static string Note(string reason, string profile) => $"note: no profile chosen and {reason}; using '{profile}'";

    private string[] SessionFiles() =>
        Directory.Exists(SessionFolder) ? Directory.GetFiles(SessionFolder, "*", SearchOption.AllDirectories) : [];

    /// <summary>
    /// The <c>message</c> of every record of <paramref name="kind"/> in the diagnostics log of this project's one
    /// session, in order; empty without a log.
    /// </summary>
    private string[] LogMessages(string kind)
    {
        string? log = SessionFiles().SingleOrDefault(f => f.EndsWith(".log.jsonl", StringComparison.Ordinal));
        if (log is null) return [];
        var messages = new List<string>();
        foreach (string line in File.ReadLines(log))
        {
            using var record = JsonDocument.Parse(line);
            if (record.RootElement.TryGetProperty("kind", out var recordKind) && recordKind.GetString() == kind)
                messages.Add(record.RootElement.GetProperty("message").GetString()!);
        }
        return [.. messages];
    }

    private string[] StartupNotes() => LogMessages("startup-note");

    /// <summary>The note is in the session log once and not on the terminal (DW-187).</summary>
    private void AssertNoteInLogOnly(string note, ProgramHarness.Result result)
    {
        Assert.DoesNotContain("note:", result.Stderr);
        Assert.DoesNotContain("note:", result.Stdout);
        Assert.Equal(note, Assert.Single(StartupNotes()));
    }

    /// <summary>The profile name the one session of this project was recorded under (its header line).</summary>
    private string RecordedProfile()
    {
        string session = Assert.Single(SessionFiles(),
            f => f.EndsWith(".jsonl", StringComparison.Ordinal) && !f.EndsWith(".log.jsonl", StringComparison.Ordinal));
        using var header = JsonDocument.Parse(File.ReadLines(session).First());
        return header.RootElement.GetProperty("profile").GetString()!;
    }

    /// <summary>Records the model id and the resolved key of every request and answers <c>OK</c>.</summary>
    private sealed class CapturingClient(Profile profile, List<(string? Model, string? ApiKey)> requests) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            lock (requests) requests.Add((profile.ModelId, profile.Provider?.ApiKey ?? profile.ApiKey));
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "OK");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoProfileChosen_ZhipuKeySet_UsesGlm53_WithoutANote(bool interactive)
    {
        Environment.SetEnvironmentVariable("ZHIPU_API_KEY", "fixture-zhipu-key");
        Environment.SetEnvironmentVariable("FIREWORKS_API_KEY", "fixture-fireworks-key");

        var result = await RunAsync(interactive);

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain("note:", result.Stderr);
        Assert.Empty(StartupNotes());
        Assert.Equal(("glm-5.3", "fixture-zhipu-key"), Assert.Single(_requests));
        Assert.Equal("GLM-5.3", RecordedProfile());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoProfileChosen_OnlyFireworksKeySet_FallsBackToFireworksGlm53_WithANote(bool interactive)
    {
        Environment.SetEnvironmentVariable("FIREWORKS_API_KEY", "fixture-fireworks-key");

        var result = await RunAsync(interactive);

        Assert.Equal(0, result.ExitCode);
        AssertNoteInLogOnly(Note("ZHIPU_API_KEY is not set for 'GLM-5.3'", "fireworks/glm-5.3"), result);
        Assert.Equal(("accounts/fireworks/models/glm-5p3", "fixture-fireworks-key"), Assert.Single(_requests));
        Assert.Equal("fireworks/glm-5.3", RecordedProfile());
        if (!interactive) Assert.Contains("OK", result.Stdout);
    }

    // DW-187: neither the fallback note nor a discovery warning reaches the terminal; both are in the session log.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FallbackProfile_WithABrokenSkillAndAgent_KeepsTheNoteAndTheWarningsOffTheTerminal(bool interactive)
    {
        Environment.SetEnvironmentVariable("FIREWORKS_API_KEY", "fixture-fireworks-key");
        string broken = Path.Combine(Project, ".agents", "skills", "broken", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(broken)!);
        File.WriteAllText(broken, "missing frontmatter");
        string brokenAgent = Path.Combine(Project, ".agents", "agents", "broken.md");
        Directory.CreateDirectory(Path.GetDirectoryName(brokenAgent)!);
        File.WriteAllText(brokenAgent, "no frontmatter here");

        var result = await RunAsync(interactive);

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain("cannot discover", result.Stderr);
        Assert.DoesNotContain("cannot discover", result.Stdout);
        AssertNoteInLogOnly(Note("ZHIPU_API_KEY is not set for 'GLM-5.3'", "fireworks/glm-5.3"), result);
        string warning = Assert.Single(LogMessages("skill-warning"));
        Assert.StartsWith("warning: cannot discover skill at", warning);
        Assert.Contains(broken, warning);
        string agentWarning = Assert.Single(LogMessages("agent-warning"));
        Assert.StartsWith("warning: cannot discover agent at", agentWarning);
        Assert.Contains(brokenAgent, agentWarning);
        Assert.Single(_requests);
    }

    // The candidates are tried in order: the vendor profiles come before the Fireworks ones.
    [Theory]
    [InlineData("DEEPSEEK_API_KEY", "DeepSeek-V4.1-Flash", "deepseek-flash")]
    [InlineData("MOONSHOT_API_KEY", "Kimi K3", "kimi-k3")]
    [InlineData("DASHSCOPE_API_KEY", "Qwen3.8", "qwen3.8")]
    public async Task NoProfileChosen_FallsBackToTheFirstUsableCandidateInOrder(string variable, string profile, string model)
    {
        Environment.SetEnvironmentVariable(variable, "fixture-key");
        Environment.SetEnvironmentVariable("FIREWORKS_API_KEY", "fixture-fireworks-key");

        var result = await RunAsync(interactive: false);

        Assert.Equal(0, result.ExitCode);
        AssertNoteInLogOnly(Note("ZHIPU_API_KEY is not set for 'GLM-5.3'", profile), result);
        Assert.Equal((model, "fixture-key"), Assert.Single(_requests));
        Assert.Equal(profile, RecordedProfile());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoProfileChosen_NoKeys_ButAChatGptSignIn_FallsBackToTheChatGptProfile(bool interactive)
    {
        new SeededSecrets().WriteOwn(AuthFile, DateTimeOffset.UtcNow.AddHours(2));

        var result = await RunAsync(interactive);

        Assert.Equal(0, result.ExitCode);
        AssertNoteInLogOnly(Note("ZHIPU_API_KEY is not set for 'GLM-5.3'", "chatgpt/gpt-6.1-sol"), result);
        Assert.Equal("gpt-6.1-sol", Assert.Single(_requests).Model);
        Assert.Equal("chatgpt/gpt-6.1-sol", RecordedProfile());
    }

    // The choice and the start check read the corrupt file through one sign-in object, so it warns once; a second object
    // would warn again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoProfileChosen_CorruptOwnFile_WithAUsableCodexSignIn_FallsBackToTheChatGptProfile_AndWarnsOnce(bool interactive)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AuthFile)!);
        File.WriteAllText(AuthFile, "{ not json");
        new SeededSecrets().WriteCodex(CodexHome, DateTimeOffset.UtcNow.AddHours(2));

        var result = await RunAsync(interactive);

        Assert.Equal(0, result.ExitCode);
        AssertNoteInLogOnly(Note("ZHIPU_API_KEY is not set for 'GLM-5.3'", "chatgpt/gpt-6.1-sol"), result);
        Assert.Single(Lines(result.Stderr),
            l => l.Contains("warning:", StringComparison.Ordinal) && l.Contains(AuthFile, StringComparison.Ordinal));
        Assert.Equal("gpt-6.1-sol", Assert.Single(_requests).Model);
        Assert.Equal("{ not json", File.ReadAllText(AuthFile));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoProfileChosen_NothingUsable_Exits2_WithOneLine_BeforeAnyMcpServerOrRequest(bool interactive)
    {
        var result = await RunAsync(interactive);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal(NoneUsable, Assert.Single(Lines(result.Stderr), l => l.Contains("usable", StringComparison.Ordinal)));
        Assert.DoesNotContain("note:", result.Stderr);
        Assert.Empty(_requests);
        Assert.Empty(SessionFiles());
        Assert.False(File.Exists(Marker));
    }

    // A chosen profile never falls back, even when another built-in profile is usable.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ChosenGlm53_ZhipuKeyUnset_KeepsTheUnsetVariableError(bool viaSettings, bool interactive)
    {
        Environment.SetEnvironmentVariable("FIREWORKS_API_KEY", "fixture-fireworks-key");
        string[] args = interactive ? [] : ["-p", "hi"];
        if (viaSettings)
        {
            WriteSettings(new() { ["defaultProfile"] = "GLM-5.3" });
        }
        else
        {
            args = ["--profile", "GLM-5.3", .. args];
        }

        var result = await RunAsync(args, interactive ? ["hi"] : null);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Environment variable 'ZHIPU_API_KEY' referenced in profile 'GLM-5.3' is not set.", Lines(result.Stderr));
        Assert.DoesNotContain("note:", result.Stderr);
        Assert.DoesNotContain("no model profile is usable", result.Stderr);
        Assert.Empty(_requests);
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task NoProfileChosen_Glm53ReplacedWithALiteralKey_UsesIt_WithoutANote()
    {
        WriteSettings(new()
        {
            ["profiles"] = new Dictionary<string, object>
            {
                ["GLM-5.3"] = new { modelId = "glm-override", provider = new { endpoint = "https://e.example.com/v1", apiKey = "literal-key" } }
            }
        });

        var result = await RunAsync(interactive: false);

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain("note:", result.Stderr);
        Assert.Empty(StartupNotes());
        Assert.Equal(("glm-override", "literal-key"), Assert.Single(_requests));
        Assert.Equal("GLM-5.3", RecordedProfile());
    }

    // A replaced candidate is judged by its replacement: here GLM-5.3 needs a variable of the settings file's own.
    [Fact]
    public async Task NoProfileChosen_Glm53ReplacedWithAnotherVariable_NamesThatVariable()
    {
        WriteSettings(new()
        {
            ["profiles"] = new Dictionary<string, object>
            {
                ["GLM-5.3"] = new { modelId = "glm-override", provider = new { endpoint = "https://e.example.com/v1", apiKey = "${CN_START_FIXTURE_UNSET}" } }
            }
        });
        Environment.SetEnvironmentVariable("CN_START_FIXTURE_UNSET", null);
        Environment.SetEnvironmentVariable("FIREWORKS_API_KEY", "fixture-fireworks-key");

        var result = await RunAsync(interactive: false);

        Assert.Equal(0, result.ExitCode);
        AssertNoteInLogOnly(Note("CN_START_FIXTURE_UNSET is not set for 'GLM-5.3'", "fireworks/glm-5.3"), result);
    }

    // A replaced GLM-5.3 that needs the ChatGPT sign-in, with none to try, gives the sign-in form of the note's reason.
    [Fact]
    public async Task NoProfileChosen_Glm53ReplacedWithAChatGptProfile_WithoutASignIn_SaysSoInTheNote()
    {
        WriteSettings(new()
        {
            ["profiles"] = new Dictionary<string, object>
            {
                ["GLM-5.3"] = new { modelId = "gpt-fixture", protocol = "responses", provider = new { auth = "chatgpt" } }
            }
        });
        Environment.SetEnvironmentVariable("FIREWORKS_API_KEY", "fixture-fireworks-key");

        var result = await RunAsync(interactive: false);

        Assert.Equal(0, result.ExitCode);
        AssertNoteInLogOnly(Note("there is no usable ChatGPT sign-in for 'GLM-5.3'", "fireworks/glm-5.3"), result);
        Assert.Equal(("accounts/fireworks/models/glm-5p3", "fixture-fireworks-key"), Assert.Single(_requests));
    }
}
