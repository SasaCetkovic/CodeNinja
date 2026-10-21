using System.Runtime.CompilerServices;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Session;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// <c>--resume</c> through <see cref="ProgramHarness"/> with a TTY stdin and no terminal: the resume path validates the
/// session, binds its profile, then skips the REPL because stdout is redirected. Sessions are recorded by real
/// <c>-p</c> runs.
/// </summary>
[Collection("SequentialCli")]
public sealed class CommandLineResumeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cn-cli-resume-" + Guid.NewGuid().ToString("N"));
    private readonly string _projectRoot;
    private readonly string _stateHome;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");

    public CommandLineResumeTests()
    {
        _projectRoot = Path.Combine(_root, "project");
        _stateHome = Path.Combine(_root, "state");
        Directory.CreateDirectory(Path.Combine(_projectRoot, ".codeninja"));
        WriteSettings("t");
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _projectRoot);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private string SessionFolder => SessionPaths.GetSessionFolder(_projectRoot, _stateHome);

    /// <summary>Project settings with the profile <c>t</c> and, as the default, <paramref name="defaultProfile"/>.</summary>
    private void WriteSettings(string defaultProfile)
    {
        var profiles = new[]
            {
                new { name = "t", type = "main", provider = "t", model = "tm" },
                new { name = defaultProfile, type = "main", provider = "d", model = "dm" }
            }
            // A later profile of the same name replaced the earlier one in the object form; names are unique in an array.
            .GroupBy(p => p.name).Select(g => g.Last()).ToArray();
        File.WriteAllText(Path.Combine(_projectRoot, ".codeninja", "settings.json"),
            JsonSerializer.Serialize(new
            {
                defaultProfile,
                providers = new { t = new { endpoint = "https://t.example.com", apiKey = "k" }, d = new { endpoint = "https://d.example.com", apiKey = "k" } },
                profiles
            }, TestJson.Options));
    }

    private Task<ProgramHarness.Result> RunAsync(params string[] args) =>
        ProgramHarness.RunAsync(args, clientFactory: _ => new AnsweringClient(), stateHome: _stateHome);

    /// <summary>Records a session with a <c>-p</c> run on the default profile <paramref name="profile"/> and returns its file.</summary>
    private async Task<string> RecordSessionAsync(string profile = "t")
    {
        WriteSettings(profile);
        var result = await RunAsync("-p", "hi");
        Assert.True(result.ExitCode == 0, result.Stderr);
        return SessionFiles.Single(SessionFolder);
    }

    // No session, an unknown id, a session another process holds, and a session whose recorded profile is gone from the
    // settings: exit 2 with a line that says which.
    [Theory]
    [InlineData("none", "no session")]
    [InlineData("unknown", "not found")]
    [InlineData("in use", "in use")]
    [InlineData("profile gone", "'vanished' not found")]
    public async Task Resume_Failures_Exit2_NamingTheReason(string failure, string reason)
    {
        string[] args = ["--resume"];
        IDisposable? held = null;
        switch (failure)
        {
            case "unknown":
                args = ["--resume", Guid.CreateVersion7().ToString()];
                break;
            case "in use":
                string path = await RecordSessionAsync();
                (held, _) = SessionStore.Open(path);
                args = ["--resume", SessionFiles.IdOf(path)];
                break;
            case "profile gone":
                string recorded = await RecordSessionAsync("vanished");
                WriteSettings("t");
                args = ["--resume", SessionFiles.IdOf(recorded)];
                break;
        }

        using (held)
        {
            var (exitCode, _, stderr) = await RunAsync(args);

            Assert.Equal(2, exitCode);
            Assert.Contains(reason, stderr);
        }
    }

    [Fact]
    public async Task Resume_WithProfileOverride_UsesItAndRecordsProfileEvent()
    {
        string path = await RecordSessionAsync("vanished");
        WriteSettings("t");

        var (exitCode, _, stderr) = await RunAsync("--resume", SessionFiles.IdOf(path), "--profile", "t");

        Assert.True(exitCode == 0, stderr);
        Assert.Contains(SessionFiles.Events(path, "profile"), e => e.GetProperty("name").GetString() == "t");
    }

    /// <summary>Answers every request with <c>ok</c>.</summary>
    private sealed class AnsweringClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
