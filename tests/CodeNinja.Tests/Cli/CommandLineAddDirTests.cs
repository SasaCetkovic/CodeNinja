using CodeNinja.Cli;
using CodeNinja.Config;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
///     <c>--add-dir</c> through <see cref="Program.Main" /> via <see cref="ProgramHarness" />: one-shot edit-mode writes
///     in added directories, <c>AGENTS.md</c> loading, repeatable and deduplicated flags, ignoring the project root,
///     exit code 2 for missing/file/blank paths (before <c>--worktree</c> creates anything), <c>--list-profiles</c>
///     ignoring <c>--add-dir</c>, <c>--resume --add-dir</c> merging onto saved directories, and <c>--help</c>.
/// </summary>
[Collection("SequentialCli")]
public sealed class CommandLineAddDirTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-cli-adddir-").FullName;
    private readonly string _repo;
    private readonly string _stateHome;
    private readonly string _extraA;
    private readonly string _extraB;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");

    public CommandLineAddDirTests()
    {
        string repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".codeninja"));
        TestGit.Run(repo, "init", "-q");
        File.WriteAllText(Path.Combine(repo, ".codeninja", "settings.json"), """
        {
            "defaultProfile": "mock",
            "providers": {
                "mock": {"endpoint": "https://mock.example.com", "apiKey": "mock-key"}
            },
            "profiles": [
                {"name": "mock", "type": "main", "provider": "mock", "model": "mock-model"}
            ]
        }
        """);
        File.WriteAllText(Path.Combine(repo, "README.md"), "hello\n");
        TestGit.Commit(repo);

        _repo = Path.GetFullPath(TestGit.Run(repo, "rev-parse", "--show-toplevel").Trim());
        string parent = Path.GetDirectoryName(_repo)!;
        _stateHome = Path.Combine(parent, "state");
        _extraA = Directory.CreateDirectory(Path.Combine(parent, "extra-a")).FullName;
        _extraB = Directory.CreateDirectory(Path.Combine(parent, "extra-b")).FullName;
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _repo);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
        }
    }

    private async Task<ProgramHarness.Result> RunAsync(string[] args,
        Func<IEnumerable<ChatMessage>, IAsyncEnumerable<ChatResponseUpdate>>? handler = null)
    {
        foreach (var extra in new[] { _extraA, _extraB })
        {
            Assert.Equal(0, (await ProgramHarness.RunAsync(["trust", "grant", extra], stateHome: _stateHome)).ExitCode);
        }

        return await ProgramHarness.RunAsync(args, clientFactory: _ => new MockChatClient(handler), stateHome: _stateHome);
    }

    private sealed class MockChatClient(Func<IEnumerable<ChatMessage>, IAsyncEnumerable<ChatResponseUpdate>>? handler) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotImplementedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            (handler ?? throw new InvalidOperationException("not called"))(messages);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> WriteThenAnswer(IEnumerable<ChatMessage> messages, string filePath, string callId = "call_w")
    {
        await Task.Yield();
        if (!messages.Any(m => m.Role == ChatRole.Tool && m.Contents.OfType<FunctionResultContent>().Any(r => r.CallId == callId)))
        {
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new FunctionCallContent(callId, "Write", new Dictionary<string, object?> { ["file_path"] = filePath, ["content"] = "ok\n" })]
            };
            yield break;
        }

        yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("done")] };
    }

    [Fact]
    public async Task AddDir_OneShotEditMode_AllowsWrite_LoadsInstructions_AndDeduplicates()
    {
        File.WriteAllText(Path.Combine(_extraA, "AGENTS.md"), "CLI extra A rules\n");
        string target = Path.Combine(_extraA, "out.txt");
        string? seenUser = null;

        var run = await RunAsync(
            ["--add-dir", _extraA, "--add-dir", _extraA, "--add-dir", _repo, "--mode", "edit", "-p", "write it"],
            messages =>
            {
                seenUser ??= messages.Last(m => m.Role == ChatRole.User).Text;
                return WriteThenAnswer(messages, target);
            });

        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Equal("done\n", run.Stdout);
        Assert.Equal("ok\n", File.ReadAllText(target));
        Assert.NotNull(seenUser);
        Assert.Contains("<cn-context kind=\"dirs\">", seenUser);
        Assert.Contains($"- {_extraA}", seenUser);
        Assert.DoesNotContain($"- {_repo}", seenUser);
        Assert.Contains("CLI extra A rules", seenUser);
    }

    [Fact]
    public async Task AddDir_InvalidPaths_ExitCode2_AndDoNotCreateWorktree()
    {
        string file = Path.Combine(_root, "not-a-dir.txt");
        File.WriteAllText(file, "x");
        string missing = Path.Combine(_root, "does-not-exist");

        var missingRun = await RunAsync(["--worktree", "w1", "--add-dir", missing, "-p", "hi"]);
        Assert.Equal(2, missingRun.ExitCode);
        Assert.Contains("directory does not exist:", missingRun.Stderr);
        Assert.DoesNotContain("worktree:", missingRun.Stderr);

        var fileRun = await RunAsync(["--add-dir", file, "-p", "hi"]);
        Assert.Equal(2, fileRun.ExitCode);
        Assert.Contains("not a directory:", fileRun.Stderr);

        var blankRun = await RunAsync(["--add-dir", "   ", "-p", "hi"]);
        Assert.Equal(2, blankRun.ExitCode);
        Assert.Contains("Directory path cannot be empty.", blankRun.Stderr);
    }

    [Fact]
    public async Task ListProfiles_IgnoresAddDir_AndHelpListsAddDir()
    {
        var list = await RunAsync(["--list-profiles", "--add-dir", Path.Combine(_root, "missing")]);
        Assert.Equal(0, list.ExitCode);
        Assert.Contains("Available model profiles:", list.Stdout);

        var help = await RunAsync(["--help"]);
        Assert.Equal(0, help.ExitCode);
        Assert.Contains("--add-dir <dir>", help.Stdout);
    }

    [Fact]
    public async Task ResumeWithAddDir_MergesExtraOntoSavedDirectories()
    {
        File.WriteAllText(Path.Combine(_extraA, "AGENTS.md"), "Rules A\n");
        File.WriteAllText(Path.Combine(_extraB, "AGENTS.md"), "Rules B\n");

        var first = await RunAsync(
            ["--add-dir", _extraA, "--mode", "edit", "-p", "first"],
            messages => WriteThenAnswer(messages, Path.Combine(_extraA, "a.txt")));
        Assert.True(first.ExitCode == 0, first.Stderr);

        string? resumedUser = null;
        var second = await RunAsync(
            ["--resume", "--add-dir", _extraB, "--mode", "edit", "-p", "second"],
            messages =>
            {
                resumedUser ??= messages.Last(m => m.Role == ChatRole.User).Text;
                return WriteThenAnswer(messages, Path.Combine(_extraB, "b.txt"), "call_w_b");
            });

        Assert.True(second.ExitCode == 0, second.Stderr);
        Assert.Equal("ok\n", File.ReadAllText(Path.Combine(_extraB, "b.txt")));
        Assert.NotNull(resumedUser);
        Assert.Contains($"- {_extraA}", resumedUser);
        Assert.Contains($"- {_extraB}", resumedUser);
        Assert.Contains("Rules B", resumedUser);
        // Rules A were already announced in the first run, so they are not re-sent.
        Assert.DoesNotContain("Rules A", resumedUser);
    }
}
