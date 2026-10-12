using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Search;
using CodeNinja.Skills;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// <c>/mcp</c> in the REPL: the same syntax as <c>codeninja mcp</c> after POSIX-shell word splitting, the listing,
/// add and remove with their confirmation, usage errors, help, suggestions and the background startup load. Nothing
/// reaches the provider or the session file, and the session's tool catalog never changes. Hermetic: the user tier is
/// an XDG override.
/// </summary>
public sealed class ReplMcpCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-mcp-repl-").FullName;
    private readonly StringWriter _stdout = new();
    private readonly StringWriter _stderr = new();

    private string Project => Path.Combine(_root, "project");
    private string Sessions => Path.Combine(_root, "sessions");
    private string Home => Path.Combine(_root, "home");
    private string Xdg => Path.Combine(_root, "config");
    private string UserPath => Path.Combine(Xdg, "codeninja", "settings.json");
    private string ProjectPath => Path.Combine(Project, ".codeninja", "settings.json");
    private string Marker => Path.Combine(_root, "mcp-started");

    public ReplMcpCommandTests()
    {
        Directory.CreateDirectory(Project);
        Directory.CreateDirectory(Home);
        Directory.CreateDirectory(Xdg);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>Records each request body and answers <c>done</c>.</summary>
    private sealed class Handler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            string chunk = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = "done" } } } });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"data: {chunk}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private static Settings CreateSettings() => new(
        DefaultProfile: "p",
        Profiles: new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
        {
            ["p"] = new(ModelId: "m", Provider: new ProviderSettings("https://p.example.com", "k"), PromptVariant: "glm")
        },
        Tools: new ToolSettings(MaxIterations: 10),
        Jev: new JevSettings(ApiKey: ""));

    private async Task<Repl> CreateReplAsync(Handler handler, string input, bool backgroundLoad = false,
        Func<string, int, CancellationToken, Task<RepoMapSnapshot>>? repoMapFactory = null)
    {
        var settings = CreateSettings();
        return await Repl.CreateAsync(Project, settings, settings.Profiles!["p"],
            new ConsoleTerminal(new StringReader(input), _stdout, _stderr, width: 400),
            new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p), SessionFolder = Sessions, ProfileName = "p",
            RepoMapFactory = repoMapFactory, UserHomeOverride = Home, XdgConfigHomeOverride = Xdg,
            BackgroundLoad = backgroundLoad });
    }

    private async Task<Handler> Run(string input)
    {
        var handler = new Handler();
        await using var repl = await CreateReplAsync(handler, input);
        Assert.Equal(0, await repl.RunAsync());
        return handler;
    }

    private static string[] Lines(string text) =>
        text.Replace("\r\n", "\n").Split('\n').Select(Prompts.StripAll).Where(line => line.Length > 0).ToArray();

    private string[] StdoutLines => Lines(_stdout.ToString());
    private string[] StderrLines => Lines(_stderr.ToString());

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private void AssertNothingSent(Handler handler)
    {
        Assert.Empty(handler.Bodies);
        Assert.Empty(Directory.Exists(Sessions) ? Directory.GetFiles(Sessions, "*.jsonl") : []);
    }

    [Fact]
    public async Task AddWithAQuotedUrl_SavesTheServer_ForTheNextStart_AndSendsNothing()
    {
        var handler = await Run("/mcp add btt --url 'http://127.0.0.1:64832/mcp'\n/exit\n");

        Assert.Contains($"Added MCP server btt to {UserPath}. Applies from the next start.", StdoutLines);
        var server = SettingsLoader.LoadAndValidateSettingsFile(UserPath).Mcp!.Servers!["btt"];
        Assert.Equal(("http", "http://127.0.0.1:64832/mcp"), (server.Type, server.Url));
        Assert.Empty(StderrLines);
        AssertNothingSent(handler);
    }

    [Fact]
    public async Task AddStdio_SplitsTheWordsAsAShellWould()
    {
        await Run("/mcp add fs --env \"T=${TOK}\" --project -- npx -y @scope/pkg 'a dir' it\\'s\n/exit\n");

        Assert.Contains($"Added MCP server fs to {ProjectPath}. Applies from the next start.", StdoutLines);
        var server = SettingsLoader.LoadAndValidateSettingsFile(ProjectPath).Mcp!.Servers!["fs"];
        Assert.Equal("npx", server.Command);
        Assert.Equal(["-y", "@scope/pkg", "a dir", "it's"], server.Args!);
        Assert.Equal("${TOK}", server.Env!["T"]);
    }

    [Fact]
    public async Task List_ShowsTheServers_AndTheCommandWordIgnoresCase()
    {
        Write(UserPath, """{ "mcp": { "servers": { "btt": { "url": "http://h/mcp", "headers": { "X-Key": "header-secret" } } } } }""");
        Write(Path.Combine(Project, ".mcp.json"), """{ "mcpServers": { "fs": { "command": "node", "env": { "K": "env-secret" } } } }""");

        var handler = await Run("/mcp\n/MCP list\n/exit\n");

        string[] expected = ["btt  http   http://h/mcp  (user)", "fs   stdio  node  (.mcp.json)"];
        Assert.Equal([.. expected, .. expected], StdoutLines.Where(line => !line.StartsWith("CodeNinja", StringComparison.Ordinal)));
        Assert.DoesNotContain("secret", _stdout.ToString() + _stderr.ToString());
        AssertNothingSent(handler);
    }

    [Fact]
    public async Task List_WithoutServers_SaysSo()
    {
        await Run("/mcp\n/exit\n");

        Assert.Contains(McpCommand.NoServers, StdoutLines);
    }

    [Fact]
    public async Task Remove_RemovesTheServer_AndAMissingOneIsOneErrorLine()
    {
        Write(UserPath, """{ "mcp": { "servers": { "BTT": { "url": "http://h" } } } }""");

        await Run("/mcp remove btt\n/mcp remove btt\n/exit\n");

        Assert.Contains($"Removed MCP server btt from {UserPath}. Applies from the next start.", StdoutLines);
        Assert.Equal([$"cannot remove btt: not defined in {UserPath}"], StderrLines);
        Assert.Equal("{}\n", File.ReadAllText(UserPath));
    }

    [Fact]
    public async Task AShadowedAdd_IsSavedWithANote()
    {
        Write(ProjectPath, """{ "mcp": { "servers": { "btt": { "url": "http://project" } } } }""");

        await Run("/mcp add btt --url http://user\n/exit\n");

        Assert.Contains($"Added MCP server btt to {UserPath}. Applies from the next start.", StdoutLines);
        Assert.Equal([$"note: {ProjectPath} also defines btt, and its definition applies."], StderrLines);
    }

    [Fact]
    public async Task BadArguments_PrintTheProblemAndTheUsage_AndWriteNothing()
    {
        var handler = await Run(
            "/mcp add btt\n" +
            "/mcp add btt --url http://x --header 'Authorization secret-value'\n" +
            "/mcp add 'b t' --url http://x\n" +
            "/mcp add btt --url http://x --project --local\n" +
            "/mcp bogus\n" +
            "/mcp add a --url \"http://x\n" +
            "/exit\n");

        Assert.Equal(
        [
            "give --url <url> for an HTTP server, or -- <command> [<arg>...] for a stdio server",
            "invalid --header: use \"<Name>: <value>\"",
            "invalid server name 'b t': use letters, digits, '_' and '-'",
            "use --project or --local, not both",
            "Unrecognized command or argument 'bogus'.",
            "unterminated \" quote"
        ], StderrLines);
        Assert.Equal(6, StdoutLines.Count(line => line == McpCommand.ReplUsage));
        Assert.DoesNotContain("secret-value", _stdout.ToString() + _stderr.ToString());
        Assert.False(File.Exists(UserPath));
        Assert.False(Directory.Exists(Path.Combine(Project, ".codeninja")));
        AssertNothingSent(handler);
    }

    [Fact]
    public async Task HelpOption_PrintsTheCommandHelp_WithoutTheUsageLine()
    {
        await Run("/mcp add --help\n/exit\n");

        Assert.Contains(StdoutLines, line => line.Contains("--url", StringComparison.Ordinal));
        Assert.Contains(StdoutLines, line => line.Contains("--header", StringComparison.Ordinal));
        Assert.DoesNotContain(McpCommand.ReplUsage, StdoutLines);
        Assert.Empty(StderrLines);
    }

    [Fact]
    public async Task Help_ListsMcp()
    {
        await Run("/help\n/exit\n");

        Assert.Contains(StdoutLines, line => line.StartsWith("  /mcp [list] ", StringComparison.Ordinal));
        Assert.Contains("  /mcp add <name> --url <url> [--header \"<Name>: <value>\"]... [--project|--local]", StdoutLines);
        Assert.Contains("  /mcp add <name> [--env <NAME>=<value>]... [--project|--local] -- <command> [<arg>...]", StdoutLines);
        Assert.Contains("  /mcp remove <name> [--project|--local]", StdoutLines);
    }

    [Fact]
    public async Task AnAddedServer_IsNotConnected_AndTheToolCatalogStaysFrozen()
    {
        var handler = new Handler();
        await using var repl = await CreateReplAsync(handler,
            $"/mcp add marker -- /bin/sh -c \"touch '{Marker}'\"\nhi\n/exit\n");
        string[] before = repl.Tools.Select(tool => tool.Name).ToArray();

        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(before, repl.Tools.Select(tool => tool.Name));
        string body = Assert.Single(handler.Bodies);
        var sent = JsonDocument.Parse(body).RootElement.GetProperty("tools").EnumerateArray()
            .Select(tool => tool.GetProperty("function").GetProperty("name").GetString()).ToArray();
        Assert.NotEmpty(sent);
        Assert.DoesNotContain(sent, name => name!.StartsWith("mcp__", StringComparison.Ordinal));
        Assert.False(File.Exists(Marker));
        Assert.Contains("marker", SettingsLoader.LoadAndValidateSettingsFile(UserPath).Mcp!.Servers!.Keys);
    }

    [Fact]
    public async Task Mcp_RunsDuringTheBackgroundLoadWithoutWaiting()
    {
        var held = new TaskCompletionSource<RepoMapSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler();
        await using var repl = await CreateReplAsync(handler, "/mcp add btt --url 'http://127.0.0.1:64832/mcp'\n/mcp\n/exit\n",
            backgroundLoad: true, repoMapFactory: (_, _, ct) => held.Task.WaitAsync(ct));
        string[] before = repl.Tools.Select(tool => tool.Name).ToArray();

        Assert.Equal(0, await repl.RunAsync().WaitAsync(TimeSpan.FromSeconds(20)));

        Assert.False(held.Task.IsCompleted);
        Assert.DoesNotContain("loading repository map…", _stderr.ToString());
        Assert.Contains($"Added MCP server btt to {UserPath}. Applies from the next start.", StdoutLines);
        Assert.Contains("btt  http  http://127.0.0.1:64832/mcp  (user)", StdoutLines);
        Assert.Equal(before, repl.Tools.Select(tool => tool.Name));
        AssertNothingSent(handler);
    }

    [Fact]
    public async Task ASkillNamedMcp_DoesNotShadowTheCommand()
    {
        string folder = Directory.CreateDirectory(Path.Combine(Project, ".agents", "skills", "mcp")).FullName;
        File.WriteAllText(Path.Combine(folder, "SKILL.md"), "---\nname: mcp\ndescription: d\n---\nbody");

        var handler = await Run("/mcp\n/exit\n");

        Assert.Contains(McpCommand.NoServers, StdoutLines);
        AssertNothingSent(handler);
    }

    [Fact]
    public void Suggestions_OfferMcpAndItsSubcommands()
    {
        var source = new ReplSuggestions(Project, new Settings(), () => SkillCatalog.Empty, _ => true, Sessions, () => null,
            new SensitiveFiles(Project), _ => Task.FromResult(new List<string>()));
        source.BeginPrompt();

        Assert.Contains("/mcp", source.Suggest("/mc", 3)!.Items.Select(i => i.Item));
        Assert.True(ReplSuggestions.IsBuiltInCommand("/MCP"));
        Assert.Equal(["list", "add", "remove"], source.Suggest("/mcp ", 5)!.Items.Select(i => i.Item));
        var filtered = source.Suggest("/mcp r", 6)!;
        Assert.Equal(["remove"], filtered.Items.Select(i => i.Item));
        Assert.Equal((5, 6), (filtered.Start, filtered.End));
        Assert.Null(source.Suggest("/mcp add btt", 12));
    }
}
