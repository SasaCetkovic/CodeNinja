using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Tools;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The interactive start that shows its prompt before the repository map, catalogs and <c>/diff</c> baseline exist
/// (<c>backgroundLoad</c>): the load runs on a background task, a prompt submitted before it completes waits for it,
/// the result is byte-for-byte the synchronous start's, and its warnings reach the session log only.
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

    public void Dispose() => Directory.Delete(_root, recursive: true);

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
        /// <summary>Completes when the factory returns: true when it was cancelled, false when it delivered the map.</summary>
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
        Profiles: new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
        {
            ["first"] = new(ModelId: "first", Provider: new ProviderSettings("https://p.example.com", "k"), PromptVariant: "glm"),
            ["second"] = new(ModelId: "second", Provider: new ProviderSettings("https://p.example.com", "k"), PromptVariant: "glm")
        },
        Tools: new ToolSettings(MaxIterations: 10),
        Jev: new JevSettings(ApiKey: ""));

    private async Task<Repl> CreateReplAsync(Handler handler, TextReader input, bool backgroundLoad,
        Func<string, int, CancellationToken, Task<RepoMapSnapshot>>? factory = null,
        TextWriter? stdout = null, TextWriter? stderr = null, Settings? settings = null)
    {
        settings ??= CreateSettings();
        var terminal = new ConsoleTerminal(input, stdout ?? _stdout, stderr ?? _stderr, width: 200);
        return await Repl.CreateAsync(Project, settings, settings.Profiles!["first"], terminal,
            new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p), SessionFolder = Sessions,
            ProfileName = "first", InitialMode = AgentMode.Edit, RepoMapFactory = factory,
            UserHomeOverride = Home, XdgConfigHomeOverride = Path.Combine(_root, "config"), BackgroundLoad = backgroundLoad });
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

    /// <summary>A real map of one Python file whose only symbol is <paramref name="symbol"/>.</summary>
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

    private static JsonElement[] JsonLines(string path) => LockedFile.Read(path).Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();

    private JsonElement[] Log(Repl repl) => JsonLines(Path.Combine(Sessions, repl.Session.SessionId + ".log.jsonl"));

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

    [Fact]
    public async Task PromptAppearsBeforeTheMapIsBuiltAndTheFirstTurnWaitsForIt()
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
                    && _stdout.ToString().Contains("CodeNinja interactive session started")
                    && _stdout.ToString().EndsWith("> ", StringComparison.Ordinal);
            },
            "hello", "/exit");
        await using var repl = await CreateReplAsync(handler, input, backgroundLoad: true, factory.Build);
        var run = repl.RunAsync();

        await WaitForLoadingLine(run);
        Assert.True(promptShownWhileBlocked);
        Assert.Empty(handler.Bodies);
        Assert.False(run.IsCompleted);

        factory.Release(await MapWith("map_marker_symbol"));
        Assert.Equal(0, await run);
        string prefix = Prefix(Assert.Single(handler.Bodies));
        Assert.Contains("map_marker_symbol", prefix);
        Assert.Contains("helper: \"a discovered skill\"", prefix);
        Assert.Single(Lines(_stderr.ToString()), line => line == Loading);
    }

    [Fact]
    public async Task SkillCommandAndProfileSwitchDuringLoadWaitForTheFullCatalogAndMap()
    {
        WriteSkill("helper", "a discovered skill");
        var factory = new BlockingMapFactory();
        var handler = new Handler();
        var input = new ScriptedInput("/helper do it", "/profile second", "again", "/exit");
        await using var repl = await CreateReplAsync(handler, input, backgroundLoad: true, factory.Build);
        var run = repl.RunAsync();

        await WaitForLoadingLine(run);
        Assert.Empty(handler.Bodies);
        factory.Release(await MapWith("map_marker_symbol"));
        Assert.Equal(0, await run);

        Assert.DoesNotContain("Unknown command", _stdout.ToString());
        Assert.Equal(2, handler.Bodies.Count);
        using var first = JsonDocument.Parse(handler.Bodies[0]);
        Assert.Equal(["system", "user", "assistant", "tool"],
            first.RootElement.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("role").GetString()));
        Assert.Contains("map_marker_symbol", Prefix(handler.Bodies[0]));
        // /profile rebuilds the prefix from the session's adopted map, not the placeholder.
        Assert.Contains("map_marker_symbol", Prefix(handler.Bodies[1]));
        Assert.Equal("second", JsonDocument.Parse(handler.Bodies[1]).RootElement.GetProperty("model").GetString());
        Assert.Single(Lines(_stderr.ToString()), line => line == Loading);
    }

    [Fact]
    public async Task ContextDuringLoadWaitsAndReportsTheFullMap()
    {
        var factory = new BlockingMapFactory();
        var handler = new Handler();
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("/context", "/exit"), backgroundLoad: true, factory.Build);
        var run = repl.RunAsync();

        await WaitForLoadingLine(run);
        Assert.DoesNotContain("repo map", _stdout.ToString());
        var map = await MapWith("map_marker_symbol");
        factory.Release(map);
        Assert.Equal(0, await run);

        string repoMapLine = Assert.Single(Lines(_stdout.ToString()), line => line.StartsWith("repo map", StringComparison.Ordinal));
        Assert.Contains("~" + map.EstimatedTokens, repoMapLine);
        Assert.Empty(handler.Bodies);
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
            "/exit");
        var repl = await CreateReplAsync(handler, input, backgroundLoad: true, factory.Build);
        Assert.Equal(0, await repl.RunAsync());
        Assert.True(factory.Called);
        Assert.False(factory.Released);
        Assert.Contains("Available commands:", _stdout.ToString());
        // The three mode commands printed nothing; each prompt after one shows the mode (the REPL starts in edit mode
        // here), and none of them waited for the held load.
        Assert.Contains("edit> plan> ask> edit> ", _stdout.ToString());
        Assert.DoesNotContain(Loading, _stderr.ToString());

        await repl.DisposeAsync();
        Assert.True(await factory.Ended.WaitAsync(TimeSpan.FromSeconds(20)), "the background task was not cancelled");
        string stdout = _stdout.ToString(), stderr = _stderr.ToString();
        await Task.Delay(50);
        Assert.Equal(stdout, _stdout.ToString());
        Assert.Equal(stderr, _stderr.ToString());
        Assert.Empty(handler.Bodies);
        Assert.False(File.Exists(Path.Combine(Sessions, repl.Session.SessionId + ".jsonl")));
    }

    // Which built-ins run while the background load is held is table data (B9); this pins the set the REPL has always had.
    [Theory]
    [InlineData("/ask")]
    [InlineData("/plan")]
    [InlineData("/edit")]
    [InlineData("/config")]
    [InlineData("/settings")]
    [InlineData("/mcp")]
    [InlineData("/reasoning off")]
    [InlineData("/help")]
    [InlineData("/exit")]
    [InlineData("/quit")]
    public async Task CommandThatReadsNothingTheLoadBuilds_RunsBeforeIt(string command)
    {
        var factory = new BlockingMapFactory();
        var handler = new Handler();
        await using var repl = await CreateReplAsync(handler, new ScriptedInput(command, "/exit"), backgroundLoad: true, factory.Build);

        // A command that waited for the held load would never return.
        Assert.Equal(0, await repl.RunAsync().WaitAsync(TimeSpan.FromSeconds(20)));

        Assert.False(factory.Released);
        Assert.DoesNotContain(Loading, _stderr.ToString());
        Assert.DoesNotContain("Unknown command", _stdout.ToString());
        Assert.Empty(handler.Bodies);
    }

    [Theory]
    [InlineData("/profile second")]
    [InlineData("/resume")]
    [InlineData("/diff")]
    [InlineData("/context")]
    [InlineData("/handoff")]
    public async Task CommandThatReadsWhatTheLoadBuilds_WaitsForIt(string command)
    {
        var factory = new BlockingMapFactory();
        var handler = new Handler();
        using var cts = new CancellationTokenSource();
        await using var repl = await CreateReplAsync(handler, new ScriptedInput(command, "/exit"), backgroundLoad: true, factory.Build);
        var run = repl.RunAsync(cts.Token);

        await WaitForLoadingLine(run);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        Assert.False(factory.Released);
        Assert.Empty(handler.Bodies);
    }

    [Fact]
    public async Task BuiltInCommandsFollowedByALineBreakOrTabRunWithoutWaitingForTheLoad()
    {
        var factory = new BlockingMapFactory();
        var handler = new Handler();
        var input = new ScriptedInput("/help\nx", "/plan\t", "/exit");
        await using var repl = await CreateReplAsync(handler, input, backgroundLoad: true, factory.Build);
        // A built-in that waited for the held load would never return.
        Assert.Equal(0, await repl.RunAsync().WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.False(factory.Released);
        Assert.Contains("Available commands:", _stdout.ToString());
        Assert.Contains("edit> plan> ", _stdout.ToString());
        Assert.DoesNotContain(Loading, _stderr.ToString());
        Assert.Empty(handler.Bodies);
    }

    [Fact]
    public async Task EndOfInputDuringLoadExitsWithoutWaiting()
    {
        var factory = new BlockingMapFactory();
        await using var repl = await CreateReplAsync(new Handler(), new StringReader(""), backgroundLoad: true, factory.Build);
        Assert.Equal(0, await repl.RunAsync());
        Assert.False(factory.Released);
        Assert.DoesNotContain(Loading, _stderr.ToString());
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
        Assert.True(await factory.Ended.WaitAsync(TimeSpan.FromSeconds(20)), "the background task was not cancelled");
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
        string syncHeader, syncBaseline;
        await using (var sync = await CreateReplAsync(syncHandler, new ScriptedInput("hello", "/exit"), backgroundLoad: false, stdout: syncOut, stderr: syncErr))
        {
            Assert.Equal(0, await sync.RunAsync());
            (syncHeader, syncBaseline) = HeaderAndBaseline(sync);
        }

        var handler = new Handler();
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("hello", "/exit"), backgroundLoad: true);
        Assert.Equal(0, await repl.RunAsync());
        var (header, baseline) = HeaderAndBaseline(repl);

        Assert.Equal(Assert.Single(syncHandler.Bodies), Assert.Single(handler.Bodies));
        Assert.Contains("shared_symbol", Prefix(handler.Bodies[0]));
        Assert.Contains("helper: \"a discovered skill\"", Prefix(handler.Bodies[0]));
        Assert.Equal(syncHeader, header);
        Assert.Equal(syncBaseline, baseline);
        Assert.Matches("^[0-9a-f]{40}$|^[0-9a-f]{64}$", baseline);
        Assert.Equal(NonEmpty(syncErr), NonEmpty(_stderr).Where(line => line != Loading));
        Assert.Equal(syncOut.ToString(), _stdout.ToString());

        (string Prefix, string Baseline) HeaderAndBaseline(Repl r)
        {
            var lines = JsonLines(Path.Combine(Sessions, r.Session.SessionId + ".jsonl"));
            Assert.Equal("header", lines[0].GetProperty("t").GetString());
            Assert.Equal("baseline", lines[1].GetProperty("kind").GetString());
            return (lines[0].GetProperty("prefix").GetRawText(), lines[1].GetProperty("tree").GetString()!);
        }

        static IEnumerable<string> NonEmpty(StringWriter w) => Lines(w.ToString()).Where(line => line.Length > 0);
    }

    [Fact]
    public async Task PowerShellSession_BackgroundStartNamesPowerShell_AndItsRequestEqualsTheSynchronousStart()
    {
        var settings = CreateSettings() with { Tools = new ToolSettings(MaxIterations: 10, Shell: "powershell") };
        var syncHandler = new Handler();
        await using (var sync = await CreateReplAsync(syncHandler, new ScriptedInput("hello", "/exit"), backgroundLoad: false,
                   stdout: new StringWriter(), stderr: new StringWriter(), settings: settings))
        {
            Assert.Equal(0, await sync.RunAsync());
        }

        var handler = new Handler();
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("hello", "/exit"), backgroundLoad: true, settings: settings);
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(Assert.Single(syncHandler.Bodies), Assert.Single(handler.Bodies));
        string prefix = Prefix(handler.Bodies[0]);
        string variant = CodeNinja.Prompts.PromptVariants.GetVariant("glm").Trim();
        Assert.StartsWith(variant.Replace("`Bash`", "`PowerShell`", StringComparison.Ordinal) + "\n\n", prefix);
        Assert.Contains("`PowerShell`", prefix);
        Assert.DoesNotContain("`Bash`", prefix);
    }

    [Fact]
    public async Task MapBuildFailureLogsOnceAndTheSessionContinuesWithoutAMap()
    {
        var handler = new Handler();
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("hello", "/exit"), backgroundLoad: true,
            (_, _, _) => throw new InvalidOperationException("parser exploded"));
        Assert.Equal(0, await repl.RunAsync());

        string prefix = Prefix(Assert.Single(handler.Bodies));
        Assert.DoesNotContain("parser exploded", prefix);
        Assert.DoesNotContain("repository map unavailable", _stderr.ToString());
        Assert.DoesNotContain("parser exploded", _stderr.ToString());
        Assert.DoesNotContain("parser exploded", _stdout.ToString());
        var failures = Log(repl).Where(line => line.GetProperty("kind").GetString() == "repoMapFailed").ToArray();
        var failure = Assert.Single(failures);
        Assert.Equal("parser exploded", failure.GetProperty("message").GetString());
        Assert.Equal(RepoMapSnapshot.Empty, repl.Session.RepoMap);
    }

    [Fact]
    public async Task FailedBaselineCaptureLogsOnceAndTheSessionContinuesWithoutABaseline()
    {
        TestGit.Run(Project, "init", "-q");
        WriteFile("a.txt", "one\n");
        TestGit.Commit(Project);
        // The object store cannot be created where a file is in the way.
        Directory.CreateDirectory(Sessions);
        File.WriteAllText(WorkingTreeSnapshots.ObjectStorePath(Sessions), "in the way");
        var factory = new BlockingMapFactory();
        var handler = new Handler();
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("hello", "/diff", "/exit"), backgroundLoad: true, factory.Build);
        var run = repl.RunAsync();
        await WaitForLoadingLine(run);
        factory.Release(RepoMapSnapshot.Empty);
        Assert.Equal(0, await run);

        Assert.Single(handler.Bodies);
        Assert.Contains("No baseline was recorded for this session.", _stdout.ToString());
        Assert.DoesNotContain("baseline not recorded", _stdout.ToString());
        Assert.Equal([Loading], Lines(_stderr.ToString()).Where(line => line.Length > 0 && !line.StartsWith("context ", StringComparison.Ordinal)));
        var warning = Assert.Single(Log(repl), line => line.GetProperty("kind").GetString() == "baseline-warning");
        string message = warning.GetProperty("message").GetString()!;
        Assert.StartsWith("/diff baseline not recorded: ", message);
        Assert.True(message.Length > "/diff baseline not recorded: ".Length, "the record carries no failure text");
        Assert.DoesNotContain(JsonLines(repl.SessionFilePath),
            line => line.GetProperty("t").GetString() == "event" && line.GetProperty("kind").GetString() == "baseline");
    }

    [Fact]
    public async Task SkillAndAgentDiscoveryWarningsReachTheLogOnly()
    {
        string invalid = WriteFile(Path.Combine(Skills, "broken", "SKILL.md"), "missing frontmatter");
        WriteSkill("healthy", "usable metadata");
        string invalidAgent = WriteFile(Path.Combine(Project, ".agents", "agents", "broken.md"), "no frontmatter here");
        var handler = new Handler();
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("hello", "/exit"), backgroundLoad: true,
            (_, _, _) => Task.FromResult(RepoMapSnapshot.Empty));
        Assert.Equal(0, await repl.RunAsync());

        Assert.Contains("healthy: \"usable metadata\"", Prefix(Assert.Single(handler.Bodies)));
        Assert.DoesNotContain("cannot discover", _stderr.ToString());
        Assert.DoesNotContain("cannot discover", _stdout.ToString());
        var warnings = Log(repl).Where(line => line.GetProperty("kind").GetString() is "skill-warning" or "agent-warning").ToArray();
        Assert.Equal(["skill-warning", "agent-warning"], warnings.Select(line => line.GetProperty("kind").GetString()));
        string warning = warnings[0].GetProperty("message").GetString()!;
        Assert.StartsWith("warning: cannot discover skill at", warning);
        Assert.Contains(invalid, warning);
        string agentWarning = warnings[1].GetProperty("message").GetString()!;
        Assert.StartsWith("warning: cannot discover agent at", agentWarning);
        Assert.Contains(invalidAgent, agentWarning);
    }
}
