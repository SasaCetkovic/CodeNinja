using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNinja.Config;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// <c>codeIntel.repoMapTokens</c> at the CLI surface (FR25, AD-12): a one-shot <c>codeninja -p hi</c> through
/// <see cref="Program.Main"/> on a temporary project of generated Python definitions, with the system message captured
/// from the request. The budget counts tokens by <see cref="TokenEstimator"/>, not bytes.
/// </summary>
[Collection("SequentialCli")]
public sealed partial class RepoMapBudgetCliTests : IDisposable
{
    private const string Heading = "Repository map (one-based line:column):\n";
    private const int Files = 20;
    private const int DefinitionsPerFile = 13;

    private readonly string _root = Directory.CreateTempSubdirectory("cn-map-budget-").FullName;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private readonly string? _originalStateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
    private readonly List<string> _names = [];

    private string Project => Path.Combine(_root, "project");
    private string UserRoot => Path.Combine(_root, "user");

    public RepoMapBudgetCliTests()
    {
        Directory.CreateDirectory(Path.Combine(Project, ".codeninja"));
        // 260 definitions of 37 or 38 bytes a line plus the 40-byte heading: a full map of 9,820 bytes, so over 4096
        // bytes and over 2048 estimated tokens, but under 4096 estimated tokens.
        Directory.CreateDirectory(Path.Combine(Project, "gen"));
        for (int file = 0; file < Files; file++)
        {
            var source = new StringBuilder();
            for (int i = 0; i < DefinitionsPerFile; i++)
            {
                string name = $"cn_def_{file * DefinitionsPerFile + i:D4}";
                _names.Add(name);
                source.Append($"def {name}():\n    pass\n");
            }
            File.WriteAllText(Path.Combine(Project, "gen", $"m{file:D2}.py"), source.ToString());
        }
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Project);
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", Path.Combine(_root, "state"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", _originalStateHome);
        Directory.Delete(_root, recursive: true);
    }

    [GeneratedRegex(@"^gen/m\d{2}\.py:\d+:5: function cn_def_\d{4}$")]
    private static partial Regex EntryLine();

    /// <summary>Writes the project settings: a <c>mock</c> profile and, when given, a <c>codeIntel.repoMapTokens</c>.</summary>
    private void WriteProjectSettings(int? repoMapTokens)
    {
        var settings = new Dictionary<string, object>
        {
            ["defaultProfile"] = "mock",
            ["profiles"] = new Dictionary<string, object>
            {
                ["mock"] = new
                {
                    modelId = "mock-model",
                    provider = new { endpoint = "https://mock.example.com", apiKey = "mock-key" }
                }
            }
        };
        if (repoMapTokens != null) settings["codeIntel"] = new { repoMapTokens = repoMapTokens.Value };
        File.WriteAllText(Path.Combine(Project, ".codeninja", "settings.json"), JsonSerializer.Serialize(settings));
    }

    /// <summary>Runs <c>codeninja -p hi</c> and returns its result and the one system message sent.</summary>
    private async Task<(ProgramHarness.Result Result, string System)> RunOneShotAsync()
    {
        var systemMessages = new List<string>();
        var result = await ProgramHarness.RunAsync(["-p", "hi"], clientFactory: _ => new CapturingClient(systemMessages), userRoot: UserRoot);
        Assert.True(result.ExitCode == 0, $"exit {result.ExitCode}: {result.Stderr}");
        Assert.Equal("ok\n", result.Stdout);
        return (result, Assert.Single(systemMessages));
    }

    /// <summary>
    /// The repository map section, which must close the system message: the blank-line separator, the heading, then
    /// only generated entry lines up to the end.
    /// </summary>
    private static string MapSection(string system)
    {
        int start = system.IndexOf(Heading, StringComparison.Ordinal);
        Assert.True(start >= 2, "the system message has no repository map section");
        Assert.Equal("\n\n", system.Substring(start - 2, 2));
        string map = system[start..];
        Assert.EndsWith("\n", map);
        Assert.All(map[Heading.Length..].Split('\n', StringSplitOptions.RemoveEmptyEntries),
            line => Assert.Matches(EntryLine(), line));
        return map;
    }

    private int NamesIn(string map) => _names.Count(name => map.Contains($" function {name}\n", StringComparison.Ordinal));

    [Fact]
    public async Task ExplicitBudget_TheMapFitsTheTokenEstimate_ButNotTheSameNumberOfBytes()
    {
        WriteProjectSettings(30);

        var (_, system) = await RunOneShotAsync();

        string map = MapSection(system);
        Assert.InRange(TokenEstimator.Estimate(map), 1, 30);
        Assert.True(Encoding.UTF8.GetByteCount(map) > 30, $"map is {Encoding.UTF8.GetByteCount(map)} bytes");
        Assert.InRange(NamesIn(map), 1, _names.Count - 1);
    }

    [Fact]
    public async Task DefaultBudget_IsFourThousandNinetySixTokens_SoAMapOverThatManyBytesKeepsEveryDefinition()
    {
        WriteProjectSettings(repoMapTokens: null);

        var (_, system) = await RunOneShotAsync();

        string map = MapSection(system);
        Assert.True(Encoding.UTF8.GetByteCount(map) > 4096, $"map is {Encoding.UTF8.GetByteCount(map)} bytes");
        Assert.InRange(TokenEstimator.Estimate(map), 1, 4096);
        Assert.All(_names, name => Assert.Contains($" function {name}\n", map));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task ZeroOrLess_TurnsTheMapOff(int budget)
    {
        WriteProjectSettings(budget);

        var (_, system) = await RunOneShotAsync();

        Assert.DoesNotContain("Repository map", system);
        Assert.DoesNotContain("cn_def_", system);
    }

    [Fact]
    public async Task OldSettingsFile_LoadsUnchanged_AndItsValueIsNowTokens()
    {
        WriteProjectSettings(repoMapTokens: null);
        string userSettings = Path.Combine(UserRoot, "config", "codeninja", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(userSettings)!);
        File.WriteAllText(userSettings, """{"codeIntel":{"repoMapTokens":2048}}""");

        var (result, system) = await RunOneShotAsync();

        // RunOneShot already requires exit 0, which a settings error (exit 2) would fail.
        Assert.DoesNotContain("warning:", result.Stderr);
        string map = MapSection(system);
        Assert.InRange(TokenEstimator.Estimate(map), 1, 2048);
        // Read as bytes, 2048 would hold about 50 entries; read as tokens it holds about four times as many.
        Assert.True(Encoding.UTF8.GetByteCount(map) > 4 * 2048 - 64, $"map is {Encoding.UTF8.GetByteCount(map)} bytes");
        Assert.InRange(NamesIn(map), 1, _names.Count - 1);
    }

    /// <summary>Records the system message of every request and answers <c>ok</c>.</summary>
    private sealed class CapturingClient(List<string> systemMessages) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            lock (systemMessages) systemMessages.Add(messages.First(m => m.Role == ChatRole.System).Text);
            await Task.Yield();
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("ok")] };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
