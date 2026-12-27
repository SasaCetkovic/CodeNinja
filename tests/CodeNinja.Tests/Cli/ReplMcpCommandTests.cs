using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Tests.Mcp;
using CodeNinja.Utilities;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// <c>/mcp</c> in the REPL: add (with POSIX-shell word splitting), list and remove write the settings files only. Nothing
/// reaches the provider or the session file, no secret is printed, and an added server is not connected: the session's
/// tool catalog never changes. Hermetic: the user tier is an XDG override.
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
            string chunk = FakeChatSse.Text("done");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"data: {chunk}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private static Settings CreateSettings() => new(
        DefaultProfile: "p",
        Profiles: [
            new("p", Model: "m", Endpoint: "https://p.example.com", ApiKey: "k", PromptVariant: "glm")
        ],
        Tools: new ToolSettings(MaxIterations: 10),
        Jev: new JevSettings(ApiKey: ""));

    private async Task<Handler> RunAsync(string input, McpSettings? mcp = null)
    {
        var handler = new Handler();
        var settings = CreateSettings() with { Mcp = mcp };
        await using var repl = await TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("p"),
            new ConsoleTerminal(new StringReader(input), _stdout, _stderr, width: 400),
            new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p), SessionFolder = Sessions, ProfileName = "p",
            UserHomeOverride = Home, XdgConfigHomeOverride = Xdg });
        Assert.Equal(0, await repl.RunAsync());
        return handler;
    }

    private static string[] Lines(string text) =>
        text.Replace("\r\n", "\n").Split('\n').Select(Prompts.StripAll).Where(line => line.Length > 0).ToArray();

    private static McpServerSettings? Server(string path, string name) =>
        SettingsLoader.LoadAndValidateSettingsFile(path).Mcp?.Servers?.GetValueOrDefault(name);

    private static IEnumerable<string?> ToolNames(string body) =>
        JsonDocument.Parse(body).RootElement.GetProperty("tools").EnumerateArray()
            .Select(tool => tool.GetProperty("function").GetProperty("name").GetString());

    [Fact]
    public async Task AddListAndRemove_WriteTheSettingsFiles_SendNothing_AndNeverPrintASecret()
    {
        var handler = await RunAsync(
            "/mcp add btt --url 'http://127.0.0.1:64832/mcp' --header 'X-Key: header-secret'\n" +
            "/mcp add fs --env \"T=${TOK}\" --env K=env-secret --project -- npx -y @scope/pkg 'a dir' it\\'s\n" +
            "/MCP list\n" +
            "/mcp remove btt\n" +
            "/mcp remove btt\n" +
            "/exit\n");

        // The URL server went to the user tier; the stdio one to the project tier, its words split as a shell would and
        // its ${VAR} kept for the next start to expand.
        var fs = Server(ProjectPath, "fs")!;
        Assert.Equal("npx", fs.Command);
        Assert.Equal(["-y", "@scope/pkg", "a dir", "it's"], fs.Args!);
        Assert.Equal("${TOK}", fs.Env!["T"]);
        Assert.Equal("env-secret", fs.Env!["K"]);

        // The listing showed both servers while they existed; the first remove deleted btt, the second is one error.
        string[] stdout = Lines(_stdout.ToString());
        Assert.Contains(stdout, line => line.StartsWith("btt ", StringComparison.Ordinal) && line.Contains("http://127.0.0.1:64832/mcp"));
        Assert.Contains(stdout, line => line.StartsWith("fs ", StringComparison.Ordinal) && line.Contains("npx"));
        Assert.True(File.Exists(UserPath));
        Assert.Null(Server(UserPath, "btt"));
        Assert.Contains("btt", Assert.Single(Lines(_stderr.ToString())));

        Assert.DoesNotContain("secret", _stdout.ToString() + _stderr.ToString());
        Assert.Empty(handler.Bodies);
        Assert.Empty(Directory.Exists(Sessions) ? Directory.GetFiles(Sessions, "*.jsonl") : []);
    }

    [Fact]
    public async Task AnAddedServer_IsNotConnected_AndTheToolCatalogStaysFrozen()
    {
        var command = ShellQuote.Join([McpMarker.Command, .. McpMarker.Args(Marker)]);
        var handler = await RunAsync($"hi\n/mcp add marker -- {command}\nagain\n/exit\n");

        Assert.Equal(2, handler.Bodies.Count);
        var sent = ToolNames(handler.Bodies[0]).ToArray();
        Assert.NotEmpty(sent);
        Assert.DoesNotContain(sent, name => name!.StartsWith("mcp__", StringComparison.Ordinal));
        Assert.Equal(JsonDocument.Parse(handler.Bodies[0]).RootElement.GetProperty("tools").GetRawText(),
            JsonDocument.Parse(handler.Bodies[1]).RootElement.GetProperty("tools").GetRawText());
        Assert.False(File.Exists(Marker));
        Assert.NotNull(Server(UserPath, "marker"));

        // The very same saved definition must actually run at the next startup.
        await RunAsync("hi\n/exit\n", SettingsLoader.LoadAndValidateSettingsFile(UserPath).Mcp);
        Assert.True(File.Exists(Marker));
    }
}
