using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tests.CodeIntel;
using CodeNinja.Tools;
using Xunit;

namespace CodeNinja.Tests.Cli;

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

    private static Settings Settings(bool respectIgnore = false, int budget = 4096) => new(
        DefaultProfile: "first",
        Profiles: new Dictionary<string, Profile>
        {
            ["first"] = new(ModelId: "first", Provider: new("https://example.com/v1", "key"), PromptVariant: "deepseek"),
            ["second"] = new(ModelId: "second", Provider: new("https://example.com/v1", "key"), PromptVariant: "deepseek")
        }, Search: new(RespectIgnore: respectIgnore), CodeIntel: new(budget));

    private Repl Create(Handler handler, string input = "", Settings? settings = null, StringWriter? errors = null,
        bool defer = false, RepoMapSnapshot? snapshot = null,
        Func<string, int, CancellationToken, Task<RepoMapSnapshot>>? factory = null,
        Func<Profile, Microsoft.Extensions.AI.IChatClient>? clientFactory = null)
    {
        settings ??= Settings();
        return new Repl(_project, settings, settings.Profiles!["first"],
            new ConsoleTerminal(new StringReader(input), new StringWriter(), errors ?? new StringWriter()),
            new ReplOptions { ClientFactory = clientFactory ?? (p => new ChatCompletionsClient(new HttpClient(handler), p)),
            SessionFolder = _sessions, ProfileName = "first", InitialMode = AgentMode.Edit,
            RepoMap = snapshot, DeferRepoMap = defer, RepoMapFactory = factory });
    }

    private async Task<Repl> CreateAsync(Handler handler, string input = "", Settings? settings = null, StringWriter? errors = null,
        bool defer = false, RepoMapSnapshot? snapshot = null,
        Func<string, int, CancellationToken, Task<RepoMapSnapshot>>? factory = null,
        Func<Profile, Microsoft.Extensions.AI.IChatClient>? clientFactory = null,
        CancellationToken cancellationToken = default)
    {
        settings ??= Settings();
        return await Repl.CreateAsync(_project, settings, settings.Profiles!["first"],
            new ConsoleTerminal(new StringReader(input), new StringWriter(), errors ?? new StringWriter()),
            new ReplOptions { ClientFactory = clientFactory ?? (p => new ChatCompletionsClient(new HttpClient(handler), p)),
            SessionFolder = _sessions, ProfileName = "first", InitialMode = AgentMode.Edit,
            RepoMap = snapshot, DeferRepoMap = defer, RepoMapFactory = factory },
            cancellationToken: cancellationToken).ConfigureAwait(false);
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

    private static string Text() => """{"choices":[{"delta":{"content":"done"}}]}""";

    private static string Prefix(string body)
    {
        using var json = JsonDocument.Parse(body);
        var system = Assert.Single(json.RootElement.GetProperty("messages").EnumerateArray(),
            message => message.GetProperty("role").GetString() == "system");
        return system.GetProperty("content").GetString()!;
    }

    private static JsonElement[] Lines(string path) => File.ReadLines(path)
        .Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();

    [Theory]
    [MemberData(nameof(RepoMapTests.Languages), MemberType = typeof(RepoMapTests))]
    public async Task RealProviderRequestEndsWithTheBudgetedMapForEveryLanguage(string extension, string source,
        string name, string kind)
    {
        Write("source" + extension, source);
        Write("AGENTS.md", "Project instruction");
        var handler = new Handler();
        using var repl = Create(handler);
        Assert.Equal(0, await repl.RunOneShotAsync("describe the repository"));
        var prefix = Prefix(Assert.Single(handler.Bodies));
        Assert.Contains("Project instruction", prefix);
        Assert.Contains($"{kind} {name}\n", repl.Session.RepoMap.Text);
        Assert.EndsWith("\n\n" + repl.Session.RepoMap.Text, prefix);
        Assert.InRange(repl.Session.RepoMap.EstimatedTokens, 1, 4096);
        repl.Dispose();
        var header = Lines(repl.SessionFilePath)[0];
        Assert.Equal(PrefixHashes.Hash(repl.Session.RepoMap.Text), header.GetProperty("prefix").GetProperty("repoMap").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PinnedDiscoveryRespectsNegationsHiddenFilesAndGitRegardlessOfSearchSettings(bool respectIgnore)
    {
        Write(".gitignore", "ignored.py\n*.js\n!allowed.js\nblocked/*\n!blocked/allowed.py\n");
        Write(".ignore", "ignore-file.py\n");
        Write("ignored.py", "def Ignored(): pass\n");
        Write("ignored.js", "function IgnoredJs() {}\n");
        Write("blocked/no.py", "def Blocked(): pass\n");
        Write("ignore-file.py", "def IgnoreFile(): pass\n");
        Write(".git/private.py", "def GitPrivate(): pass\n");
        Write(".hidden.py", "def Hidden(): pass\n");
        Write("allowed.js", "function AllowedJs() {}\n");
        Write("blocked/allowed.py", "def AllowedPy(): pass\n");
        var handler = new Handler();
        using var repl = Create(handler, settings: Settings(respectIgnore));
        Assert.Equal(["Hidden", "AllowedJs", "AllowedPy"], repl.Session.RepoMap.Entries.Select(e => e.Definition.Name));
        await repl.RunOneShotAsync("describe");
        var prefix = Prefix(Assert.Single(handler.Bodies));
        Assert.Contains(".hidden.py:", prefix);
        Assert.Contains("allowed.js:", prefix);
        Assert.Contains("blocked/allowed.py:", prefix);
        foreach (var excluded in new[] { "Ignored", "IgnoredJs", "Blocked", "IgnoreFile", "GitPrivate" })
            Assert.DoesNotContain(excluded, prefix);
    }

    [Fact]
    public async Task WritesTurnsAndProfileSwitchReuseOneMapAndChildrenInjectTheExactSnapshot()
    {
        var path = Write("source.py", "def Original(): pass\n");
        var write = JsonSerializer.Serialize(new
        {
            choices = new[] { new { delta = new { tool_calls = new[] { new { index = 0, id = "write", type = "function",
                function = new { name = "Write", arguments = JsonSerializer.Serialize(new { file_path = path, content = "def Changed(): pass\n" }) } } } },
                finish_reason = "tool_calls" } }
        });
        var count = 0;
        Task<RepoMapSnapshot> Build(string root, int budget, CancellationToken token)
        {
            count++;
            return Repl.BuildRepoMapAsync(root, budget, token);
        }
        var handler = new Handler(write, Text(), Text(), Text());
        using var repl = Create(handler, "change it\nmore\n/profile second\nagain\n/exit\n", factory: Build);
        var snapshot = repl.Session.RepoMap;
        Assert.Equal(0, await repl.RunAsync());
        Assert.Equal("def Changed(): pass\n", File.ReadAllText(path));
        Assert.Equal(1, count);
        Assert.Same(snapshot, repl.Session.RepoMap);
        Assert.Equal(4, handler.Bodies.Count);
        Assert.All(handler.Bodies, body => Assert.EndsWith(snapshot.Text, Prefix(body)));
        Assert.Single(handler.Bodies.Select(Prefix).Distinct(StringComparer.Ordinal));

        var children = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            new CodeNinja.Session.Session(_project, repl.CurrentProfile, repoMap: snapshot))));
        Assert.All(children, child => Assert.Same(snapshot, child.RepoMap));
        var childHandler = new Handler();
        using var childRepl = Create(childHandler, snapshot: snapshot,
            factory: (_, _, _) => throw new InvalidOperationException("A child must not build a map"));
        await childRepl.RunOneShotAsync("child request");
        Assert.Same(snapshot, childRepl.Session.RepoMap);
        Assert.EndsWith(snapshot.Text, Prefix(Assert.Single(childHandler.Bodies)));
    }

    [Fact]
    public async Task ResumeRebuildsOncePersistsItsDedicatedHashAndUnchangedResumeIsQuiet()
    {
        Write("source.py", "def Original(): pass\n");
        string id;
        string path;
        string original;
        using (var first = Create(new Handler()))
        {
            await first.RunOneShotAsync("first");
            id = first.Session.SessionId;
            path = first.SessionFilePath;
            original = first.Session.RepoMap.Text;
        }
        Write("source.py", "def Fresh(): pass\n");
        var count = 0;
        Task<RepoMapSnapshot> Build(string root, int budget, CancellationToken token)
        {
            count++;
            return Repl.BuildRepoMapAsync(root, budget, token);
        }
        var errors = new StringWriter();
        var handler = new Handler();
        string fresh;
        using (var resumed = Create(handler, errors: errors, defer: true, factory: Build))
        {
            Assert.Equal(0, count);
            Assert.True(await resumed.ResumeAsync(id, null));
            Assert.Equal(1, count);
            fresh = resumed.Session.RepoMap.Text;
            Assert.NotEqual(original, fresh);
            Assert.Contains("function Fresh", fresh);
            await resumed.RunOneShotAsync("next");
            Assert.EndsWith(fresh, Prefix(Assert.Single(handler.Bodies)));
        }
        Assert.Single(errors.ToString().Split('\n'), line => line.Contains("prefix changed: repoMap"));
        var prefixEvent = Assert.Single(Lines(path), line => line.GetProperty("t").GetString() == "event"
            && line.GetProperty("kind").GetString() == "prefix");
        Assert.Equal(PrefixHashes.Hash(fresh), prefixEvent.GetProperty("prefix").GetProperty("repoMap").GetString());
        var quiet = new StringWriter();
        using var again = Create(new Handler(), errors: quiet, defer: true, factory: Build);
        Assert.True(await again.ResumeAsync(id, null));
        Assert.Equal(2, count);
        Assert.Equal(fresh, again.Session.RepoMap.Text);
        Assert.DoesNotContain("prefix changed", quiet.ToString());
        again.Dispose();
        Assert.Single(Lines(path), line => line.GetProperty("t").GetString() == "event" && line.GetProperty("kind").GetString() == "prefix");
    }

    [Theory]
    [InlineData("provider")]
    [InlineData("cancel")]
    public async Task FailedResumeRetainsCurrentSessionSnapshotPrefixAndPersistedTarget(string fault)
    {
        Write("source.py", "def Original(): pass\n");
        string id;
        string path;
        using (var persisted = Create(new Handler()))
        {
            await persisted.RunOneShotAsync("save");
            id = persisted.Session.SessionId;
            path = persisted.SessionFilePath;
        }
        var beforeFile = File.ReadAllText(path);
        var builds = 0;
        Task<RepoMapSnapshot> Build(string root, int budget, CancellationToken token)
        {
            ++builds;
            return Repl.BuildRepoMapAsync(root, budget, token);
        }
        var clients = 0;
        var handler = new Handler();
        var errors = new StringWriter();
        using var current = Create(handler, errors: errors, factory: Build, clientFactory: profile =>
        {
            if (++clients == 2 && fault == "provider") throw new IOException("provider failure");
            return new ChatCompletionsClient(new HttpClient(handler), profile);
        });
        var previousSession = current.Session;
        var previousClient = current.Client;
        var snapshot = current.Session.RepoMap;
        Write("source.py", "def Fresh(): pass\n");
        using (var cancel = new CancellationTokenSource())
        {
            if (fault == "cancel") cancel.Cancel();
            if (fault == "cancel")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => current.ResumeAsync(id, null, cancellationToken: cancel.Token));
            else Assert.False(await current.ResumeAsync(id, null));
        }
        Assert.Same(previousSession, current.Session);
        Assert.Same(previousClient, current.Client);
        Assert.Same(snapshot, current.Session.RepoMap);
        Assert.Equal(beforeFile, File.ReadAllText(path));
        var (released, _) = SessionStore.Open(path);
        released.Dispose();
        await current.RunOneShotAsync("still active");
        Assert.EndsWith(snapshot.Text, Prefix(Assert.Single(handler.Bodies)));
        if (fault != "cancel") Assert.Contains("cannot resume session", errors.ToString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task DisabledAndTinyBudgetsProduceNoMapSection(int budget)
    {
        Write("source.py", "def Target(): pass\n");
        var handler = new Handler();
        using var repl = Create(handler, settings: Settings(budget: budget));
        await repl.RunOneShotAsync("describe");
        Assert.Same(RepoMapSnapshot.Empty, repl.Session.RepoMap);
        Assert.DoesNotContain("Repository map", Prefix(Assert.Single(handler.Bodies)));
    }

    [Theory]
    [InlineData("read")]
    [InlineData("discovery")]
    [InlineData("native")]
    public async Task ResumeMapFaultsDoNotFailResume(string fault)
    {
        var source = Write("source.py", "def Original(): pass\n");
        string id;
        using (var persisted = Create(new Handler()))
        {
            await persisted.RunOneShotAsync("save");
            id = persisted.Session.SessionId;
            Assert.Contains("Original", persisted.Session.RepoMap.Text);
        }
        Task<RepoMapSnapshot> Build(string root, int budget, CancellationToken token)
        {
            if (fault == "discovery") return Repl.BuildRepoMapAsync(Path.Combine(root, "missing-root"), budget, token);
            if (fault == "native")
            {
                var language = new LanguageDefinition("broken", "missing-native", [".py"],
                    LanguageRegistry.Default.FindByExtension(".py")!.QueryResourceName);
                return new RepoMapBuilder(new LanguageRegistry([language])).BuildAsync(root, [source], budget, token);
            }
            return Repl.BuildRepoMapAsync(root, budget, token);
        }
        var errors = new StringWriter();
        var handler = new Handler();
        using var resumed = Create(handler, errors: errors, defer: true, factory: Build);
        using (var exclusive = fault == "read" ? new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null)
            Assert.True(await resumed.ResumeAsync(id, null));
        Assert.Equal(id, resumed.Session.SessionId);
        Assert.Same(RepoMapSnapshot.Empty, resumed.Session.RepoMap);
        var stderr = errors.ToString();
        Assert.Single(stderr.Split('\n'), line => line.Contains("prefix changed: repoMap"));
        var expected = fault == "read" ? 0 : 1;
        Assert.Equal(expected, stderr.Split('\n').Count(line => line.StartsWith("warning: repository map unavailable (")
            && line.EndsWith("); continuing without it")));
        Assert.Equal(expected, RepoMapFailures(id).Length);
        await resumed.RunOneShotAsync("next");
        Assert.DoesNotContain("Repository map", Prefix(Assert.Single(handler.Bodies)));
    }

    private JsonElement[] RepoMapFailures(string sessionId)
    {
        var log = Path.Combine(_sessions, sessionId + ".log.jsonl");
        return File.Exists(log)
            ? Lines(log).Where(line => line.GetProperty("kind").GetString() == "repoMapFailed").ToArray()
            : [];
    }

    [Fact]
    public async Task ThrowingFactoryAtStartupFallsBackToEmptyMapWithOneWarningAndDiagnostic()
    {
        Write("source.py", "def Target(): pass\n");
        var errors = new StringWriter();
        var handler = new Handler();
        var calls = 0;
        using var repl = Create(handler, errors: errors, factory: (_, _, _) =>
        {
            ++calls;
            throw new InvalidOperationException("grammar exploded");
        });
        Assert.Equal(1, calls);
        Assert.Same(RepoMapSnapshot.Empty, repl.Session.RepoMap);
        await repl.RunOneShotAsync("describe");
        Assert.DoesNotContain("Repository map", Prefix(Assert.Single(handler.Bodies)));
        var warning = Assert.Single(errors.ToString().Split('\n'), line => line.StartsWith("warning: repository map unavailable"));
        Assert.Equal("warning: repository map unavailable (InvalidOperationException: grammar exploded); continuing without it",
            warning.TrimEnd('\r'));
        var failure = Assert.Single(RepoMapFailures(repl.Session.SessionId));
        Assert.Equal(typeof(InvalidOperationException).FullName, failure.GetProperty("exception").GetString());
        Assert.Equal("grammar exploded", failure.GetProperty("message").GetString());
    }

    [Fact]
    public async Task CreateAsync_ThrowingFactoryAtStartup_FallsBackToEmptyMapAndLogsDiagnostic()
    {
        Write("source.py", "def Target(): pass\n");
        var errors = new StringWriter();
        var handler = new Handler();
        var calls = 0;
        await using var repl = await CreateAsync(handler, errors: errors, factory: (_, _, _) =>
        {
            ++calls;
            throw new InvalidOperationException("grammar exploded");
        });
        Assert.Equal(1, calls);
        Assert.Same(RepoMapSnapshot.Empty, repl.Session.RepoMap);
        await repl.RunOneShotAsync("describe");
        Assert.DoesNotContain("Repository map", Prefix(Assert.Single(handler.Bodies)));
        var warning = Assert.Single(errors.ToString().Split('\n'), line => line.StartsWith("warning: repository map unavailable"));
        Assert.Equal("warning: repository map unavailable (InvalidOperationException: grammar exploded); continuing without it",
            warning.TrimEnd('\r'));
        var failure = Assert.Single(RepoMapFailures(repl.Session.SessionId));
        Assert.Equal(typeof(InvalidOperationException).FullName, failure.GetProperty("exception").GetString());
        Assert.Equal("grammar exploded", failure.GetProperty("message").GetString());
    }

    [Fact]
    public void CancellationDuringStartupMapBuildPropagates()
    {
        Write("source.py", "def Target(): pass\n");
        var errors = new StringWriter();
        Assert.ThrowsAny<OperationCanceledException>(() => Create(new Handler(), errors: errors,
            factory: (_, _, _) => throw new OperationCanceledException()));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var settings = Settings();
        Assert.ThrowsAny<OperationCanceledException>(() => new Repl(_project, settings, settings.Profiles!["first"],
            new ConsoleTerminal(new StringReader(""), new StringWriter(), errors),
            new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(new Handler()), p),
            SessionFolder = _sessions, ProfileName = "first" }, cancellationToken: cancelled.Token));
        Assert.DoesNotContain("warning:", errors.ToString());
    }

    [Theory]
    [InlineData("file")]
    [InlineData("directory")]
    public async Task UnreadableFileOrDirectoryIsSkippedWithoutWarning(string kind)
    {
        if (OperatingSystem.IsWindows()) return;
        Write("healthy.py", "def Healthy(): pass\n");
        var locked = kind == "file" ? Write("locked.py", "def Locked(): pass\n")
            : Path.GetDirectoryName(Write("locked/inner.py", "def Locked(): pass\n"))!;
        UnixFileMode mode = File.GetUnixFileMode(locked);
        var errors = new StringWriter();
        try
        {
            File.SetUnixFileMode(locked, UnixFileMode.None);
            var handler = new Handler();
            using var repl = Create(handler, errors: errors);
            Assert.Contains("Healthy", repl.Session.RepoMap.Text);
            Assert.DoesNotContain("Locked", repl.Session.RepoMap.Text);
            await repl.RunOneShotAsync("describe");
            Assert.Contains("Healthy", Prefix(Assert.Single(handler.Bodies)));
            Assert.Empty(RepoMapFailures(repl.Session.SessionId));
        }
        finally { File.SetUnixFileMode(locked, mode); }
        Assert.DoesNotContain("warning:", errors.ToString());
    }

    [Fact]
    public async Task DiscoveryFaultAndCancellationAreExplicit()
    {
        var missing = await Assert.ThrowsAsync<CodeNinja.Search.SearchException>(
            () => Repl.BuildRepoMapAsync(Path.Combine(_project, "missing"), 1024));
        Assert.Contains(Path.Combine(_project, "missing"), missing.Message);
        Assert.DoesNotContain("rg:", missing.Message);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Repl.BuildRepoMapAsync(_project, 1024, cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Repl.BuildRepoMapAsync(_project, 0, cancelled.Token));
    }

    [Fact]
    public async Task RepoMapHelper_CancelledToken_ThrowsOperationCanceledException_BeforeDiscovery()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        // Even with an invalid directory, OperationCanceledException is thrown first before any search discovery
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => RepoMapHelper.BuildAsync(Path.Combine(_project, "nonexistent"), 1024, cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => RepoMapHelper.BuildAsync(_project, 0, cancelled.Token));
    }

    [Fact]
    public async Task RepoMapHelper_BuildOrFallbackAsync_ThrowsOnCancellation_AndFallsBackOnFailure()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var errors = new StringWriter();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => RepoMapHelper.BuildOrFallbackAsync((_, _, _) => Task.FromResult(RepoMapSnapshot.Empty),
                _project, 1024, errors.WriteLine, cancelled.Token));

        var (snapshot, failure) = await RepoMapHelper.BuildOrFallbackAsync(
            (_, _, _) => throw new InvalidOperationException("forced map fault"),
            _project, 1024, errors.WriteLine, CancellationToken.None);

        Assert.Same(RepoMapSnapshot.Empty, snapshot);
        Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains("warning: repository map unavailable (InvalidOperationException: forced map fault); continuing without it",
            errors.ToString());
    }

    [Fact]
    public async Task RepoMapHelper_NullArguments_ThrowArgumentNullException()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => RepoMapHelper.BuildAsync(null!, 1024));
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => RepoMapHelper.BuildOrFallbackAsync(null, null!, 1024, _ => { }));
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => RepoMapHelper.BuildOrFallbackAsync(null, _project, 1024, (Action<string>)null!));
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => RepoMapHelper.BuildOrFallbackAsync(null, _project, 1024, (ITerminal)null!));
        Assert.Throws<ArgumentNullException>(
            () => RepoMapHelper.WriteRepoMapFailure(null!, new Exception()));
        Assert.Throws<ArgumentNullException>(
            () => RepoMapHelper.WriteRepoMapFailure(new DiagnosticsLog(_sessions, "test-session"), null!));
    }

    private ProgramHarness.Result RunProgram(string[] args, IReadOnlyList<string>? typedLines = null, CancellationToken cancellationToken = default)
    {
        var originalRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
        try
        {
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _project);
            return ProgramHarness.Run(args, typedLines, cancellationToken: cancellationToken);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", originalRoot);
        }
    }

    [Fact]
    public void ProgramStartup_CancelledToken_OneShot_ExitsCode1Cleanly()
    {
        Write("source.py", "def Target(): pass\n");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var result = RunProgram(["--prompt", "hello"], cancellationToken: cancelled.Token);

        Assert.Equal(1, result.ExitCode);
        Assert.DoesNotContain("Unhandled exception", result.Stderr);
        Assert.DoesNotContain("OperationCanceledException", result.Stderr);
    }

    [Fact]
    public void ProgramStartup_CancelledToken_Interactive_ExitsCode1Cleanly()
    {
        Write("source.py", "def Target(): pass\n");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var result = RunProgram([], typedLines: ["/exit"], cancellationToken: cancelled.Token);

        Assert.Equal(1, result.ExitCode);
        Assert.DoesNotContain("Unhandled exception", result.Stderr);
        Assert.DoesNotContain("OperationCanceledException", result.Stderr);
    }

    [Fact]
    public void ProgramStartup_CancellationTokenOverride_ExitsCode1Cleanly()
    {
        Write("source.py", "def Target(): pass\n");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        try
        {
            Program.CancellationTokenOverride = () => cancelled.Token;
            var result = RunProgram(["--prompt", "hello"]);

            Assert.Equal(1, result.ExitCode);
            Assert.DoesNotContain("Unhandled exception", result.Stderr);
            Assert.DoesNotContain("OperationCanceledException", result.Stderr);
        }
        finally
        {
            Program.CancellationTokenOverride = null;
        }
    }

    [Fact]
    public void ProgramStartup_CancellationTriggeredDuringRepoMapConstruction_AbortsCleanly()
    {
        Write("source.py", "def Target(): pass\n");
        CancellationTokenSource? registeredCts = null;
        string? homeInMain = null;
        string? configHomeInMain = null;

        var terminal = new TestStartupCancelTerminal(cts =>
        {
            registeredCts = cts;
            homeInMain = Environment.GetEnvironmentVariable("HOME");
            configHomeInMain = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            // Simulate Ctrl+C / turn cancellation occurring during the startup map build
            cts.Cancel();
        });

        var originalIn = Console.In;
        var originalOut = Console.Out;
        var originalErr = Console.Error;
        var originalRedirect = Program.IsInputRedirectedOverride;
        var originalTerminal = Program.TerminalFactoryOverride;
        var originalRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _project);
            Program.IsInputRedirectedOverride = () => false;
            Program.TerminalFactoryOverride = () => terminal;

            // Token is NOT pre-cancelled before Program.Run entry
            int exitCode = Program.Main([]);

            Assert.Equal(1, exitCode);
            Assert.NotNull(registeredCts);
            Assert.True(registeredCts.IsCancellationRequested);
            Assert.DoesNotContain("Unhandled exception", stderr.ToString());
            Assert.DoesNotContain("OperationCanceledException", stderr.ToString());
            // DW-154: this test calls Main directly, so the fixture is what keeps the developer's user files out.
            Assert.Equal(_userConfig.Home, homeInMain);
            Assert.Equal(_userConfig.ConfigHome, configHomeInMain);
        }
        finally
        {
            Program.TerminalFactoryOverride = originalTerminal;
            Program.IsInputRedirectedOverride = originalRedirect;
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", originalRoot);
            Console.SetOut(originalOut);
            Console.SetError(originalErr);
            Console.SetIn(originalIn);
        }
    }

    private sealed class TestStartupCancelTerminal(Action<CancellationTokenSource> onRegister) : ITerminal
    {
        public bool ReasoningVisible { get; set; }
        public int Width => 80;
        public string? ReadLine() => null;
        public void WriteToolActivity(string lines) { }
        public void Write(string text) { }
        public void WriteLine(string? line = null) { }
        public void WriteReasoningDelta(string delta) { }
        public void CollapseReasoning(TimeSpan duration) { }
        public void WriteRetry(string reason) { }
        public void WriteError(string text) { }
        public void WriteDim(string text) { }
        public void RenderUpdate(string update) { }

        public IDisposable RegisterTurnCancellation(CancellationTokenSource cts)
        {
            onRegister(cts);
            return new NoOpDisposable();
        }

        private sealed class NoOpDisposable : IDisposable
        {
            public void Dispose() { }
        }
    }
}
