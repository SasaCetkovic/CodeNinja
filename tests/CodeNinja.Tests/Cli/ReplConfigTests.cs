using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// <c>/config</c> and <c>/settings</c> in the REPL: set and unset save the settings file, a live key applies to the next
/// turn at once, a startup key from the next start, and an error is one line that changes no file. Hermetic: the user
/// tier is an XDG override.
/// </summary>
public sealed class ReplConfigTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-config-repl-").FullName;
    private readonly StringWriter _stdout = new();
    private readonly StringWriter _stderr = new();

    private string Project => Path.Combine(_root, "project");
    private string Sessions => Path.Combine(_root, "sessions");
    private string Home => Path.Combine(_root, "home");
    private string Xdg => Path.Combine(_root, "config");
    private string UserPath => Path.Combine(Xdg, "codeninja", "settings.json");
    private string LocalPath => Path.Combine(Project, ".codeninja", "settings.local.json");

    public ReplConfigTests()
    {
        Directory.CreateDirectory(Project);
        Directory.CreateDirectory(Home);
        Directory.CreateDirectory(Xdg);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>
    /// Answers every request with <c>done</c>, then reports <c>promptTokens[i]</c> prompt tokens for request <c>i</c> (the
    /// last entry past them; none when empty).
    /// </summary>
    private sealed class Handler(params long[] promptTokens) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            string[] chunks = [FakeChatSse.Text("done")];
            if (promptTokens.Length > 0)
            {
                long tokens = promptTokens[Math.Min(Bodies.Count - 1, promptTokens.Length - 1)];
                chunks = [.. chunks, JsonSerializer.Serialize(new
                {
                    choices = Array.Empty<object>(),
                    usage = new { prompt_tokens = tokens, completion_tokens = 1, total_tokens = tokens + 1 }
                }, TestJson.Options)];
            }
            string sse = string.Concat(chunks.Select(c => $"data: {c}\n\n")) + "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private async Task<Handler> Run(string input, long[]? promptTokens = null, bool restricted = false)
    {
        var settings = new Settings(
            DefaultProfile: "p",
            Profiles: [
                new("p", Model: "m", Endpoint: "https://p.example.com", ApiKey: "k", PromptVariant: "glm",
                    ContextWindow: 100_000)
            ],
            Tools: new ToolSettings(MaxIterations: 10),
            Jev: new JevSettings(ApiKey: "")) { Restricted = restricted };
        var handler = new Handler(promptTokens ?? []);
        await using var repl = await TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("p"),
            new ConsoleTerminal(new StringReader(input), _stdout, _stderr, width: 200),
            new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p), SessionFolder = Sessions, ProfileName = "p",
            InitialMode = AgentMode.Ask, UserHomeOverride = Home, XdgConfigHomeOverride = Xdg });
        Assert.Equal(0, await repl.RunAsync());
        return handler;
    }

    // Non-empty lines without the prompts in front of them.
    private static string[] Lines(string text) =>
        text.Replace("\r\n", "\n").Split('\n').Select(Prompts.StripAll).Where(line => line.Length > 0).ToArray();

    private string[] StdoutLines => Lines(_stdout.ToString());
    private string[] StderrLines => Lines(_stderr.ToString());

    [Fact]
    public async Task SettingALiveKey_SavesIt_AppliesItToTheNextTurnAtOnce()
    {
        // 54% of the window: under the default 60, over the 50 set first. The warning then disarms until the unset
        // raises the threshold back above the fill: 58% stays under the default, 65% warns again.
        var handler = await Run("/config context.warnPercent 50\nhi\n/config context.warnPercent --unset\nagain\nonce more\n/exit\n",
            [54_000, 58_000, 65_000]);

        Assert.Equal(3, handler.Bodies.Count);
        Assert.Collection(StderrLines.Where(line => line.StartsWith("warning:", StringComparison.Ordinal)),
            line => Assert.Contains("54%", line),
            line => Assert.Contains("65%", line));
        Assert.Null(SettingsLoader.LoadAndValidateSettingsFile(UserPath).Context?.WarnPercent);
    }

    [Fact]
    public async Task RestrictedSessionsSaveIntegrationChangesButOnlyApplyTheWarningThreshold()
    {
        await Run("/config editor.variable VISUAL\n/config hooks.maxStopContinuations 2\n" +
                  "/config handoff.testCommands [\"make test\"]\n/config editor.variable --unset\n" +
                  "/config context.warnPercent 50\nhi\n/exit\n", [54_000], restricted: true);

        Assert.Equal(4, StdoutLines.Count(line => line.Contains("Disabled in restricted sessions")));
        Assert.Contains("context.warnPercent", Assert.Single(StdoutLines, line => line.Contains("Applied now.")));
        Assert.Contains(StderrLines, line => line.Contains("54%"));
        var saved = SettingsLoader.LoadAndValidateSettingsFile(UserPath);
        Assert.Null(saved.Editor);
        Assert.Equal(2, saved.Hooks!.MaxStopContinuations);
        Assert.Equal(["make test"], saved.Handoff!.TestCommands);
    }

    [Fact]
    public async Task SettingAStartupKey_SavesIt_ForTheNextStart()
    {
        await Run("/config tools.maxIterations\n/config tools.maxIterations 60\n/config tools.maxIterations\n" +
                  "/config mcp.exposure discovery\n/settings hooks.askDefault deny --local\n/exit\n");

        Assert.Contains("tools.maxIterations = unlimited (default)", StdoutLines);
        Assert.Contains("tools.maxIterations = 60 (user)", StdoutLines);
        Assert.Contains(StdoutLines, line => line.Contains(UserPath) && line.Contains("next start"));
        Assert.Contains(StdoutLines, line => line.Contains(LocalPath) && line.Contains("next start"));
        var saved = SettingsLoader.LoadAndValidateSettingsFile(UserPath);
        Assert.Equal(60, saved.Tools!.MaxIterations);
        Assert.Equal(McpSettings.Discovery, saved.Mcp!.Exposure);
        Assert.Equal("deny", SettingsLoader.LoadAndValidateSettingsFile(LocalPath).Hooks!.AskDefault);
    }

    [Fact]
    public async Task EditorVariable_AppliesAtOnce_AndAValueOtherThanEDITOROrVISUALIsRefused()
    {
        await Run("/config editor.variable VISUAL\n/config editor.variable visual --local\n/exit\n");

        Assert.Contains(StdoutLines, line => line == $"Set editor.variable = \"VISUAL\" in {UserPath}. Applied now.");
        Assert.Equal(["cannot set editor.variable: Expected 'EDITOR' or 'VISUAL' for key 'editor.variable'"], StderrLines);
        Assert.Equal("VISUAL", SettingsLoader.LoadAndValidateSettingsFile(UserPath).Editor!.Variable);
        Assert.False(File.Exists(LocalPath));
    }

    [Fact]
    public async Task Errors_AreOneLineAndChangeNothing()
    {
        await Run("/config nope\n/config context.warnPercent 300\n/config context.warnPercent --unset\n" +
                  "/config search.respectIgnore true --project --local\n/config --unset\n/config --local\n" +
                  "/config context.warnPercent --project\n/exit\n");

        Assert.Collection(StderrLines,
            line => Assert.Contains("nope", line),
            line => Assert.Contains("context.warnPercent", line),
            line => Assert.Contains("context.warnPercent", line));
        Assert.False(File.Exists(UserPath));
        Assert.False(Directory.Exists(Path.Combine(Project, ".codeninja")));
    }
}
