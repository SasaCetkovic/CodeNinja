using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tests.Contracts;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

[Collection("SequentialCli")]
public sealed class ReplBranchTests : IDisposable
{
    private static readonly Profile Primary = new("p", Model: "m", Endpoint: "https://example.invalid", ApiKey: "fixture", PromptVariant: "glm");
    private readonly string _root = ProjectTrust.Canonical(Directory.CreateTempSubdirectory("cn-branch-").FullName);
    private readonly string? _previousProject = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private readonly string? _previousState = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
    private readonly HermeticUserConfig _home;
    private readonly ScriptedChatClient _client = new();
    private readonly StringWriter _out = new();
    private readonly StringWriter _error = new();
    private string Project => Path.Combine(_root, "project");
    private string Sessions => Path.Combine(_root, "sessions");
    private Repl _active = null!;

    private string TranscriptHash()
    {
        var history = _active.ReadTurns();
        return history.Fingerprint(history.SourceLength);
    }

    public ReplBranchTests()
    {
        _home = new HermeticUserConfig(_root);
        Directory.CreateDirectory(Project);
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Project);
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", Path.Combine(_root, "state"));
        _client.OnGetStreamingResponse = (_, _) => Reply($"answer-{_client.RequestsReceived.Count}");
    }

    public void Dispose()
    {
        _home.Dispose();
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _previousProject);
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", _previousState);
        TestGit.DeleteTempTree(_root);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Reply(string text)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, text);
    }

    private sealed class Input(string script, Action<string>? before) : StringReader(script)
    {
        public override string? ReadLine()
        {
            var line = base.ReadLine();
            if (line != null) before?.Invoke(line);
            return line;
        }
    }

    private async Task Run(string script, string? resume = null, string? profile = null, bool restricted = false,
        Func<string, bool>? trusted = null, Action<string>? before = null, Func<Profile, IChatClient>? factory = null,
        Hooks? hooks = null, bool refuseResume = false)
    {
        var settings = new Settings(DefaultProfile: "p", Profiles: [Primary, Primary with { Name = "q", Model = "different" }],
            Jev: new JevSettings(ApiKey: ""), Hooks: hooks?.Settings) { Restricted = restricted };
        var terminal = new ConsoleTerminal(new Input(script, before), _out, _error, width: 120);
        await using var repl = await TestRepl.CreateAsync(Project, settings, Primary, terminal, new ReplOptions
        {
            SessionFolder = Sessions, ProfileName = "p", InitialMode = AgentMode.Edit, ClientFactory = factory ?? (_ => _client),
            AdditionalDirectoryTrusted = trusted ?? (_ => false), UserHomeOverride = _home.Home, XdgConfigHomeOverride = _home.ConfigHome,
            HookExecutor = hooks
        });
        _active = repl;
        if (resume != null)
        {
            Assert.Equal(!refuseResume, await repl.ResumeAsync(SessionFiles.IdOf(resume), profile));
            if (refuseResume) return;
        }
        Assert.Equal(0, await repl.RunAsync());
    }

    private string Other(string source) => Assert.Single(SessionFiles.All(Sessions), path => path != source);
    private static IEnumerable<string> History(IEnumerable<ChatMessage> request) =>
        Repl.ExtractPromptHistory(request.ToArray()).Select(p => p.Trim());

    [Fact]
    public async Task FiveTurns_BranchAtThree_IsIndependentAndUsesCurrentFilesAsItsBaseline()
    {
        var file = Path.Combine(Project, "file.txt");
        TestGit.Run(Project, "init", "-q");
        File.WriteAllText(file, "original");
        TestGit.Commit(Project);
        File.WriteAllText(file, "staged");
        TestGit.Run(Project, "add", "file.txt");
        var fingerprint = TestGit.Fingerprint(Project);
        var source = "";
        var snapshot = "";
        await Run("one\ntwo\nthree\nfour\nfive\n/ask\n/fork 3\n/usage\n/diff\nbranch six\n", before: line =>
        {
            if (line != "/fork 3") return;
            source = SessionFiles.Single(Sessions);
            snapshot = TranscriptHash();
            File.WriteAllText(file, "current unstaged");
        });
        var branch = Other(source);
        Assert.Equal(snapshot, WorkingTreeSnapshots.Digest(File.ReadAllBytes(source)));
        Assert.Equal(fingerprint, TestGit.Fingerprint(Project));
        Assert.Equal("current unstaged", File.ReadAllText(file));
        Assert.Contains("Both sessions share the current files", _out.ToString());
        Assert.Contains("No changes since the session started.", _out.ToString());
        Assert.Contains("No usage recorded for this session.", _out.ToString());
        Assert.DoesNotContain("Historical coverage incomplete", _out.ToString());
        Assert.Contains($"/resume {SessionFiles.IdOf(source)}", _out.ToString());
        Assert.NotEqual(Assert.Single(SessionFiles.Events(source, "baseline")).GetProperty("tree").GetString(),
            Assert.Single(SessionFiles.Events(branch, "baseline")).GetProperty("tree").GetString());
        var link = Assert.Single(SessionFiles.Events(branch, "fork"));
        Assert.Equal(SessionFiles.IdOf(source), link.GetProperty("from").GetString());
        Assert.Equal(3, link.GetProperty("turn").GetInt32());
        Assert.Equal(6, link.GetProperty("units").GetInt32());
        Assert.False(link.GetProperty("before").GetBoolean());
        Assert.Equal(6, _client.RequestsReceived.Count);
        var outbound = _client.RequestsReceived[^1];
        Assert.Equal(["one", "two", "three", "branch six"], History(outbound));
        Assert.Equal(["answer-1", "answer-2", "answer-3"], outbound.Where(m => m.Role == ChatRole.Assistant).Select(m => m.Text));
        Assert.Contains(AgentMode.Ask.ContextBlock(BuiltInTools.ShellToolName(new ToolSettings())), outbound[^1].Text);
        Assert.Single(File.ReadLines(Path.ChangeExtension(branch, ".usage")));
        var copyBytes = File.ReadAllBytes(branch);
        await Run("original six\n", source);
        Assert.Equal(["one", "two", "three", "four", "five", "original six"], History(_client.RequestsReceived[^1]));
        Assert.Equal(copyBytes, File.ReadAllBytes(branch));
        var originalBytes = File.ReadAllBytes(source);
        await Run("new seventh\n", branch);
        Assert.Equal(["one", "two", "three", "branch six", "new seventh"], History(_client.RequestsReceived[^1]));
        Assert.Equal(originalBytes, File.ReadAllBytes(source));
    }

    [Fact]
    public async Task PickerIsReadOnlyUntilANumberIsConfirmed_AndDoesNotRunHooks()
    {
        var hooks = new Hooks();
        var source = "";
        var before = "";
        await Run("first\n/fork\n\n/fork 2\n/fork 0\n/fork 1 2\n/fork\n1\nbranch\n", hooks: hooks, before: line =>
        {
            if (line == "/fork" && source.Length == 0)
            {
                source = SessionFiles.Single(Sessions);
                before = TranscriptHash();
            }
            if (line != "1") return;
            Assert.Equal(source, SessionFiles.Single(Sessions));
            Assert.Equal(before, TranscriptHash());
            Assert.Equal(2, _client.RequestsReceived.Count);
            Assert.Contains("1  complete  first", _out.ToString());
        });
        var branch = Other(source);
        Assert.Contains("Unknown turn 2", _error.ToString());
        Assert.Contains("Usage: /fork [turn]", _out.ToString());
        Assert.Equal(["start", "submit", "stop", "stop", "submit", "stop"], hooks.Events);
        Assert.Equal(3, _client.RequestsReceived.Count);
        Assert.Equal(["first", "branch"], History(_client.RequestsReceived[^1]));
        Assert.Contains(_client.RequestsReceived[^1], m => m.Text.Contains("arbitrary hook reason", StringComparison.Ordinal));
        Assert.Equal(4, Assert.Single(SessionFiles.Events(branch, "fork")).GetProperty("units").GetInt32());
    }

    private sealed class Hooks : IHookProcessExecutor
    {
        private static List<HookMatcherEntry> Entries(string command) => [new(Matcher: "*", Hooks: [new(Command: command)])];
        internal HookSettings Settings { get; } = new(SessionStart: Entries("start"), UserPromptSubmit: Entries("submit"), Stop: Entries("stop"));
        internal List<string> Events { get; } = [];
        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds,
            CancellationToken cancellationToken = default)
        {
            var block = command == "stop" && !Events.Contains("stop");
            Events.Add(command);
            return Task.FromResult(new HookProcessOutput(block ? 2 : 0, "{}", block ? "arbitrary hook reason" : "", false, TimeSpan.Zero));
        }
    }

    [Fact]
    public async Task EmptyOrAbandonedPickerCreatesNoSession()
    {
        await Run("/help\n/fork\n/fork 1\n");
        Assert.Contains("/fork [turn]", _out.ToString());
        Assert.Contains("No completed turns to fork", _out.ToString());
        Assert.Empty(SessionFiles.All(Sessions));
        await Run("first\n/fork\n");
        Assert.Single(SessionFiles.All(Sessions));
        Assert.Single(_client.RequestsReceived);
    }

    [Fact]
    public async Task FailedBindNeverPublishesTheCopyAndContinuesInOriginalSession()
    {
        var bindings = 0;
        await Run("first\n/fork 1\nsecond\n", factory: _ =>
        {
            if (++bindings == 1) return _client;
            Assert.Single(SessionStore.ListRecent(Sessions, null, 10)); // No unbound session visible to --resume.
            throw new InvalidOperationException("failed bind\n\u001b[31mred\u202e");
        });
        Assert.Contains("Cannot fork: failed bind _[31mred_", _error.ToString());
        var source = SessionFiles.Single(Sessions);
        Assert.Equal(["first", "second"], History(SessionFiles.Transcript(source)));
        Assert.Equal(["first", "second"], History(_client.RequestsReceived[^1]));
    }

    private sealed class FailingDisposeClient(IChatClient inner) : DelegatingChatClient(inner)
    {
        protected override void Dispose(bool disposing) => throw new IOException("failed cleanup");
    }

    [Fact]
    public async Task CleanupFailureAfterCommitDoesNotMisreportTheActiveSession()
    {
        var bindings = 0;
        await Run("first\n/fork 1\nsecond\n", factory: _ => ++bindings == 1 ? new FailingDisposeClient(_client) : _client);
        var branch = Assert.Single(SessionFiles.All(Sessions), p => SessionFiles.Events(p, "fork").Any());
        Assert.Contains($"Forked through turn 1 into session {SessionFiles.IdOf(branch)}", _out.ToString());
        Assert.DoesNotContain("Cannot fork", _error.ToString());
        Assert.Contains("warning", _error.ToString());
        Assert.Equal(["first", "second"], History(SessionFiles.Transcript(branch)));
    }

    [Fact]
    public async Task RestrictedForkStaysPrivateAndSkipsGitBaseline()
    {
        TestGit.Run(Project, "init", "-q");
        await Run("simple\n/fork 1\n/diff\nagain\n", restricted: true);
        var restricted = SessionPaths.GetSessionFolder(Project) + ".restricted";
        Assert.Empty(SessionFiles.All(Sessions));
        Assert.Equal(2, SessionFiles.All(restricted).Count);
        Assert.All(SessionFiles.All(restricted), path => Assert.Empty(SessionFiles.Events(path, "baseline")));
        Assert.Contains("/diff requires project trust", _error.ToString());
        Assert.False(Directory.Exists(Path.Combine(Project, ".codeninja")));
        Assert.False(Directory.Exists(Path.Combine(restricted, "baseline-objects")));
        Assert.Equal(["simple", "again"], History(_client.RequestsReceived[^1]));
    }

    [Fact]
    public async Task HistoricalDirectoryNeedsTrustButNeverRestoresScope_EarlierCutsDoNotInheritIt()
    {
        var extra = Directory.CreateDirectory(Path.Combine(_root, "extra")).FullName;
        File.WriteAllText(Path.Combine(extra, "AGENTS.md"), "extra instruction");
        var trusted = true;
        var source = "";
        await Run($"first\n/add-dir {extra}\nsecond\n/add-dir remove {extra}\n/fork 2\n/fork 1\nnext\n",
            trusted: path => trusted && path == extra, before: line =>
            {
                if (line != "/fork 2") return;
                source = SessionFiles.Single(Sessions);
                trusted = false;
            });
        Assert.Contains("requires separate trust", _error.ToString());
        var early = Other(source);
        Assert.DoesNotContain(extra, File.ReadAllText(early));
        Assert.Equal(["first", "next"], History(_client.RequestsReceived[^1]));
        await Run("/fork 2\n/add-dir\nthird\n", source, trusted: path => path == extra);
        var branch = Assert.Single(SessionFiles.All(Sessions), file => file != source && file != early);
        Assert.Contains("No additional directories.", _out.ToString());
        Assert.Contains("No additional directories are active", _client.RequestsReceived[^1][^1].Text);
        var (store, loaded) = SessionStore.Open(branch);
        using (store)
        {
            Assert.Empty(loaded.AdditionalDirectories!);
            Assert.Contains(extra, loaded.DirectoryHistory!);
            Assert.Empty(store.ReadTurns().Cut(1).DirectoryDependencies);
        }
        var requests = _client.RequestsReceived.Count;
        await Run("must not run\n", branch, refuseResume: true);
        Assert.Equal(requests, _client.RequestsReceived.Count);
        Assert.Contains("Cannot resume: saved additional directory requires separate trust", _error.ToString());
    }

    [Fact]
    public async Task ProfileChangePreservesCanonicalReasoningAndToolPairsButDoesNotSendIncompatibleThoughts()
    {
        var id = Guid.CreateVersion7().ToString();
        var header = new SessionHeader(id, Project, "p", PrefixHashes.Compute([], new PrefixParts("v", "i")));
        var source = SessionStore.PathFor(Sessions, id);
        using (var store = SessionStore.Create(Sessions, id, () => header))
        {
            var prompt = new ChatMessage(ChatRole.User, "first");
            PromptProvenance.RecordPrompt(prompt, 0, prompt.Text, null);
            store.AppendUnit(new UserExchangeUnit(prompt));
            var assistant = new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("private") { ProtectedData = "opaque" },
                new FunctionCallContent("a", "Read"), new FunctionCallContent("b", "Agent")])
            {
                AdditionalProperties = new AdditionalPropertiesDictionary { [ReasoningStripper.OriginKey] = ProtocolClientSupport.OriginFor(Primary) }
            };
            store.AppendChildSpawnedEvent(id + ".1", "b");
            var tool = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("a", "read"), new FunctionResultContent("b", "done")]);
            PromptProvenance.RecordSteers(tool, ["inline steer"]);
            store.AppendUnit(new AssistantExchangeUnit(assistant, [tool]));
            store.AppendUnit(new AssistantExchangeUnit(new ChatMessage(ChatRole.Assistant, "final")));
            store.AppendGoalEvent("later goal", null);
            var pending = new ChatMessage(ChatRole.User, "unanswered");
            PromptProvenance.RecordPrompt(pending, 0, pending.Text, null);
            store.AppendUnit(new UserExchangeUnit(pending));
        }
        await Run("/fork 2\n/fork 1\n/goal\nnew task\n", source, profile: "q");
        var branch = Other(source);
        Assert.Contains("Turn 2 is incomplete", _error.ToString());
        Assert.Contains("No goal set.", _out.ToString());
        Assert.Empty(SessionFiles.Events(branch, "goal"));
        Assert.Empty(SessionFiles.Events(branch, "childSpawned"));
        Assert.Empty(SessionFiles.Events(branch, "profile"));
        Assert.DoesNotContain("unanswered", File.ReadAllText(branch));
        Assert.Equal("q", SessionFiles.Lines(branch)[0].GetProperty("profile").GetString());
        var request = Assert.Single(_client.RequestsReceived);
        Assert.Equal(["first", "inline steer", "new task"], History(request));
        Assert.Empty(request.SelectMany(m => m.Contents).OfType<TextReasoningContent>());
        await Run("compatible\n", branch, profile: "p");
        var compatible = _client.RequestsReceived[^1];
        Assert.Equal("opaque", Assert.Single(compatible.SelectMany(m => m.Contents).OfType<TextReasoningContent>()).ProtectedData);
        await Run("different\n", branch, profile: "q");
        Assert.Empty(_client.RequestsReceived[^1].SelectMany(m => m.Contents).OfType<TextReasoningContent>());
        foreach (var messages in _client.RequestsReceived)
        {
            Assert.Equal(["a", "b"], messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Select(c => c.CallId));
            Assert.Equal(["a", "b"], messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(c => c.CallId));
        }
        Assert.Equal(3, _client.RequestsReceived.Count);
    }
}
