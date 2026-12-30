using CodeNinja.Config;
using CodeNinja.Session;
using CodeNinja.Tests.Contracts;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

[Collection("SequentialCli")]
public sealed class CommandLineMovedSessionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-moved-").FullName;
    private readonly string? _originalProject = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private readonly ScriptedChatClient _client = new() { OnGetStreamingResponse = (_, _) => Answer() };
    private readonly string _id = Guid.CreateVersion7().ToString();
    private string Old => Path.Combine(_root, "old project");
    private string New => Path.Combine(_root, "new project");
    private string Extra => Path.Combine(_root, "extra");
    private string User => Path.Combine(_root, "user");
    private string State => Path.Combine(User, "state");
    private string Destination => SessionPaths.GetSessionFolder(New, State);

    public CommandLineMovedSessionTests()
    {
        Directory.CreateDirectory(Old);
        Directory.CreateDirectory(Extra);
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Old);
        var config = Directory.CreateDirectory(Path.Combine(User, "config", "codeninja"));
        File.WriteAllText(Path.Combine(config.FullName, "settings.json"), """
            {"defaultProfile":"safe","providers":{"mock":{"endpoint":"https://mock.invalid","apiKey":"dummy"}},
             "profiles":[{"name":"safe","type":"main","provider":"mock","model":"scripted"}]}
            """);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProject);
        Directory.Delete(_root, recursive: true);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Answer()
    {
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, "continued");
    }

    private Task<ProgramHarness.Result> RunAsync(string[] args, string[]? lines = null) =>
        ProgramHarness.RunAsync(args, typedLines: lines, clientFactory: _ => _client, userRoot: User, trustProject: false);

    // No new metadata, prompt provenance or other marker tying the transcript to a particular checkout.
    private string RecordAndMove(bool restricted = false, string? fault = null, bool extra = false)
    {
        var folder = SessionPaths.GetSessionFolder(Old, State) + (restricted ? ".restricted" : "");
        var hashes = PrefixHashes.Compute([], new PrefixParts("variant", "old"));
        var header = new SessionHeader(fault == "id" ? Guid.CreateVersion7().ToString() : _id,
            fault == "root" ? Extra : Old, "previous", hashes, fault == "child" ? "parent" : null);
        using (var store = SessionStore.Create(folder, _id, () => header, new string('d', 40)))
        {
            store.AppendModeEvent("edit");
            if (fault != "profile") store.AppendTransitionEvents("safe", null);
            store.AppendChildSpawnedEvent(_id + ".1", "agent-call");
            store.AppendGoalEvent("old goal", null);
            if (extra) store.AppendDirsEvent([ProjectTrust.Canonical(Extra)]);
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "an old question")));
            store.AppendUnit(new AssistantExchangeUnit(new ChatMessage(ChatRole.Assistant, "an old answer")));
            if (fault == "removed") store.AppendDirsEvent([]);
        }
        var path = SessionStore.PathFor(folder, _id);
        if (fault == "tail") File.AppendAllText(path, "{torn");
        Directory.Move(Old, New);
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", New);
        return path;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResumesLegacyHistoryHere_UnderAFreshDurableIdentity(bool restricted)
    {
        var source = RecordAndMove(restricted);
        var original = File.ReadAllBytes(source);
        File.WriteAllText(Path.ChangeExtension(source, ".usage"), "do not inherit");
        File.WriteAllText(Path.ChangeExtension(source, ".1.jsonl"), "child");
        var folder = Destination + (restricted ? ".restricted" : "");
        var flag = restricted ? "--restricted" : "--trust-project";
        Assert.Equal(2, (await RunAsync([flag, "--resume", _id])).ExitCode);
        Assert.Equal(2, (await RunAsync([flag, "--resume"])).ExitCode);
        var moved = await RunAsync([flag, "--resume", _id, "--moved-from", Old], ["/exit"]);
        Assert.True(moved.ExitCode == 0, moved.Stderr);
        Assert.Empty(_client.RequestsReceived);
        var copy = SessionFiles.Single(folder);
        var newId = SessionFiles.IdOf(copy);
        Assert.NotEqual(_id, newId);
        Assert.Contains("an old answer", moved.Stdout);
        Assert.Contains($"--resume {newId}", moved.Stdout);
        Assert.False(File.Exists(Path.ChangeExtension(copy, ".usage")));
        Assert.False(File.Exists(Path.ChangeExtension(copy, ".1.jsonl")));
        Assert.Empty(SessionFiles.Events(copy, "childSpawned"));
        var (store, loaded) = SessionStore.Open(copy);
        using (store)
        {
            Assert.Equal(newId, loaded.Header.SessionId);
            Assert.Equal(New, loaded.Header.Cwd);
            Assert.Equal("safe", loaded.ProfileName);
            Assert.Equal("ask", loaded.Mode);
            Assert.Null(loaded.BaselineTree);
            Assert.Null(loaded.Goal);
            Assert.True(loaded.PendingCopy);
        }

        var resumed = await RunAsync([flag, "--resume", newId, "-p", "now here"]);
        Assert.True(resumed.ExitCode == 0, resumed.Stderr);
        var messages = Assert.Single(_client.RequestsReceived);
        Assert.Contains(messages, m => m.Text == "an old question");
        Assert.Contains("now here", messages.Last().Text);
        Assert.Contains("ask", messages.Last().Text);
        Assert.Equal("continued", SessionFiles.Transcript(copy).Last().Text);
        Assert.Equal(original, File.ReadAllBytes(source));
        Assert.False(Directory.Exists(Old));
    }

    [Fact]
    public async Task OneShot_RechecksHistoricalGrants_WithoutRestoringActiveScope()
    {
        var source = RecordAndMove(extra: true);
        Assert.Equal(0, (await RunAsync(["trust", "grant", Extra])).ExitCode);
        var result = await RunAsync(["--trust-project", "--resume", _id, "--moved-from", Old, "-p", "new prompt"]);
        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Equal("continued\n", result.Stdout);
        var copy = SessionFiles.Single(Destination);
        var id = SessionFiles.IdOf(copy);
        Assert.Contains($"--resume {id} (repeat --trust-project for one-time trust)", result.Stderr);
        var messages = Assert.Single(_client.RequestsReceived);
        Assert.Contains("No additional directories are active", messages.Last().Text);
        Assert.Equal(0, (await RunAsync(["trust", "revoke", Extra])).ExitCode);
        var denied = await RunAsync(["--trust-project", "--resume", id, "-p", "never sent"]);
        Assert.Equal(2, denied.ExitCode);
        Assert.Contains("separate trust", denied.Stderr);
        Assert.Single(_client.RequestsReceived);
        Assert.Equal(2, SessionFiles.Transcript(source).Count);
    }

    [Theory]
    [InlineData("locked", "in use")]
    [InlineData("tail", "Incomplete")]
    [InlineData("id", "mismatch")]
    [InlineData("root", "does not match")]
    [InlineData("child", "mismatch")]
    [InlineData("profile", "not found")]
    [InlineData("removed", "separate trust")]
    public async Task Failure_LeavesOriginalIntactAndNoNewSession(string fault, string reason)
    {
        var path = RecordAndMove(fault: fault, extra: fault == "removed");
        var original = File.ReadAllBytes(path);
        using (fault == "locked" ? File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None) : null)
        {
            var result = await RunAsync(["--trust-project", "--resume", _id, "--moved-from", Old, "-p", "never sent"]);
            Assert.Equal(2, result.ExitCode);
            Assert.Contains(reason, result.Stderr);
        }
        Assert.Empty(_client.RequestsReceived);
        Assert.Empty(SessionFiles.All(Destination));
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NoFallbackOrGrantTransfer(bool restricted)
    {
        Assert.Equal(0, (await RunAsync(["trust", "grant"])).ExitCode);
        RecordAndMove(restricted);
        string[] args = ["--resume", _id, "--moved-from", Old, "-p", "not sent"];
        var result = await RunAsync(restricted ? ["--trust-project", .. args] : args);
        Assert.Equal(2, result.ExitCode);
        Assert.Contains(restricted ? "trusted storage" : "restricted storage", result.Stderr);
        Assert.Empty(_client.RequestsReceived);
        Assert.Empty(SessionFiles.All(Destination));
        Assert.Empty(SessionFiles.All(Destination + ".restricted"));
    }

    [Search.SymlinkFact]
    public async Task ReusedOldName_ResolvesTheParentButNotTheReplacementLeaf()
    {
        RecordAndMove(restricted: true);
        var alias = Directory.CreateSymbolicLink(Path.Combine(_root, "parent alias"), _root).FullName;
        Directory.CreateDirectory(Old);
        var redirect = Directory.CreateSymbolicLink(Path.Combine(_root, "other"), Old).FullName;
        var denied = await RunAsync(["--restricted", "--resume", _id, "--moved-from", redirect, "-p", "never sent"]);
        Assert.Equal(2, denied.ExitCode);
        Assert.Contains("not found", denied.Stderr);
        Assert.Empty(_client.RequestsReceived);

        var oldName = Path.Combine(alias, Path.GetFileName(Old));
        var result = await RunAsync(["--restricted", "--resume", _id, "--moved-from", oldName, "-p", "continue"]);
        Assert.True(result.ExitCode == 0, result.Stderr);
        var copy = SessionFiles.Single(Destination + ".restricted");
        Assert.Contains($"--restricted --resume {SessionFiles.IdOf(copy)}", result.Stderr);
    }

    [Search.SymlinkFact]
    public async Task ReusedOldName_CannotSupplyItsOwnRestrictedStorageThroughAnAlias()
    {
        RecordAndMove(restricted: true);
        var alias = Directory.CreateSymbolicLink(Path.Combine(_root, "parent alias"), _root).FullName;
        Directory.CreateDirectory(Old);
        var state = Path.Combine(Old, "state");
        Directory.Move(State, state);
        Directory.CreateSymbolicLink(State, state);
        var oldName = Path.Combine(alias, Path.GetFileName(Old));
        var result = await RunAsync(["--restricted", "--resume", _id, "--moved-from", oldName, "-p", "never sent"]);
        Assert.Equal(2, result.ExitCode);
        Assert.Contains("outside the project", result.Stderr);
        Assert.Empty(SessionFiles.All(Destination + ".restricted"));
        Assert.Empty(_client.RequestsReceived);
    }

    [Fact]
    public async Task CopyIsNotDiscoverableWhileBindingTheProvider()
    {
        var path = RecordAndMove(restricted: true);
        var original = File.ReadAllBytes(path);
        var folder = Destination + ".restricted";
        IReadOnlyList<string>? visible = null;
        var placeholder = true;
        var result = await ProgramHarness.RunAsync(["--restricted", "--resume", _id, "--moved-from", Old],
            userRoot: User, trustProject: false, clientFactory: _ =>
            {
                if (placeholder)
                {
                    placeholder = false;
                    return _client;
                }
                visible = SessionFiles.All(folder);
                throw new InvalidOperationException("failed to bind");
            });
        Assert.Equal(2, result.ExitCode);
        Assert.Contains("failed to bind", result.Stderr);
        Assert.NotNull(visible);
        Assert.Empty(visible);
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
        Assert.Empty(SessionFiles.All(folder));
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Search.SymlinkFact]
    public async Task CannotRedirectSourceOrDestinationAcrossTrustPartitions()
    {
        var path = RecordAndMove();
        var oldRestricted = Directory.CreateDirectory(Path.GetDirectoryName(path) + ".restricted").FullName;
        File.CreateSymbolicLink(SessionStore.PathFor(oldRestricted, _id), path);
        Directory.CreateDirectory(Destination + ".restricted");
        Directory.CreateSymbolicLink(Destination, Destination + ".restricted");
        foreach (var flag in new[] { "--restricted", "--trust-project" })
        {
            var result = await RunAsync([flag, "--resume", _id, "--moved-from", Old]);
            Assert.Equal(2, result.ExitCode);
            Assert.Contains("link", result.Stderr);
        }
        Assert.Empty(SessionFiles.All(Destination));
    }

    [Fact]
    public async Task RequiresAnExplicitRootIdAndAbsolutePreviousPath()
    {
        RecordAndMove();
        Assert.Equal(2, (await RunAsync(["--moved-from", Old])).ExitCode);
        Assert.Equal(2, (await RunAsync(["--resume", "--moved-from", Old])).ExitCode);
        Assert.Equal(2, (await RunAsync(["--resume", _id + ".1", "--moved-from", Old])).ExitCode);
        Assert.Equal(2, (await RunAsync(["--resume", _id, "--moved-from", "../old"])).ExitCode);
        Assert.Equal(2, (await RunAsync(["--resume", _id, "--moved-from", Old, "-w", "other"])).ExitCode);
        Assert.Equal(2, (await RunAsync(["--resume", _id, "--moved-from", New])).ExitCode);
        Assert.Empty(_client.RequestsReceived);
    }
}
