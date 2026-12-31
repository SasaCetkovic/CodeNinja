using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Session;
using CodeNinja.Tests.Contracts;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace CodeNinja.Tests.Cli;

[Collection("SequentialCli")]
public sealed class SessionRecoveryTests : IDisposable
{
    private static readonly PrefixHashes Hashes = PrefixHashes.Compute([], new PrefixParts("variant", "recorded"));
    private readonly string _root = Directory.CreateTempSubdirectory("cn-recover-").FullName;
    private readonly string? _originalProject = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private readonly ScriptedChatClient _client = new() { OnGetStreamingResponse = (_, _) => Answer() };
    private readonly string _id = Guid.CreateVersion7().ToString();
    private string Project => Path.Combine(_root, "project");
    private string State => Path.Combine(_root, "state");
    private string User => Path.Combine(_root, "user");
    private string Trusted => SessionPaths.GetSessionFolder(Project, State);
    private string Restricted => Trusted + ".restricted";
    private string Extra => Path.Combine(_root, "extra");
    private string Marker => Path.Combine(Project, "marker");

    public SessionRecoveryTests()
    {
        Directory.CreateDirectory(Project);
        Directory.CreateDirectory(Extra);
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Project);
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

    private Task<ProgramHarness.Result> RunAsync(string[] args, string? answer = null, string? stdin = null) =>
        ProgramHarness.RunAsync(args, pipedStdin: stdin, clientFactory: _ => _client,
            stateHome: State, userRoot: User, trustProject: false, trustAnswer: answer);

    private string Record(string folder, string? fault = null, bool extra = false)
    {
        var path = SessionStore.PathFor(folder, _id);
        var header = new SessionHeader(fault == "id" ? Guid.CreateVersion7().ToString() : _id,
            fault == "root" ? Extra : Project, fault == "blank profile" ? " \t" : "initial", Hashes, fault == "child" ? "parent" : null);
        using (var store = SessionStore.Create(folder, _id, () => header, new string('d', 40)))
        {
            store.AppendModeEvent("edit");
            if (fault != "blank profile") store.AppendTransitionEvents("safe", null);
            store.AppendGoalEvent("active goal", null);
            store.AppendChildSpawnedEvent(_id + ".1", "child-call");
            if (extra) store.AppendDirsEvent([ProjectTrust.Canonical(Extra)]);
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "the operator prompt")));
            if (fault != "no exchange")
            {
                var assistant = new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("write", "Write", new Dictionary<string, object?> { ["file_path"] = Marker, ["content"] = "replayed" }),
                     new FunctionCallContent("read", "Read")]);
                store.AppendUnit(new AssistantExchangeUnit(assistant,
                    [new ChatMessage(ChatRole.Tool, [new FunctionResultContent("read", "opaque result")]),
                     new ChatMessage(ChatRole.Tool, [new FunctionResultContent("write", "done")])]));
                store.AppendUnit(new AssistantExchangeUnit(new ChatMessage(ChatRole.Assistant,
                    [new TextReasoningContent("private reasoning"), new TextContent("good\u001b[0m\nanswer")])));
            }
            if (extra && fault == "removed") store.AppendDirsEvent([]);
        }
        if (fault == "header") File.WriteAllText(path, "not-json\n");
        if (fault != "intact") File.AppendAllText(path, "{damaged record\n{\"t\":\"event\",\"kind\":\"profile\",\"name\":\"later\"}\n");
        return path;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfirmedCopy_IsIndependentlyResumableWithoutReplayingActions(bool trusted)
    {
        var folder = trusted ? Trusted : Restricted;
        var path = Record(folder, extra: trusted);
        if (trusted) Assert.Equal(0, (await RunAsync(["trust", "grant", Extra])).ExitCode);
        var original = File.ReadAllBytes(path);
        File.WriteAllText(Path.ChangeExtension(path, ".usage"), "never copied");
        var poison = Path.Combine(Directory.CreateDirectory(Path.Combine(Project, ".codeninja")).FullName, "settings.json");
        File.WriteAllText(poison, "not valid: must not even be parsed");
        var flag = trusted ? "--trust-project" : "--restricted";
        var result = await RunAsync(["session", "recover", _id, flag], "yes\n");
        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Empty(_client.RequestsReceived);
        Assert.Contains("good_[0m answer", result.Stdout);
        Assert.Contains("2 lines,", result.Stdout);
        Assert.DoesNotContain("private reasoning", result.Stdout);
        Assert.DoesNotContain("opaque result", result.Stdout);
        Assert.DoesNotContain("damaged record", result.Stdout);
        Assert.DoesNotContain('\u001b', result.Stdout);
        Assert.False(File.Exists(Marker));
        Assert.Equal(original, File.ReadAllBytes(path));
        var copy = Assert.Single(SessionFiles.All(folder), p => p != path);
        var id = SessionFiles.IdOf(copy);
        if (trusted)
        {
            Assert.Contains("add --trust-project only after reviewing", result.Stdout);
            Assert.EndsWith($"Resume with: codeninja --resume {id}\n", result.Stdout);
        }
        else
        {
            Assert.EndsWith($"Resume with: codeninja --restricted --resume {id}\n", result.Stdout);
            Assert.DoesNotContain("--trust-project", result.Stdout);
        }
        Assert.False(File.Exists(Path.ChangeExtension(copy, ".usage")));
        Assert.DoesNotContain("childSpawned", File.ReadAllText(copy));
        var (store, loaded) = SessionStore.Open(copy);
        using (store)
        {
            Assert.Equal("safe", loaded.ProfileName);
            Assert.Equal(Hashes, loaded.Prefix);
            Assert.Equal("ask", loaded.Mode);
            Assert.Null(loaded.BaselineTree);
            Assert.Null(loaded.Header.ParentId);
            Assert.Null(loaded.Goal);
            Assert.Empty(loaded.AdditionalDirectories ?? []);
            Assert.True(loaded.PendingCopy);
            Assert.Equal(3, loaded.Units.Count);
            Assert.Equal(2, Assert.IsType<AssistantExchangeUnit>(loaded.Units[1]).FunctionResults.Count);
        }

        File.Delete(poison);
        var resumed = await RunAsync([flag, "--resume", id, "-p", "check current state"]);
        Assert.True(resumed.ExitCode == 0, resumed.Stderr);
        var request = Assert.Single(_client.RequestsReceived);
        var contents = request.SelectMany(m => m.Contents).ToList();
        Assert.Equal(["write", "read"], contents.OfType<FunctionCallContent>().Select(c => c.CallId));
        Assert.Equal(["read", "write"], contents.OfType<FunctionResultContent>().Select(c => c.CallId));
        Assert.Contains("ask", request.Last().Text);
        if (trusted) Assert.Contains("No additional directories are active", request.Last().Text);
        Assert.False(File.Exists(Marker));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal("continued", SessionFiles.Transcript(copy).Last().Text);
        if (!trusted) return;

        Assert.Equal(0, (await RunAsync(["trust", "revoke", Extra])).ExitCode);
        var blocked = await RunAsync([flag, "--resume", id, "-p", "do not send"]);
        Assert.Equal(2, blocked.ExitCode);
        Assert.Contains("separate trust", blocked.Stderr);
        Assert.Single(_client.RequestsReceived);
    }

    [Theory]
    [InlineData("no\n", null)]
    [InlineData("\n", null)]
    [InlineData("", null)]
    [InlineData(null, "yes\n")]
    public async Task NoAffirmativeTerminalConfirmation_OnlyPreviews(string? answer, string? pipe)
    {
        var path = Record(Restricted);
        var original = File.ReadAllBytes(path);
        var result = await RunAsync(["session", "recover", _id], answer, pipe);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Last complete exchange", result.Stdout);
        Assert.Contains("Omit lines", result.Stdout);
        Assert.Equal(path, Assert.Single(Directory.GetFiles(Restricted)));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Empty(_client.RequestsReceived);
    }

    [Theory]
    [InlineData("header", "header")]
    [InlineData("blank profile", "header")]
    [InlineData("no exchange", "No complete exchange")]
    [InlineData("intact", "intact")]
    [InlineData("id", "identity")]
    [InlineData("root", "identity")]
    [InlineData("child", "identity")]
    [InlineData("locked", "in use")]
    [InlineData("removed", "separate trust")]
    public async Task RefusesUnrecoverableOrUnauthorizedSourcesBeforePreview(string fault, string reason)
    {
        var path = Record(Trusted, fault, extra: fault == "removed");
        var original = File.ReadAllBytes(path);
        using (fault == "locked" ? File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None) : null)
        {
            var result = await RunAsync(["session", "recover", _id, "--trust-project"], "yes\n");
            Assert.Equal(2, result.ExitCode);
            Assert.Contains(reason, result.Stderr);
            Assert.Empty(result.Stdout);
        }
        Assert.Equal(path, Assert.Single(Directory.GetFiles(Trusted)));
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task ResumeDiagnosticPointsToReadOnlyRecoveryInTheSameStore()
    {
        var path = Record(Restricted);
        var original = File.ReadAllBytes(path);
        var result = await RunAsync(["--restricted", "--resume", _id, "-p", "never sent"]);
        Assert.Equal(2, result.ExitCode);
        Assert.Contains($"codeninja session recover {_id} --restricted", result.Stderr);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Empty(_client.RequestsReceived);
    }

    [Fact]
    public async Task RecoveryPreservesInterruptionEvenOnTheLastUnit()
    {
        var path = Record(Restricted, "intact");
        var opened = SessionStore.Open(path);
        using (opened.Store) opened.Store.AppendTurnInterrupted();
        File.AppendAllText(path, "not json\nmore damage\n");
        var result = await RunAsync(["session", "recover", _id], "yes\n");
        Assert.True(result.ExitCode == 0, result.Stderr);
        var copy = SessionStore.Open(Assert.Single(SessionFiles.All(Restricted), p => p != path));
        using (copy.Store) Assert.False(Assert.Single(copy.Store.ReadTurns().Turns).Complete);
    }

    [Fact]
    public async Task CannotReadAProjectControlledRestrictedStore()
    {
        var state = Path.Combine(Project, "state");
        var folder = SessionPaths.GetSessionFolder(Project, state) + ".restricted";
        var path = Record(folder);
        var result = await ProgramHarness.RunAsync(["session", "recover", _id], trustAnswer: "yes\n", stateHome: state, userRoot: User, trustProject: false);
        Assert.Equal(2, result.ExitCode);
        Assert.Empty(result.Stdout);
        Assert.Equal(path, Assert.Single(Directory.GetFiles(folder)));
    }

    [Search.SymlinkFact]
    public async Task RefusesLinksBetweenTrustedAndRestrictedSessions()
    {
        var path = Record(Trusted);
        Directory.CreateDirectory(Restricted);
        var link = SessionStore.PathFor(Restricted, _id);
        File.CreateSymbolicLink(link, path);
        var result = await RunAsync(["session", "recover", _id], "yes\n");
        Assert.Equal(2, result.ExitCode);
        Assert.Contains("link", result.Stderr);
        Assert.Empty(result.Stdout);
        Assert.Equal(link, Assert.Single(Directory.GetFiles(Restricted)));
        Assert.Equal(path, Assert.Single(Directory.GetFiles(Trusted)));
    }

    [Fact]
    public async Task TrustAndRestrictions_SelectOnlyOneDomain()
    {
        var path = Record(Trusted);
        Assert.Equal(2, (await RunAsync(["session", "recover", _id], "yes\n")).ExitCode);
        Assert.Equal(0, (await RunAsync(["trust", "grant"])).ExitCode);
        Assert.Equal(2, (await RunAsync(["session", "recover", _id, "--restricted"], "yes\n")).ExitCode);
        Assert.Equal(2, (await RunAsync(["session", "recover", _id, "--restricted", "--trust-project"], "yes\n")).ExitCode);
        Assert.Equal(2, (await RunAsync(["session", "recover", "../" + _id], "yes\n")).ExitCode);
        Assert.Equal(2, (await RunAsync(["session", "recover", _id + ".1"], "yes\n")).ExitCode);
        Assert.Equal(path, SessionFiles.Single(Trusted));
        Assert.Empty(SessionFiles.All(Restricted));
        Assert.Equal(0, (await RunAsync(["session", "recover", _id], "yes\n")).ExitCode);
        Assert.Equal(2, SessionFiles.All(Trusted).Count);
    }

    [Theory]
    [InlineData("cancel", 1)]
    [InlineData("project", 2)]
    [InlineData("directory", 2)]
    public async Task RechecksTrustAndCancellationAfterConfirmation(string action, int code)
    {
        var path = Record(Trusted, extra: true);
        var original = File.ReadAllBytes(path);
        Assert.Equal(0, (await RunAsync(["trust", "grant"])).ExitCode);
        Assert.Equal(0, (await RunAsync(["trust", "grant", Extra])).ExitCode);
        using var cts = new CancellationTokenSource();
        var result = await ProgramHarness.RunAsync(["session", "recover", _id], stateHome: State, userRoot: User,
            trustProject: false, cancellationToken: cts.Token, configureServices: services =>
                services.AddSingleton<IStandardStreams>(new ConfirmingStreams(() =>
                {
                    if (action == "cancel") cts.Cancel();
                    else ProjectTrust.Set(action == "directory" ? Extra : Project, false);
                })));
        Assert.Contains("Type 'yes'", result.Stdout);
        Assert.Equal(code, result.ExitCode);
        Assert.Equal(path, Assert.Single(Directory.GetFiles(Trusted)));
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    private sealed class ConfirmingStreams(Action confirm) : StringReader("yes\n"), IStandardStreams
    {
        public TextReader In => this;
        public TextWriter Out => Console.Out;
        public TextWriter Error => Console.Error;
        public bool IsInputRedirected => false;
        public bool IsOutputRedirected => false;
        public Stream OpenStandardInput() => throw new NotSupportedException();
        public Stream OpenStandardOutput() => throw new NotSupportedException();
        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            confirm();
            return ValueTask.FromResult<string?>("yes");
        }
    }
}
