using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Session;
using CodeNinja.Tests.Contracts;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// FR26 at the CLI surface: <see cref="Program.Main"/> run interactively through <see cref="ProgramHarness"/>'s typed
/// lines, with a scripted client that reports prompt tokens. Covers the story's acceptance criteria: the meter and
/// <c>/context</c>, the warning, a profile without a window, display-only output, the built-in windows in
/// <c>codeninja profiles</c>, and settings errors.
/// </summary>
[Collection("SequentialCli")]
public sealed class ContextCliTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-context-cli-").FullName;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private readonly string? _originalStateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
    private readonly Func<EnvironmentChecker>? _originalChecker = Program.EnvironmentCheckerFactoryOverride;
    private readonly ScriptedChatClient _client = new();
    private readonly Queue<long?> _reportedTokens = new();
    private readonly List<string> _requestTools = [];

    private string Project => Path.Combine(_root, "project");
    private string StateHome => Path.Combine(_root, "state");

    public ContextCliTests()
    {
        Directory.CreateDirectory(Path.Combine(Project, ".codeninja"));
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Project);
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", StateHome);
        Program.EnvironmentCheckerFactoryOverride = () => new EnvironmentChecker(
            processRunner: new AllPresentProcessRunner(), isWindows: () => false, isMacOS: () => false);
        _client.OnGetStreamingResponse = (_, options) =>
        {
            lock (_requestTools)
            {
                _requestTools.Add(JsonSerializer.Serialize((options?.Tools ?? []).OfType<AIFunction>()
                    .Select(f => new { name = f.Name, description = f.Description, parameters = f.JsonSchema })));
            }
            long? tokens;
            lock (_reportedTokens) tokens = _reportedTokens.Count > 0 ? _reportedTokens.Dequeue() : null;
            return Answer("ok", tokens);
        };
    }

    public void Dispose()
    {
        Program.EnvironmentCheckerFactoryOverride = _originalChecker;
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", _originalStateHome);
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed class AllPresentProcessRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(string fileName, string arguments, string? workingDirectory,
            CancellationToken cancellationToken) =>
            Task.FromResult(new ProcessResult(0, "ripgrep 15.0.0", string.Empty));
    }

    /// <summary>A streamed answer whose final update reports <paramref name="promptTokens"/> as the request's input tokens.</summary>
    private static async IAsyncEnumerable<ChatResponseUpdate> Answer(string text, long? promptTokens,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, text);
        if (promptTokens is long tokens)
        {
            yield return new ChatResponseUpdate { Contents = [new UsageContent(new UsageDetails { InputTokenCount = tokens })] };
        }
    }

    /// <summary>
    /// Project settings with the default profile <c>t</c> and, when <paramref name="second"/> is given, a second profile
    /// with its own window to <c>/profile</c> to.
    /// </summary>
    private void WriteSettings(int? contextWindow, int? warnPercent = null, (string Name, int ContextWindow)? second = null)
    {
        static Dictionary<string, object> Profile(int? contextWindow)
        {
            var profile = new Dictionary<string, object>
            {
                ["modelId"] = "tm",
                ["provider"] = new { endpoint = "https://t.example.com", apiKey = "k" }
            };
            if (contextWindow is int window) profile["contextWindow"] = window;
            return profile;
        }

        var profiles = new Dictionary<string, object> { ["t"] = Profile(contextWindow) };
        if (second is { } extra) profiles[extra.Name] = Profile(extra.ContextWindow);
        var settings = new Dictionary<string, object>
        {
            ["defaultProfile"] = "t",
            ["profiles"] = profiles
        };
        if (warnPercent is int percent) settings["context"] = new { warnPercent = percent };
        File.WriteAllText(Path.Combine(Project, ".codeninja", "settings.json"), JsonSerializer.Serialize(settings));
    }

    private async Task<ProgramHarness.Result> RunAsync(params string[] typedLines)
    {
        var result = await ProgramHarness.RunAsync([], typedLines, _ => _client, stateHome: StateHome);
        Assert.True(result.ExitCode == 0, result.Stderr);
        return result;
    }

    private static string[] Lines(string text) =>
        text.Replace("\r\n", "\n").Split('\n').Select(Prompts.StripAll).ToArray();

    private static string[] ContextLines(string stderr) => Lines(stderr)
        .Where(line => line.StartsWith("context ", StringComparison.Ordinal) ||
                       line.StartsWith("warning: the context", StringComparison.Ordinal))
        .ToArray();

    private void Report(params long?[] tokens)
    {
        foreach (var value in tokens) _reportedTokens.Enqueue(value);
    }

    [Fact]
    public async Task MeterAndContext_ShowTheProviderReportedFill()
    {
        WriteSettings(contextWindow: 128_000);
        Report(54_321);

        var result = await RunAsync("hi", "/context", "/exit");

        Assert.Contains("context 42% · 54k / 128k", Lines(result.Stderr));
        var stdout = Lines(result.Stdout);
        Assert.Contains("Context window of profile 't': 128,000 tokens", stdout);
        foreach (string label in new[] { "system prompt", "project instructions", "skill catalog", "repo map", "built-in tools", "history" })
        {
            Assert.Contains(stdout, line => Regex.IsMatch(line, $@"^{Regex.Escape(label)}\s+~[\d,]+\s+\d+\.\d%$"));
        }
        string total = Assert.Single(stdout, line => line.StartsWith("total ", StringComparison.Ordinal));
        Assert.Matches(@"^total\s+54,321\s+42\.4%\s+\(provider-reported prompt tokens of the last request\)$", total);
        Assert.Contains(ContextUsage.Footer, stdout);
    }

    [Fact]
    public async Task Warning_AppearsAfterTheFirstAndFourthPrompts()
    {
        WriteSettings(contextWindow: 100_000, warnPercent: 40);
        Report(42_000, 45_000, 30_000, 41_000);

        var result = await RunAsync("one", "two", "three", "four", "/exit");

        Assert.Equal(
        [
            "context 42% · 42k / 100k",
            "warning: the context is 42% full (context.warnPercent is 40); type /handoff to continue in a fresh session",
            "context 45% · 45k / 100k",
            "context 30% · 30k / 100k",
            "context 41% · 41k / 100k",
            "warning: the context is 41% full (context.warnPercent is 40); type /handoff to continue in a fresh session"
        ], ContextLines(result.Stderr));
    }

    [Fact]
    public async Task ProfileSwitchToALargerWindow_RearmsTheWarning()
    {
        // DW-170 (Epic 11 retro F1): 70% warns on 100k; /profile to 200k drops the fill to 35%, which re-arms the
        // warning, so the next turn's 75% warns again.
        WriteSettings(contextWindow: 100_000, warnPercent: 60, second: ("wide", 200_000));
        Report(70_000, 150_000);

        var result = await RunAsync("one", "/profile wide", "/context", "two", "/exit");

        Assert.Equal(
        [
            "context 70% · 70k / 100k",
            "warning: the context is 70% full (context.warnPercent is 60); type /handoff to continue in a fresh session",
            "context 75% · 150k / 200k",
            "warning: the context is 75% full (context.warnPercent is 60); type /handoff to continue in a fresh session"
        ], ContextLines(result.Stderr));
        var stdout = Lines(result.Stdout);
        Assert.Contains("Switched to profile 'wide' for the next turn.", stdout);
        Assert.Contains("Context window of profile 'wide': 200,000 tokens", stdout);
        string total = Assert.Single(stdout, line => line.StartsWith("total ", StringComparison.Ordinal));
        Assert.Matches(@"^total\s+70,000\s+35\.0%\s+\(provider-reported prompt tokens of the last request\)$", total);
        Assert.Equal(2, _client.RequestsReceived.Count);
    }

    [Fact]
    public async Task ProfileWithoutAWindow_ShowsNoPercentages_AndNoWarning()
    {
        WriteSettings(contextWindow: null, warnPercent: 1);
        Report(54_321);

        var result = await RunAsync("hi", "/context", "/exit");

        Assert.Equal(["context 54k"], ContextLines(result.Stderr));
        Assert.Contains("Profile 't' has no contextWindow, so shares are not shown.", Lines(result.Stdout));
        Assert.DoesNotContain("%", result.Stdout);
        Assert.DoesNotContain("%", result.Stderr);
        Assert.DoesNotContain("warning: the context", result.Stderr);
    }

    [Fact]
    public async Task ContextOutput_IsDisplayOnly()
    {
        WriteSettings(contextWindow: 128_000, warnPercent: 40);
        Report(54_321, 60_000);

        var result = await RunAsync("hi", "/context", "again", "/context", "/exit");

        Assert.Contains("context 42% · 54k / 128k", Lines(result.Stderr));
        Assert.Contains("warning: the context is 42% full (context.warnPercent is 40); type /handoff to continue in a fresh session", Lines(result.Stderr));
        Assert.Contains("Context window of profile 't': 128,000 tokens", Lines(result.Stdout));

        string sessionPath = SessionStore.FindLatest(SessionPaths.GetSessionFolder(Project, StateHome), null)!;
        Assert.NotNull(sessionPath);
        string sessionFile = File.ReadAllText(sessionPath);
        Assert.Equal(2, _client.RequestsReceived.Count);
        // Every meter and warning line actually printed, every /context header and total note, and the footer; each
        // also in its JSON-escaped form (the meter's U+00B7 is escaped in JSON).
        var stdout = Lines(result.Stdout);
        string[] markers =
        [
            .. ContextLines(result.Stderr),
            .. stdout.Where(line => line.StartsWith("Context window of profile ", StringComparison.Ordinal)),
            .. stdout.Where(line => line.StartsWith("total ", StringComparison.Ordinal))
                .Select(line => line[line.IndexOf('(', StringComparison.Ordinal)..]),
            ContextUsage.Footer
        ];
        Assert.Equal(3 + 2 + 2 + 1, markers.Length);
        foreach (string marker in markers.SelectMany(m => new[] { m, JsonSerializer.Serialize(m)[1..^1] }))
        {
            Assert.DoesNotContain(marker, sessionFile);
            Assert.All(_client.RequestsReceived, request =>
                Assert.All(request, message => Assert.DoesNotContain(marker, message.Text)));
        }

        string firstSystem = Assert.Single(_client.RequestsReceived[0], m => m.Role == ChatRole.System).Text;
        Assert.All(_client.RequestsReceived, request =>
            Assert.Equal(firstSystem, Assert.Single(request, m => m.Role == ChatRole.System).Text));
        Assert.Equal(2, _requestTools.Count);
        Assert.NotEqual("[]", _requestTools[0]);
        Assert.Equal(_requestTools[0], _requestTools[1]);
    }

    [Fact]
    public async Task ProfilesCommand_PrintsTheBuiltInWindows()
    {
        WriteSettings(contextWindow: null);

        var result = await ProgramHarness.RunAsync(["profiles"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("      Context Window: 1000000", ProfileBlock(result.Stdout, "  - GLM-5.3:"));
        Assert.Contains("      Context Window: 1048576", ProfileBlock(result.Stdout, "  - Kimi K3:"));
        Assert.Contains("      Context Window: 262144", ProfileBlock(result.Stdout, "  - fireworks/qwen3.8:"));
        Assert.DoesNotContain(ProfileBlock(result.Stdout, "  - t:"), line => line.Contains("Context Window", StringComparison.Ordinal));
    }

    private static string[] ProfileBlock(string output, string header)
    {
        string[] lines = output.Replace("\r\n", "\n").Split('\n');
        int start = Array.IndexOf(lines, header);
        Assert.True(start >= 0, $"No listing block with header '{header}'");
        int end = start + 1;
        while (end < lines.Length && !lines[end].StartsWith("  - ", StringComparison.Ordinal)) end++;
        return lines[start..end];
    }

    [Theory]
    [InlineData("""{ "profiles": { "t": { "modelId": "tm", "contextWindow": 0 } } }""", "profiles.t.contextWindow")]
    [InlineData("""{ "profiles": { "t": { "modelId": "tm", "contextWindow": -5 } } }""", "profiles.t.contextWindow")]
    [InlineData("""{ "profiles": { "t": { "modelId": "tm", "contextWindow": 1.5 } } }""", "profiles.t.contextWindow")]
    [InlineData("""{ "profiles": { "t": { "modelId": "tm", "contextWindow": "x" } } }""", "profiles.t.contextWindow")]
    [InlineData("""{ "context": { "warnPercent": 0 } }""", "context.warnPercent")]
    [InlineData("""{ "context": { "warnPercent": 101 } }""", "context.warnPercent")]
    [InlineData("""{ "context": { "warnPercent": "60" } }""", "context.warnPercent")]
    [InlineData("""{ "context": { "foo": 1 } }""", "context.foo")]
    [InlineData("""{ "tools": { "shell": "zsh" } }""", "tools.shell")]
    [InlineData("""{ "tools": { "shell": 1 } }""", "tools.shell")]
    public async Task BadSettings_AreASettingsErrorWithExitCode2(string json, string key)
    {
        File.WriteAllText(Path.Combine(Project, ".codeninja", "settings.json"), json);

        var result = await ProgramHarness.RunAsync([], ["/exit"], _ => _client);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Error in settings file '", result.Stderr);
        Assert.Contains($"(key '{key}')", result.Stderr);
        Assert.Empty(_client.RequestsReceived);
    }
}
