using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Providers;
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

    private static Settings Settings() => new(
        DefaultProfile: "first",
        Profiles: new Dictionary<string, Profile>
        {
            ["first"] = new(ModelId: "first", Provider: new("https://example.com/v1", "key"), PromptVariant: "deepseek"),
            ["second"] = new(ModelId: "second", Provider: new("https://example.com/v1", "key"), PromptVariant: "glm")
        }, Claude: new(Skills: true));

    private async Task<Repl> CreateAsync(Handler handler, string input = "", StringWriter? errors = null, RepoMapSnapshot? map = null)
    {
        Directory.CreateDirectory(Project);
        var settings = Settings();
        return await TestRepl.CreateAsync(Project, settings, settings.Profiles!["first"],
            new ConsoleTerminal(new StringReader(input), new StringWriter(), errors ?? new StringWriter()),
            new ReplOptions { ClientFactory = profile => new ChatCompletionsClient(new HttpClient(handler), profile),
            SessionFolder = Sessions, ProfileName = "first", InitialMode = AgentMode.Edit,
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

    /// <summary>The prefixes the session file records: the header's, then each prefix event's.</summary>
    private IEnumerable<JsonElement> RecordedPrefixes() => SessionFiles.Lines(SessionFiles.Single(Sessions))
        .Where(line => line.TryGetProperty("prefix", out _)).Select(line => line.GetProperty("prefix"));

    /// <summary>A part's recorded hash: the lowercase hex SHA-256 of its UTF-8 text (AD-14).</summary>
    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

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
        Assert.Equal(Hash(expected), Assert.Single(RecordedPrefixes()).GetProperty("catalog").GetString());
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
        Assert.All(RecordedPrefixes(), prefix => Assert.Equal(Hash(catalog), prefix.GetProperty("catalog").GetString()));
        Assert.Equal(2, RecordedPrefixes().Count());
    }
}
