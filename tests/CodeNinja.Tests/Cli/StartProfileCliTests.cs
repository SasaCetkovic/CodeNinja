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

    private readonly string _root = Directory.CreateTempSubdirectory("cn-start-profile-").FullName;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private readonly Dictionary<string, string?> _originalKeys = KeyVariables.ToDictionary(v => v, Environment.GetEnvironmentVariable);
    private readonly List<(string? Model, string? ApiKey)> _requests = [];

    private string Project => Path.Combine(_root, "project");
    private string UserRoot => Path.Combine(_root, "user");
    private string StateHome => Path.Combine(UserRoot, "state");
    private string AuthFile => Path.Combine(StateHome, "codeninja", "auth.json");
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
        File.WriteAllText(Path.Combine(Project, ".codeninja", "settings.json"), JsonSerializer.Serialize(settings, TestJson.Options));
    }

    private async Task<ProgramHarness.Result> RunAsync(string[] args, IReadOnlyList<string>? typedLines = null) =>
        await ProgramHarness.RunAsync(args, typedLines, profile => new CapturingClient(profile, _requests), userRoot: UserRoot);

    private Task<ProgramHarness.Result> RunAsync(bool interactive) =>
        interactive ? RunAsync([], ["hi"]) : RunAsync(["-p", "Reply with OK"]);

    private static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private string[] FolderFiles() =>
        Directory.Exists(SessionFolder) ? Directory.GetFiles(SessionFolder, "*", SearchOption.AllDirectories) : [];

    /// <summary>
    /// The <c>message</c> of every <c>startup-note</c> record in the diagnostics log of this project's one session, in
    /// order; empty without a log.
    /// </summary>
    private string[] StartupNotes()
    {
        string? log = FolderFiles().SingleOrDefault(f => f.EndsWith(".log.jsonl", StringComparison.Ordinal));
        if (log is null) return [];
        var messages = new List<string>();
        foreach (string line in File.ReadLines(log))
        {
            using var record = JsonDocument.Parse(line);
            if (record.RootElement.TryGetProperty("kind", out var recordKind) && recordKind.GetString() == "startup-note")
                messages.Add(record.RootElement.GetProperty("message").GetString()!);
        }
        return [.. messages];
    }

    /// <summary>One note, naming the profile used, is in the session log and none is on the terminal (DW-187).</summary>
    private void AssertNoteInLogOnly(string profile, ProgramHarness.Result result)
    {
        Assert.DoesNotContain("note:", result.Stderr);
        Assert.DoesNotContain("note:", result.Stdout);
        Assert.Contains($"'{profile}'", Assert.Single(StartupNotes()));
    }

    /// <summary>The profile name the one session of this project was recorded under (its header line).</summary>
    private string RecordedProfile() =>
        SessionFiles.Lines(SessionFiles.Single(SessionFolder))[0].GetProperty("profile").GetString()!;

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

    // The candidates are tried in their documented order: GLM-5.3 when its key is set, without a note; else the first
    // usable one, the vendor profiles before the Fireworks ones, with a note in the session log only.
    [Theory]
    [InlineData("ZHIPU_API_KEY", "GLM-5.3", "glm-5.3")]
    [InlineData("DEEPSEEK_API_KEY", "DeepSeek-V4.1-Flash", "deepseek-flash")]
    [InlineData("MOONSHOT_API_KEY", "Kimi K3", "kimi-k3")]
    [InlineData("DASHSCOPE_API_KEY", "Qwen3.8", "qwen3.8")]
    [InlineData("FIREWORKS_API_KEY", "fireworks/glm-5.3", "accounts/fireworks/models/glm-5p3")]
    public async Task NoProfileChosen_UsesTheFirstUsableCandidateInOrder_WithANoteInTheSessionLogOnly(string variable, string profile, string model)
    {
        Environment.SetEnvironmentVariable("FIREWORKS_API_KEY", "fixture-fireworks-key");
        Environment.SetEnvironmentVariable(variable, "fixture-key");

        var result = await RunAsync(interactive: false);

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Equal("OK\n", result.Stdout);
        Assert.Equal((model, "fixture-key"), Assert.Single(_requests));
        Assert.Equal(profile, RecordedProfile());
        if (profile == "GLM-5.3")
        {
            Assert.DoesNotContain("note:", result.Stderr);
            Assert.Empty(StartupNotes());
        }
        else
        {
            AssertNoteInLogOnly(profile, result);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoProfileChosen_NoKeys_ButAChatGptSignIn_FallsBackToTheChatGptProfile(bool interactive)
    {
        new SeededSecrets().WriteOwn(AuthFile, DateTimeOffset.UtcNow.AddHours(2));

        var result = await RunAsync(interactive);

        Assert.True(result.ExitCode == 0, result.Stderr);
        AssertNoteInLogOnly("chatgpt/gpt-6.1-sol", result);
        Assert.Equal("gpt-6.1-sol", Assert.Single(_requests).Model);
        Assert.Equal("chatgpt/gpt-6.1-sol", RecordedProfile());
    }

    // The one line names what each candidate needs: a key variable, or the ChatGPT sign-in.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoProfileChosen_NothingUsable_Exits2_WithOneLine_BeforeAnyMcpServerOrRequest(bool interactive)
    {
        var result = await RunAsync(interactive);

        Assert.Equal(2, result.ExitCode);
        string line = Assert.Single(Lines(result.Stderr), l => l.Contains("usable", StringComparison.Ordinal));
        Assert.All(KeyVariables, variable => Assert.Contains(variable, line));
        Assert.Contains("codeninja login chatgpt", line);
        Assert.DoesNotContain("note:", result.Stderr);
        Assert.Empty(_requests);
        Assert.Empty(FolderFiles());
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
        string line = Assert.Single(Lines(result.Stderr), l => l.Contains("ZHIPU_API_KEY", StringComparison.Ordinal));
        Assert.Contains("'GLM-5.3'", line);
        Assert.DoesNotContain("note:", result.Stderr);
        Assert.DoesNotContain("usable", result.Stderr);
        Assert.Empty(_requests);
        Assert.False(File.Exists(Marker));
    }
}
