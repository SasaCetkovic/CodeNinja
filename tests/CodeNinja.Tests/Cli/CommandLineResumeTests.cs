using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Session;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Cli;

[Collection("SequentialCli")]
public sealed class CommandLineResumeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cn-cli-resume-" + Guid.NewGuid().ToString("N"));
    private readonly string _projectRoot;
    private readonly string _stateHome;
    private readonly string? _originalStateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private readonly HermeticUserConfig _userConfig;

    public CommandLineResumeTests()
    {
        _projectRoot = Path.Combine(_root, "project");
        _stateHome = Path.Combine(_root, "state");
        Directory.CreateDirectory(Path.Combine(_projectRoot, ".codeninja"));
        File.WriteAllText(Path.Combine(_projectRoot, ".codeninja", "settings.json"), """
        {
            "defaultProfile": "t",
            "profiles": {
                "t": { "modelId": "tm", "provider": { "endpoint": "https://t.example.com", "apiKey": "k" } }
            }
        }
        """);
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _projectRoot);
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", _stateHome);
        _userConfig = new HermeticUserConfig(_root);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", _originalStateHome);
        _userConfig.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private string SessionFolder => SessionPaths.GetSessionFolder(_projectRoot, _stateHome);

    private string PersistSession()
    {
        string id = Guid.CreateVersion7().ToString();
        using var store = SessionStore.Create(SessionFolder, id,
            () => new SessionHeader(id, _projectRoot, "t", PrefixHashes.Compute([], "", "")));
        store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));
        return id;
    }

    // TTY stdin and no terminal: the resume path validates, then skips the REPL because stdout is redirected.
    private async Task<(int ExitCode, string Stderr)> RunMainAsync(params string[] args)
    {
        var result = await ProgramHarness.RunAsync(args, stateHome: _stateHome);
        return (result.ExitCode, result.Stderr);
    }

    [Theory]
    [InlineData(new string[0], false, null, null)]
    [InlineData(new[] { "--resume" }, true, null, null)]
    [InlineData(new[] { "--resume", "0199a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b" }, true, "0199a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b", null)]
    [InlineData(new[] { "--resume", "--profile", "t" }, true, null, "t")]
    public async Task ResumeOption_IsParsedWithZeroOrOneValue(string[] args, bool resume, string? resumeId, string? profileName)
    {
        CliRequest? captured = null;
        var root = CommandLineBuilder.BuildRootCommand((request, _) => { captured = request; return Task.FromResult(7); });

        int exitCode = await root.Parse(args).InvokeAsync();

        Assert.Equal(7, exitCode);
        Assert.NotNull(captured);
        Assert.Equal(resume, captured!.Resume);
        Assert.Equal(resumeId, captured.ResumeId);
        Assert.Equal(profileName, captured.ProfileName);
        Assert.Equal(_projectRoot, captured.ProjectRoot);
    }

    [Fact]
    public async Task Resume_NoSession_Exits2()
    {
        var (exitCode, stderr) = await RunMainAsync("--resume");
        Assert.Equal(2, exitCode);
        Assert.Contains("no session to resume", stderr);
    }

    [Fact]
    public async Task Resume_UnknownId_Exits2()
    {
        string id = Guid.CreateVersion7().ToString();
        var (exitCode, stderr) = await RunMainAsync("--resume", id);
        Assert.Equal(2, exitCode);
        Assert.Contains($"session not found: {id}", stderr);
    }

    [Fact]
    public async Task Resume_Latest_Succeeds()
    {
        PersistSession();
        var (exitCode, stderr) = await RunMainAsync("--resume");
        Assert.True(exitCode == 0, stderr);
    }

    [Fact]
    public async Task Resume_LockedSession_Exits2WithSessionInUse()
    {
        string id = PersistSession();
        var (store, _) = SessionStore.Open(SessionStore.PathFor(SessionFolder, id));
        using (store)
        {
            var (exitCode, stderr) = await RunMainAsync("--resume", id);
            Assert.Equal(2, exitCode);
            Assert.Contains("session in use", stderr);
        }
    }

    [Fact]
    public async Task Resume_RecordedProfileMissing_Exits2ListingProfiles()
    {
        string id = Guid.CreateVersion7().ToString();
        using (var store = SessionStore.Create(SessionFolder, id,
            () => new SessionHeader(id, _projectRoot, "vanished", PrefixHashes.Compute([], "", ""))))
        {
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));
        }

        var (exitCode, stderr) = await RunMainAsync("--resume", id);
        Assert.Equal(2, exitCode);
        Assert.Contains("'vanished' not found", stderr);
        Assert.Contains("t", stderr);
    }

    [Fact]
    public async Task Resume_WithProfileOverride_UsesItAndRecordsProfileEvent()
    {
        string id = Guid.CreateVersion7().ToString();
        using (var store = SessionStore.Create(SessionFolder, id,
            () => new SessionHeader(id, _projectRoot, "vanished", PrefixHashes.Compute([], "", ""))))
        {
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));
        }

        var (exitCode, stderr) = await RunMainAsync("--resume", id, "--profile", "t");
        Assert.True(exitCode == 0, stderr);

        var events = File.ReadAllLines(SessionStore.PathFor(SessionFolder, id))
            .Select(l => System.Text.Json.JsonDocument.Parse(l).RootElement)
            .Where(e => e.GetProperty("t").GetString() == "event" && e.GetProperty("kind").GetString() == "profile");
        Assert.Contains(events, e => e.GetProperty("name").GetString() == "t");
    }
}
