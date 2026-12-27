using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Providers;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The interactive start that shows its prompt before the repository map, catalogs and <c>/diff</c> baseline exist
/// (<c>backgroundLoad</c>): the load runs on a background task, a prompt, skill command or <c>/profile</c> submitted
/// before it completes waits for it while other built-ins do not, cancellation and <c>/exit</c> end it, the result is
/// byte-for-byte the synchronous start's, and its failures reach the session log only.
/// </summary>
public sealed class ReplBackgroundStartupTests : IDisposable
{
    private const string Loading = "loading repository map…";

    private readonly string _root = Directory.CreateTempSubdirectory("cn-bg-start-").FullName;
    private readonly StringWriter _stdout = new();
    private readonly StringWriter _stderr = new();

    private string Project => Path.Combine(_root, "project");
    private string Sessions => Path.Combine(_root, "sessions");
    private string Home => Path.Combine(_root, "home");
    private string Skills => Path.Combine(Project, ".agents", "skills");

    public ReplBackgroundStartupTests()
    {
        Directory.CreateDirectory(Project);
        Directory.CreateDirectory(Home);
        Directory.CreateDirectory(Path.Combine(_root, "config"));
    }

    public void Dispose() => TestGit.DeleteTempTree(_root);

    private sealed class Handler : HttpMessageHandler
    {
        private readonly List<string> _bodies = [];
        public IReadOnlyList<string> Bodies { get { lock (_bodies) return _bodies.ToArray(); } }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            lock (_bodies) _bodies.Add(body);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"done\"}}]}\n\ndata: [DONE]\n\n",
                    Encoding.UTF8, "text/event-stream")
            };
        }
    }

    /// <summary>Typed input: each string is a line; each action runs when the REPL asks for the next line.</summary>
    private sealed class ScriptedInput(params object[] items) : TextReader
    {
        private readonly Queue<object> _items = new(items);

        public override string? ReadLine()
        {
            while (_items.TryDequeue(out var item))
            {
                if (item is Action action) action();
                else return (string)item;
            }
            return null;
        }
    }

    /// <summary>
    /// A map factory the test holds open: it completes with <see cref="Release"/>'s map, or with the REPL's cancellation.
    /// </summary>
    private sealed class BlockingMapFactory
    {
        private readonly TaskCompletionSource<RepoMapSnapshot> _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _called = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Called => _called.Task.IsCompleted;
        /// <summary>Completes when the load first calls the factory.</summary>
        public Task CalledTask => _called.Task;
        public bool Released => _gate.Task.IsCompleted;
        /// <summary>Completes when the factory returns: true when it was canceled, false when it delivered the map.</summary>
        public Task<bool> Ended => _ended.Task;

        public async Task<RepoMapSnapshot> Build(string root, int tokens, CancellationToken cancellationToken)
        {
            _called.TrySetResult();
            try
            {
                var map = await _gate.Task.WaitAsync(cancellationToken);
                _ended.TrySetResult(false);
                return map;
            }
            catch (OperationCanceledException)
            {
                _ended.TrySetResult(true);
                throw;
            }
        }

        public void Release(RepoMapSnapshot map) => _gate.SetResult(map);
    }

    private static Settings CreateSettings() => new(
        DefaultProfile: "first",
        Profiles: [
            new("first", Model: "first", Endpoint: "https://p.example.com", ApiKey: "k", PromptVariant: "glm"),
            new("second", Model: "second", Endpoint: "https://p.example.com", ApiKey: "k", PromptVariant: "glm")
        ],
        Tools: new ToolSettings(MaxIterations: 10),
        Jev: new JevSettings(ApiKey: ""));

    private async Task<Repl> CreateReplAsync(Handler handler, TextReader input, bool backgroundLoad,
        Func<string, int, CancellationToken, Task<RepoMapSnapshot>>? factory = null,
        TextWriter? stdout = null, TextWriter? stderr = null, Func<string, string?>? resolveExecutable = null, Settings? settings = null)
    {
        settings ??= CreateSettings();
        var terminal = new ConsoleTerminal(input, stdout ?? _stdout, stderr ?? _stderr, width: 200);
        return await TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("first"), terminal,
            new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p), SessionFolder = Sessions,
            ProfileName = "first", InitialMode = AgentMode.Edit, RepoMapFactory = factory,
            UserHomeOverride = Home, XdgConfigHomeOverride = Path.Combine(_root, "config"), BackgroundLoad = backgroundLoad,
            ResolveExecutable = resolveExecutable });
    }

    private string WriteFile(string relative, string text)
    {
        string path = Path.Combine(Project, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private string WriteSkill(string name, string description) =>
        WriteFile(Path.Combine(Skills, name, "SKILL.md"), $"---\nname: {name}\ndescription: {description}\n---\nbody");

    /// <summary>A real repository map containing one Python file named <paramref name="symbol"/>.py.</summary>
    private async Task<RepoMapSnapshot> MapWith(string symbol)
    {
        string source = WriteFile(symbol + ".py", $"def {symbol}(): pass\n");
        var map = await new RepoMapBuilder().BuildAsync(Project, [source], 1024);
        Assert.Contains(symbol, map.Text);
        return map;
    }

    private static string Prefix(string body)
    {
        using var json = JsonDocument.Parse(body);
        return Assert.Single(json.RootElement.GetProperty("messages").EnumerateArray(),
            message => message.GetProperty("role").GetString() == "system").GetProperty("content").GetString()!;
    }

    private static string[] Lines(string text) => text.Replace("\r\n", "\n").Split('\n');

    private static string[] Roles(string body)
    {
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("role").GetString()!).ToArray();
    }

    private static string Model(string body)
    {
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("model").GetString()!;
    }

    private async Task WaitFor(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"timed out waiting for {what}; stdout: {_stdout} stderr: {_stderr}");
            await Task.Delay(10);
        }
    }

    private async Task WaitForLoadingLine(Task run)
    {
        await WaitFor(() => run.IsCompleted || _stderr.ToString().Contains(Loading), "the loading line");
        Assert.False(run.IsCompleted, "the REPL ended before waiting for the load");
    }

    [Theory]
    [InlineData("hello", "system,user", "first")]
    [InlineData("/helper do it", "system,user,assistant,tool", "first")]
    [InlineData("/profile second", "system,user", "second")]
    public async Task PromptShowsWhileTheLoadIsHeld_AndAPromptSkillCommandOrProfileSwitchWaitsForTheFullMapAndCatalog(
        string firstLine, string firstRoles, string firstModel)
    {
        WriteSkill("helper", "a discovered skill");
        var factory = new BlockingMapFactory();
        var handler = new Handler();
        bool promptShownWhileBlocked = false;
        var input = new ScriptedInput(
            () =>
            {
                // The build may not even have started yet; it has certainly not finished.
                promptShownWhileBlocked = !factory.Released
                    && _stdout.ToString().Contains($"CodeNinja v{ProductVersion.Current} interactive session started (")
                    && _stdout.ToString().EndsWith("> ", StringComparison.Ordinal);
            },
            firstLine, "again", "/exit");
        await using var repl = await CreateReplAsync(handler, input, backgroundLoad: true, factory.Build);
        var run = repl.RunAsync();

        await WaitForLoadingLine(run);
        Assert.True(promptShownWhileBlocked);
        Assert.Empty(handler.Bodies);
        Assert.False(run.IsCompleted);

        factory.Release(await MapWith("map_marker_symbol"));
        Assert.Equal(0, await run);
        // The first request already has the skill call a skill command adds, and the model /profile chose; every request
        // carries the full map and catalog (/profile rebuilds the prefix from the adopted map, not the placeholder).
        Assert.Equal(firstRoles, string.Join(",", Roles(handler.Bodies[0])));
        Assert.Equal(firstModel, Model(handler.Bodies[0]));
        Assert.All(handler.Bodies, body =>
        {
            Assert.Contains("map_marker_symbol", Prefix(body));
            Assert.Contains("a discovered skill", Prefix(body));
        });
        Assert.Single(Lines(_stderr.ToString()), line => line == Loading);
    }

    [Fact]
    public async Task BuiltInCommandsRunWithoutWaitingAndExitCancelsTheLoad()
    {
        var factory = new BlockingMapFactory();
        var handler = new Handler();
        // The built-ins run whether or not the load has started; /exit is typed once it is in progress, so the exit
        // asserted below is the one that cancels a running load.
        var input = new ScriptedInput("/help", "/plan", "/ask", "/edit",
            () => Assert.True(SpinWait.SpinUntil(() => factory.Called, TimeSpan.FromSeconds(20)), "the load never started"),
            "/usage", "/exit");
        var repl = await CreateReplAsync(handler, input, backgroundLoad: true, factory.Build);
        Assert.Equal(0, await repl.RunAsync().WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Contains("No usage recorded for this session.", _stdout.ToString());
        Assert.True(factory.Called);
        Assert.False(factory.Released);
        // The three mode commands printed nothing; each prompt after one shows the mode (the REPL starts in edit mode
        // here), and none of them waited for the held load.
        Assert.Contains("edit> plan> ask> edit> ", _stdout.ToString());
        Assert.DoesNotContain(Loading, _stderr.ToString());

        await repl.DisposeAsync();
        Assert.True(await factory.Ended.WaitAsync(TimeSpan.FromSeconds(20)), "the background task was not canceled");
        string stdout = _stdout.ToString(), stderr = _stderr.ToString();
        await Task.Delay(50);
        Assert.Equal(stdout, _stdout.ToString());
        Assert.Equal(stderr, _stderr.ToString());
        Assert.Empty(handler.Bodies);
        Assert.Empty(SessionFiles.All(Sessions));
    }

    [Fact]
    public async Task CancellationWhileWaitingForTheLoadCancelsTheRunAndTheTask()
    {
        var factory = new BlockingMapFactory();
        var handler = new Handler();
        using var cts = new CancellationTokenSource();
        var repl = await CreateReplAsync(handler, new ScriptedInput("hello", "/exit"), backgroundLoad: true, factory.Build);
        var run = repl.RunAsync(cts.Token);

        await WaitForLoadingLine(run);
        // The load task may not have started yet on a busy thread pool; the factory must be running before the cancel.
        await factory.CalledTask.WaitAsync(TimeSpan.FromSeconds(20));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Empty(handler.Bodies);

        await repl.DisposeAsync();
        Assert.True(await factory.Ended.WaitAsync(TimeSpan.FromSeconds(20)), "the background task was not canceled");
        Assert.Single(Lines(_stderr.ToString()), line => line == Loading);
    }

    [Fact]
    public async Task HeaderHashesBaselineAndRequestEqualTheSynchronousStart()
    {
        TestGit.Run(Project, "init", "-q");
        WriteFile("AGENTS.md", "Project instruction");
        WriteFile("source.py", "def shared_symbol(): pass\n");
        WriteSkill("helper", "a discovered skill");
        TestGit.Commit(Project);

        var syncHandler = new Handler();
        var syncOut = new StringWriter();
        var syncErr = new StringWriter();
        string? syncExitHint;
        await using (var sync = await CreateReplAsync(syncHandler, new ScriptedInput("hello", "/exit"), backgroundLoad: false, stdout: syncOut, stderr: syncErr))
        {
            Assert.Equal(0, await sync.RunAsync());
            syncExitHint = sync.ExitHint;
        }
        string syncSession = SessionFiles.Single(Sessions);
        var (syncHeader, syncBaseline) = HeaderAndBaseline(syncSession);

        var handler = new Handler();
        string? bgExitHint;
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("hello", "/exit"), backgroundLoad: true))
        {
            Assert.Equal(0, await repl.RunAsync());
            bgExitHint = repl.ExitHint;
        }
        string bgSession = Assert.Single(SessionFiles.All(Sessions), path => path != syncSession);
        var (header, baseline) = HeaderAndBaseline(bgSession);

        Assert.Equal(Assert.Single(syncHandler.Bodies), Assert.Single(handler.Bodies));
        Assert.Contains("source.py", Prefix(handler.Bodies[0]));
        Assert.Contains("a discovered skill", Prefix(handler.Bodies[0]));
        Assert.Equal(syncHeader, header);
        Assert.Equal(syncBaseline, baseline);
        Assert.Matches("^[0-9a-f]{40}$|^[0-9a-f]{64}$", baseline);
        Assert.Equal(NonEmpty(syncErr), NonEmpty(_stderr).Where(line => line != Loading));
        string syncId = SessionFiles.IdOf(syncSession);
        string bgId = SessionFiles.IdOf(bgSession);
        Assert.Equal($"Session {syncId}. Resume with: codeninja --resume {syncId}", syncExitHint);
        Assert.Equal($"Session {bgId}. Resume with: codeninja --resume {bgId}", bgExitHint);
        Assert.Equal(syncOut.ToString().Replace(syncId, "<id>"), _stdout.ToString().Replace(bgId, "<id>"));

        static (string Prefix, string Baseline) HeaderAndBaseline(string session)
        {
            var lines = SessionFiles.Lines(session);
            Assert.Equal("header", lines[0].GetProperty("t").GetString());
            Assert.Equal("baseline", lines[1].GetProperty("kind").GetString());
            return (lines[0].GetProperty("prefix").GetRawText(), lines[1].GetProperty("tree").GetString()!);
        }

        static IEnumerable<string> NonEmpty(StringWriter w) => Lines(w.ToString()).Where(line => line.Length > 0);
    }

    /// <summary>
    /// A load step that throws outside the map's own fallback (here the agent discovery's runner lookup) ends the load with
    /// one <c>startupLoadFailed</c> line, its exception type and message in that order, in the session's log and nothing on
    /// the terminal; the turn runs with the placeholders.
    /// </summary>
    [Fact]
    public async Task ALoadStepThatThrows_LogsOneStartupLoadFailedLine_AndTheSessionContinuesWithThePlaceholders()
    {
        var handler = new Handler();
        // The Agent tool's description asks the resolver for the harness profile's CLI: the startup tools ask it first,
        // then the background load does, which then fails.
        int asked = 0;
        var settings = CreateSettings() with { Profiles = [.. CreateSettings().Profiles!, TestProfiles.Shipped("codex")] };
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("hello", "/exit"), backgroundLoad: true,
            resolveExecutable: _ => Interlocked.Increment(ref asked) == 1 ? null : throw new InvalidOperationException("boom"),
            settings: settings);
        Assert.Equal(0, await repl.RunAsync());

        Assert.Single(handler.Bodies);
        Assert.DoesNotContain("boom", _stdout.ToString() + _stderr.ToString());
        string session = SessionFiles.Single(Sessions);
        string[] log = LockedFile.ReadAllLines(Path.Combine(Sessions, SessionFiles.IdOf(session) + ".log.jsonl"));
        string line = Assert.Single(log, l => l.Contains("\"kind\":\"startupLoadFailed\"", StringComparison.Ordinal));
        Assert.StartsWith("{\"ts\":\"", line);
        Assert.EndsWith(
            $$""","session":"{{SessionFiles.IdOf(session)}}","kind":"startupLoadFailed","exception":"System.InvalidOperationException","message":"boom"}""",
            line);
    }

    [Fact]
    public async Task MapBaselineAndDiscoveryFailures_LogOneRecordEach_AndTheSessionContinuesWithNothingOnTheTerminal()
    {
        TestGit.Run(Project, "init", "-q");
        WriteFile("source.py", "def shared_symbol(): pass\n");
        string invalidSkill = WriteFile(Path.Combine(Skills, "broken", "SKILL.md"), "missing frontmatter");
        WriteSkill("healthy", "usable metadata");
        string invalidAgent = WriteFile(Path.Combine(Project, ".agents", "agents", "broken.md"), "no frontmatter here");
        TestGit.Commit(Project);
        // The baseline's object store cannot be created where a file is in the way.
        Directory.CreateDirectory(Sessions);
        File.WriteAllText(Path.Combine(Sessions, "baseline-objects"), "in the way");
        var handler = new Handler();
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("hello", "/exit"), backgroundLoad: true,
            (_, _, _) => throw new InvalidOperationException("parser exploded")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        // The turn runs without a map, with the healthy skill.
        string prefix = Prefix(Assert.Single(handler.Bodies));
        Assert.DoesNotContain("shared_symbol", prefix);
        Assert.DoesNotContain("parser exploded", prefix);
        Assert.Contains("usable metadata", prefix);
        string terminal = _stdout.ToString() + _stderr.ToString();
        foreach (string text in new[] { "parser exploded", "baseline", invalidSkill, invalidAgent })
        {
            Assert.DoesNotContain(text, terminal);
        }

        string session = SessionFiles.Single(Sessions);
        var log = SessionFiles.Lines(Path.Combine(Sessions, SessionFiles.IdOf(session) + ".log.jsonl"));
        string Message(string kind) => Assert.Single(log, line => line.GetProperty("kind").GetString() == kind).GetProperty("message").GetString()!;
        Assert.Equal("parser exploded", Message("repoMapFailed"));
        Assert.False(string.IsNullOrWhiteSpace(Message("baseline-warning")));
        Assert.Contains(invalidSkill, Message("skill-warning"));
        Assert.Contains(invalidAgent, Message("agent-warning"));
        Assert.Empty(SessionFiles.Events(session, "baseline"));
    }
}
