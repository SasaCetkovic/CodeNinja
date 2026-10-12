using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Skills;
using CodeNinja.Tools;

namespace CodeNinja.Tests.Cli;

public sealed class ReplSkillCatalogTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-repl-skills-").FullName;
    private string Project => Path.Combine(_root, "project");
    private string Home => Path.Combine(_root, "home");
    private string Sessions => Path.Combine(_root, "sessions");
    private string Native => Path.Combine(Project, ".agents", "skills");
    private string Claude => Path.Combine(Project, ".claude", "skills");
    private string UserNative => Path.Combine(Home, ".config", "codeninja", "skills");
    private string UserClaude => Path.Combine(Home, ".claude", "skills");
    public void Dispose() => Directory.Delete(_root, true);

    private static string Write(string root, string name, string description)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        string path = Path.Combine(folder, "SKILL.md");
        File.WriteAllText(path, $"---\nname: {name}\ndescription: {description}\n---\nPRIVATE SKILL BODY");
        return path;
    }

    private static Settings Settings(bool claude = true) => new(
        DefaultProfile: "first",
        Profiles: new Dictionary<string, Profile>
        {
            ["first"] = new(ModelId: "first", Provider: new("https://example.com/v1", "key"), PromptVariant: "deepseek"),
            ["second"] = new(ModelId: "second", Provider: new("https://example.com/v1", "key"), PromptVariant: "glm")
        }, Claude: new(Skills: claude));

    private async Task<Repl> CreateAsync(Handler handler, string input = "", StringWriter? errors = null, bool defer = false,
        Settings? settings = null, RepoMapSnapshot? map = null, Func<Profile, Microsoft.Extensions.AI.IChatClient>? factory = null)
    {
        Directory.CreateDirectory(Project);
        settings ??= Settings();
        return await Repl.CreateAsync(Project, settings, settings.Profiles!["first"],
            new ConsoleTerminal(new StringReader(input), new StringWriter(), errors ?? new StringWriter()),
            new ReplOptions { ClientFactory = factory ?? (profile => new ChatCompletionsClient(new HttpClient(handler), profile)),
            SessionFolder = Sessions, ProfileName = "first", InitialMode = AgentMode.Edit,
            RepoMap = map ?? RepoMapSnapshot.Empty, DeferRepoMap = defer,
            RepoMapFactory = (_, _, _) => Task.FromResult(map ?? RepoMapSnapshot.Empty), UserHomeOverride = Home });
    }

    private sealed class Handler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        public Action<int>? OnRequest { get; init; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            OnRequest?.Invoke(Bodies.Count);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"done\"}}]}\n\ndata: [DONE]\n\n",
                    Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private static string Prefix(string body)
    {
        using var json = JsonDocument.Parse(body);
        return Assert.Single(json.RootElement.GetProperty("messages").EnumerateArray(),
            message => message.GetProperty("role").GetString() == "system").GetProperty("content").GetString()!;
    }

    private static JsonElement[] Lines(string path) => File.ReadLines(path)
        .Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();

    private static IEnumerable<JsonElement> RecordedPrefixes(string path) => Lines(path)
        .Where(line => line.TryGetProperty("prefix", out _)).Select(line => line.GetProperty("prefix"));

    [Fact]
    public async Task ActualRequestContainsOnlySortedResolvedMetadataBetweenInstructionsAndMap()
    {
        Write(UserClaude, "z-user", "user Claude");
        Write(UserNative, "c-user", "user native");
        Write(Claude, "b-project", "project Claude");
        string path = Write(Native, "a-native", "project native");
        Write(UserNative, "a-native", "LOWER PRIORITY");
        File.WriteAllText(Path.Combine(Project, "AGENTS.md"), "PROJECT INSTRUCTIONS");
        string resource = Path.Combine(Path.GetDirectoryName(path)!, "resource.txt");
        File.WriteAllText(resource, "PRIVATE RESOURCE");
        using var lockedResource = new FileStream(resource, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var expected = SkillCatalog.Discover(Project, userHomeOverride: Home).Text;
        var errors = new StringWriter();
        var handler = new Handler();
        string source = Path.Combine(Project, "source.py");
        File.WriteAllText(source, "def Target(): pass\n");
        var map = await new RepoMapBuilder().BuildAsync(Project, [source], 1024);
        await using var repl = await CreateAsync(handler, errors: errors, map: map);
        Assert.Equal(0, await repl.RunOneShotAsync("hello"));
        string prefix = Prefix(Assert.Single(handler.Bodies));
        Assert.EndsWith("PROJECT INSTRUCTIONS\n\n" + expected + "\n\n" + map.Text, prefix);
        string rootSpan = "`" + Project + "`";
        string withoutRoot = prefix.Remove(prefix.IndexOf(rootSpan, StringComparison.Ordinal), rootSpan.Length);
        foreach (string privateText in new[] { "PRIVATE SKILL BODY", "PRIVATE RESOURCE", "LOWER PRIORITY", _root })
            Assert.DoesNotContain(privateText, withoutRoot);
        Assert.Empty(errors.ToString());
        await repl.DisposeAsync();
        Assert.Equal(PrefixHashes.Hash(expected), Assert.Single(RecordedPrefixes(repl.SessionFilePath)).GetProperty("catalog").GetString());
    }

    [Fact]
    public async Task DisabledClaudeAndInvalidMetadataWarnInTheSessionLogOnlyAndStillSendTheRequest()
    {
        string invalid = Write(Native, "invalid", "description");
        File.WriteAllText(invalid, "missing frontmatter");
        Write(Native, "healthy", "usable metadata");
        string claude = Write(Claude, "claude-only", "hidden description");
        File.WriteAllText(claude, "invalid disabled file");
        Write(UserClaude, "user-claude", "hidden description");
        var errors = new StringWriter();
        var handler = new Handler();
        await using var repl = await CreateAsync(handler, errors: errors, settings: Settings(claude: false));
        Assert.Equal(0, await repl.RunOneShotAsync("hello"));
        string prefix = Prefix(Assert.Single(handler.Bodies));
        Assert.Contains("healthy: \"usable metadata\"", prefix);
        Assert.DoesNotContain("claude-only", prefix);
        Assert.DoesNotContain("user-claude", prefix);
        Assert.DoesNotContain("warning:", prefix);
        Assert.DoesNotContain("warning:", errors.ToString());
        string logged = Assert.Single(Lines(Path.Combine(Sessions, repl.Session.SessionId + ".log.jsonl")),
            line => line.TryGetProperty("kind", out var kind) && kind.GetString() == "skill-warning")
            .GetProperty("message").GetString()!;
        Assert.StartsWith("warning: cannot discover skill at", logged);
        Assert.Contains(invalid, logged);
    }

    [Fact]
    public async Task StartupSkillDiscoveryWarningsReachTheNewSessionLogOnly()
    {
        string invalid = Write(Native, "broken", "description");
        File.WriteAllText(invalid, "missing frontmatter");
        Write(Native, "healthy", "usable metadata");
        var errors = new StringWriter();
        var handler = new Handler();
        await using var repl = await CreateAsync(handler, errors: errors);
        Assert.Equal(0, await repl.RunOneShotAsync("hello"));
        Assert.DoesNotContain("cannot discover", errors.ToString());
        var logged = Lines(Path.Combine(Sessions, repl.Session.SessionId + ".log.jsonl"))
            .Where(line => line.TryGetProperty("kind", out var kind) && kind.GetString() == "skill-warning")
            .Select(line => line.GetProperty("message").GetString()!).ToArray();
        string warning = Assert.Single(logged);
        Assert.StartsWith("warning: cannot discover skill at", warning);
        Assert.Contains(invalid, warning);
    }

    [Fact]
    public async Task TurnsAndProfileSwitchFreezeCatalogBytesAndPersistTheSameCatalogHash()
    {
        Write(Native, "stable", "original description");
        string catalog = SkillCatalog.Discover(Project, userHomeOverride: Home).Text;
        var errors = new StringWriter();
        var handler = new Handler { OnRequest = count =>
        {
            if (count != 1) return;
            Write(Native, "stable", "changed description");
            File.WriteAllText(Path.Combine(Project, "AGENTS.md"), "updated project instructions");
            string invalid = Write(Native, "invalid", "description");
            File.WriteAllText(invalid, "invalid new metadata");
        }};
        await using var repl = await CreateAsync(handler, "first\nsecond\n/profile second\nthird\n/exit\n", errors);
        Assert.Equal(0, await repl.RunAsync());
        Assert.Equal(3, handler.Bodies.Count);
        Assert.All(handler.Bodies, body => Assert.EndsWith(catalog, Prefix(body)));
        Assert.Single(handler.Bodies.Take(2).Select(Prefix).Distinct(StringComparer.Ordinal));
        Assert.NotEqual(Prefix(handler.Bodies[0]), Prefix(handler.Bodies[2]));
        Assert.Contains("updated project instructions", Prefix(handler.Bodies[2]));
        Assert.DoesNotContain("invalid", errors.ToString());
        await repl.DisposeAsync();
        Assert.All(RecordedPrefixes(repl.SessionFilePath), prefix =>
            Assert.Equal(PrefixHashes.Hash(catalog), prefix.GetProperty("catalog").GetString()));
        Assert.Equal(2, RecordedPrefixes(repl.SessionFilePath).Count());
    }

    [Fact]
    public async Task ResumeRebuildsCatalogPersistsHashAndNamesCatalogOnceThenUnchangedResumeIsQuiet()
    {
        Write(Native, "skill", "original description");
        string id;
        string path;
        string originalHash;
        await using (var first = await CreateAsync(new Handler()))
        {
            await first.RunOneShotAsync("save");
            id = first.Session.SessionId;
            path = first.SessionFilePath;
        }
        originalHash = Assert.Single(RecordedPrefixes(path)).GetProperty("catalog").GetString()!;
        Write(Native, "skill", "fresh description");
        Write(UserNative, "added", "new metadata");
        string fresh = SkillCatalog.Discover(Project, userHomeOverride: Home).Text;
        var handler = new Handler();
        var errors = new StringWriter();
        await using (var resumed = await CreateAsync(handler, errors: errors, defer: true))
        {
            Assert.True(await resumed.ResumeAsync(id, null));
            Assert.Equal(0, await resumed.RunOneShotAsync("next"));
            Assert.EndsWith(fresh, Prefix(Assert.Single(handler.Bodies)));
        }
        string notice = Assert.Single(errors.ToString().Split('\n'), line => line.Contains("prefix changed:"));
        Assert.StartsWith("prefix changed: catalog (", notice);
        var prefixEvent = Assert.Single(Lines(path), line => line.GetProperty("t").GetString() == "event"
            && line.GetProperty("kind").GetString() == "prefix");
        string hash = prefixEvent.GetProperty("prefix").GetProperty("catalog").GetString()!;
        Assert.Equal(PrefixHashes.Hash(fresh), hash);
        Assert.NotEqual(originalHash, hash);
        var quiet = new StringWriter();
        await using (var unchanged = await CreateAsync(new Handler(), errors: quiet, defer: true))
            Assert.True(await unchanged.ResumeAsync(id, null));
        Assert.DoesNotContain("prefix changed", quiet.ToString());
        Assert.Equal(2, RecordedPrefixes(path).Count());
    }

    [Fact]
    public async Task FailedResumeRetainsTheCurrentFrozenCatalogAndLeavesTheTargetUnchanged()
    {
        Write(Native, "skill", "target description");
        string id;
        string path;
        await using (var first = await CreateAsync(new Handler()))
        {
            await first.RunOneShotAsync("save");
            id = first.Session.SessionId;
            path = first.SessionFilePath;
        }
        Write(Native, "skill", "current description");
        string currentCatalog = SkillCatalog.Discover(Project, userHomeOverride: Home).Text;
        int clients = 0;
        var handler = new Handler();
        await using var current = await CreateAsync(handler, factory: profile =>
        {
            if (++clients == 2) throw new IOException("provider failure");
            return new ChatCompletionsClient(new HttpClient(handler), profile);
        });
        string before = File.ReadAllText(path);
        Write(Native, "skill", "uncommitted description");
        Assert.False(await current.ResumeAsync(id, null));
        Assert.Equal(before, File.ReadAllText(path));
        await current.RunOneShotAsync("still active");
        Assert.EndsWith(currentCatalog, Prefix(Assert.Single(handler.Bodies)));
    }

    [Fact]
    public async Task ResumeSkillDiscoveryWarningsAreDeferredToTheCommitPoint()
    {
        string id;
        await using (var previous = await CreateAsync(new Handler()))
        {
            await previous.RunOneShotAsync("save");
            id = previous.Session.SessionId;
        }
        int clients = 0;
        var handler = new Handler();
        var errors = new StringWriter();
        await using var repl = await CreateAsync(handler, errors: errors, factory: profile =>
        {
            if (++clients == 2) throw new IOException("replacement provider failed");
            return new ChatCompletionsClient(new HttpClient(handler), profile);
        });
        Assert.Equal(0, await repl.RunOneShotAsync("outgoing"));
        string outgoingId = repl.Session.SessionId;
        string invalid = Path.Combine(Directory.CreateDirectory(Path.Combine(Native, "broken")).FullName, "SKILL.md");
        File.WriteAllText(invalid, "no frontmatter here");
        string agents = Directory.CreateDirectory(Path.Combine(Project, ".agents", "agents")).FullName;
        File.WriteAllText(Path.Combine(agents, "helper.md"),
            "---\nname: helper\ndescription: Uses a broken skill.\nskills: [broken]\n---\nbody");
        string[] Warnings(string sessionId, params string[] kinds)
        {
            string logPath = Path.Combine(Sessions, sessionId + ".log.jsonl");
            return File.Exists(logPath)
                ? Lines(logPath).Where(line => line.TryGetProperty("kind", out var kind) && kinds.Contains(kind.GetString()))
                    .Select(line => line.GetProperty("kind").GetString() + ": " + line.GetProperty("message").GetString()).ToArray()
                : [];
        }
        string[] SkillWarnings(string sessionId) => Warnings(sessionId, "skill-warning")
            .Select(entry => entry["skill-warning: ".Length..]).ToArray();

        // DW-95: fail after discovery, before the commit point.
        Assert.False(await repl.ResumeAsync(id, null));
        Assert.Contains("cannot resume session", errors.ToString());
        Assert.Contains("replacement provider failed", errors.ToString());
        Assert.DoesNotContain("cannot discover skill", errors.ToString());
        Assert.DoesNotContain("unknown skill", errors.ToString());
        Assert.Empty(SkillWarnings(id));
        Assert.Empty(SkillWarnings(outgoingId));

        Assert.True(await repl.ResumeAsync(id, null));
        // DW-187: after the commit point the warnings are in the resumed session's log only, skill before agent.
        Assert.DoesNotContain("cannot discover skill", errors.ToString());
        Assert.DoesNotContain("unknown skill", errors.ToString());
        string warning = Assert.Single(SkillWarnings(id));
        Assert.StartsWith("warning: cannot discover skill at", warning);
        Assert.Contains(invalid, warning);
        var logged = Warnings(id, "skill-warning", "agent-warning");
        Assert.Equal(2, logged.Length);
        Assert.StartsWith("skill-warning: ", logged[0]);
        Assert.StartsWith("agent-warning: ", logged[1]);
        Assert.Contains("unknown skill 'broken'", logged[1]);
        Assert.Empty(SkillWarnings(outgoingId));
    }
}
