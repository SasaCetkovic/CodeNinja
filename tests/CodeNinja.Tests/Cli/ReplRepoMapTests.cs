using System.Diagnostics;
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
/// The repository map through the REPL: the budgeted map ends every request's prefix, one build serves the session's
/// turns, writes, profile switches and children, a resume rebuilds it once and records its hash, a failing build falls
/// back to no map, and cancelling <c>Program.Main</c>'s token mid-start ends a one-shot run with exit code 1.
/// </summary>
[Collection("SequentialCli")]
public sealed class ReplRepoMapTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-repl-map-").FullName;
    private readonly string _project;
    private readonly string _sessions;
    private readonly HermeticUserConfig _userConfig;

    public ReplRepoMapTests()
    {
        _project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
        _sessions = Path.Combine(_root, "sessions");
        using var git = Process.Start(new ProcessStartInfo("git")
        {
            WorkingDirectory = _project, ArgumentList = { "init", "-q" },
            RedirectStandardError = true, RedirectStandardOutput = true
        })!;
        git.WaitForExit();
        Assert.Equal(0, git.ExitCode);

        Directory.CreateDirectory(Path.Combine(_project, ".codeninja"));
        File.WriteAllText(Path.Combine(_project, ".codeninja", "settings.json"), """
        {
            "defaultProfile": "mock",
            "profiles": {
                "mock": {
                    "modelId": "mock-model",
                    "provider": { "endpoint": "https://example.com/v1", "apiKey": "mock-key" }
                }
            }
        }
        """);
        _userConfig = new HermeticUserConfig(_root);
    }

    public void Dispose()
    {
        _userConfig.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private string Write(string name, string source)
    {
        var path = Path.Combine(_project, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, source);
        return path;
    }

    private static Settings Settings(int budget = 4096) => new(
        DefaultProfile: "first",
        Profiles: new Dictionary<string, Profile>
        {
            ["first"] = new(ModelId: "first", Provider: new("https://example.com/v1", "key"), PromptVariant: "deepseek"),
            ["second"] = new(ModelId: "second", Provider: new("https://example.com/v1", "key"), PromptVariant: "deepseek")
        }, CodeIntel: new(budget));

    private async Task<Repl> CreateAsync(Handler handler, string input = "", Settings? settings = null, StringWriter? errors = null,
        bool defer = false, Func<string, int, CancellationToken, Task<RepoMapSnapshot>>? factory = null)
    {
        settings ??= Settings();
        return await TestRepl.CreateAsync(_project, settings, settings.Profiles!["first"],
            new ConsoleTerminal(new StringReader(input), new StringWriter(), errors ?? new StringWriter()),
            new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p),
            SessionFolder = _sessions, ProfileName = "first", InitialMode = AgentMode.Edit,
            DeferRepoMap = defer, RepoMapFactory = factory });
    }

    private sealed class Handler(params string[] responses) : HttpMessageHandler
    {
        private readonly Queue<string> _responses = new(responses);
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            var response = _responses.Count == 0 ? Text() : _responses.Dequeue();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"data: {response}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }

    /// <summary>Builds each map the way the REPL does, and keeps every budget it was asked for and every map it returned.</summary>
    private sealed class MapBuilds
    {
        public List<int> Budgets { get; } = [];
        public List<RepoMapSnapshot> Built { get; } = [];

        public async Task<RepoMapSnapshot> BuildAsync(string root, int budget, CancellationToken token)
        {
            var snapshot = await RepoMapHelper.BuildAsync(root, budget, token);
            lock (Built)
            {
                Budgets.Add(budget);
                Built.Add(snapshot);
            }
            return snapshot;
        }
    }

    private static string Text() => """{"choices":[{"delta":{"content":"done"}}]}""";

    private static string Call(string id, string name, object arguments) => JsonSerializer.Serialize(new
    {
        choices = new[] { new { delta = new { tool_calls = new[] { new { index = 0, id, type = "function",
            function = new { name, arguments = JsonSerializer.Serialize(arguments, TestJson.Options) } } } },
            finish_reason = "tool_calls" } }
    }, TestJson.Options);

    private static List<JsonElement> Messages(string body)
    {
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("messages").EnumerateArray().Select(m => m.Clone()).ToList();
    }

    private static string Prefix(string body) => Assert.Single(Messages(body),
        message => message.GetProperty("role").GetString() == "system").GetProperty("content").GetString()!;

    private static string LastUserText(string body) =>
        Messages(body).Last(message => message.GetProperty("role").GetString() == "user").GetProperty("content").ToString();

    private JsonElement[] RepoMapFailures(string sessionId)
    {
        var log = Path.Combine(_sessions, sessionId + ".log.jsonl");
        return File.Exists(log)
            ? File.ReadLines(log).Select(line => JsonDocument.Parse(line).RootElement.Clone())
                .Where(line => line.GetProperty("kind").GetString() == "repoMapFailed").ToArray()
            : [];
    }

    [Fact]
    public async Task RealProviderRequestEndsWithTheBudgetedMap()
    {
        Write("source.py", "def Target(): pass\ndef Caller(): Target()\n");
        Write("AGENTS.md", "Project instruction");
        var handler = new Handler();
        var builds = new MapBuilds();
        await using (var repl = await CreateAsync(handler, settings: Settings(budget: 2048), factory: builds.BuildAsync))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("describe the repository"));
        }

        Assert.Equal([2048], builds.Budgets);
        var map = Assert.Single(builds.Built).Text;
        Assert.Contains("function Target\n", map);
        var prefix = Prefix(Assert.Single(handler.Bodies));
        Assert.Contains("Project instruction", prefix);
        Assert.EndsWith("\n\n" + map, prefix);
    }

    [Fact]
    public async Task WritesTurnsAndProfileSwitchReuseOneMapAndChildrenInjectTheExactSnapshot()
    {
        var path = Write("source.py", "def Original(): pass\n");
        var write = Call("write", "Write", new { file_path = path, content = "def Changed(): pass\n" });
        var agent = Call("agent", "Agent", new { description = "inspect the source", prompt = "child task" });
        var builds = new MapBuilds();
        // The write's turn, then a turn that starts a child (the child's request, then the parent's), then one after the
        // profile switch.
        var handler = new Handler(write, Text(), agent, Text(), Text(), Text());
        await using (var repl = await CreateAsync(handler, "change it\nmore\n/profile second\nagain\n/exit\n", factory: builds.BuildAsync))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal("def Changed(): pass\n", File.ReadAllText(path));
        var snapshot = Assert.Single(builds.Built);
        Assert.Contains("function Original", snapshot.Text);
        Assert.Equal(6, handler.Bodies.Count);
        Assert.All(handler.Bodies, body => Assert.EndsWith(snapshot.Text, Prefix(body)));
        var child = Assert.Single(handler.Bodies, body => LastUserText(body).Contains("child task", StringComparison.Ordinal));
        Assert.Single(handler.Bodies.Where(body => !ReferenceEquals(body, child)).Select(Prefix).Distinct(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ResumeRebuildsOncePersistsItsDedicatedHashAndUnchangedResumeIsQuiet()
    {
        Write("source.py", "def Original(): pass\n");
        var first = new MapBuilds();
        await using (var repl = await CreateAsync(new Handler(), factory: first.BuildAsync))
        {
            await repl.RunOneShotAsync("first");
        }
        string path = SessionFiles.Single(_sessions);
        string id = SessionFiles.IdOf(path);
        string original = Assert.Single(first.Built).Text;

        Write("source.py", "def Fresh(): pass\n");
        var builds = new MapBuilds();
        var errors = new StringWriter();
        var handler = new Handler();
        string fresh;
        await using (var resumed = await CreateAsync(handler, errors: errors, defer: true, factory: builds.BuildAsync))
        {
            Assert.Empty(builds.Built);
            Assert.True(await resumed.ResumeAsync(id, null));
            fresh = Assert.Single(builds.Built).Text;
            Assert.NotEqual(original, fresh);
            Assert.Contains("function Fresh", fresh);
            await resumed.RunOneShotAsync("next");
            Assert.EndsWith(fresh, Prefix(Assert.Single(handler.Bodies)));
        }
        Assert.Single(errors.ToString().Split('\n'), line => line.Contains("prefix changed: repoMap"));

        // The prefix event records the rebuilt map's own hash; every other part still matches the header's.
        var header = SessionFiles.Lines(path)[0].GetProperty("prefix");
        var recorded = Assert.Single(SessionFiles.Events(path, "prefix")).GetProperty("prefix");
        Assert.NotEqual(header.GetProperty("repoMap").GetString(), recorded.GetProperty("repoMap").GetString());
        Assert.All(header.EnumerateObject().Where(part => part.Name != "repoMap"),
            part => Assert.Equal(part.Value.GetString(), recorded.GetProperty(part.Name).GetString()));

        var quiet = new StringWriter();
        await using (var again = await CreateAsync(new Handler(), errors: quiet, defer: true, factory: builds.BuildAsync))
        {
            Assert.True(await again.ResumeAsync(id, null));
            Assert.Equal(2, builds.Built.Count);
            Assert.Equal(fresh, builds.Built[1].Text);
        }
        Assert.DoesNotContain("prefix changed", quiet.ToString());
        Assert.Single(SessionFiles.Events(path, "prefix"));
    }

    [Fact]
    public async Task ThrowingFactoryAtStartupFallsBackToEmptyMapWithOneWarningAndDiagnostic()
    {
        Write("source.py", "def MapOnlyTarget(): pass\n");
        var errors = new StringWriter();
        var handler = new Handler();
        var calls = 0;
        await using (var repl = await CreateAsync(handler, errors: errors, factory: (_, _, _) =>
        {
            ++calls;
            throw new InvalidOperationException("grammar exploded");
        }))
        {
            Assert.Equal(1, calls);
            Assert.Equal(0, await repl.RunOneShotAsync("describe"));
        }

        Assert.DoesNotContain("MapOnlyTarget", Prefix(Assert.Single(handler.Bodies)));
        var warning = Assert.Single(errors.ToString().Split('\n'), line => line.Contains("grammar exploded", StringComparison.Ordinal));
        Assert.StartsWith("warning:", warning);
        var failure = Assert.Single(RepoMapFailures(SessionFiles.IdOf(SessionFiles.Single(_sessions))));
        Assert.Equal(typeof(InvalidOperationException).FullName, failure.GetProperty("exception").GetString());
        Assert.Equal("grammar exploded", failure.GetProperty("message").GetString());
    }

    [Fact]
    public async Task ProgramStartup_CanceledToken_OneShot_ExitsCode1Cleanly()
    {
        Write("source.py", "def Target(): pass\n");
        using var cancellation = new CancellationTokenSource();
        var handler = new Handler();
        var clients = 0;
        var originalRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
        ProgramHarness.Result result;
        try
        {
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _project);
            // The token is canceled while Main is starting the session: the provider client is created as the REPL is
            // composed, after every awaited startup step.
            result = await ProgramHarness.RunAsync(["--prompt", "hello"], clientFactory: profile =>
            {
                clients++;
                cancellation.Cancel();
                return new ChatCompletionsClient(new HttpClient(handler), profile);
            }, cancellationToken: cancellation.Token);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", originalRoot);
        }

        // Main's shutdown token followed the cancellation: the run ended before its first request.
        Assert.Equal(1, result.ExitCode);
        Assert.Equal(1, clients);
        Assert.Empty(handler.Bodies);
        Assert.DoesNotContain("Unhandled exception", result.Stderr);
        Assert.DoesNotContain("OperationCanceledException", result.Stderr);
    }
}
