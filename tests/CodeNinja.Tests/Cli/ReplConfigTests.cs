using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Providers;
using CodeNinja.Search;
using CodeNinja.Skills;
using CodeNinja.Tools;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// <c>/config</c> and <c>/settings</c> in the REPL: the listing, one key, set and unset with their confirmation, live
/// keys applied at once, usage and unknown-key errors, help, suggestions and the background startup load. Nothing
/// reaches the provider or the session file. Hermetic: the user tier is an XDG override.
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
    /// Serves request <c>i</c> the SSE chunks <c>responses[i]</c>, or the answer <c>done</c> past the script, then reports
    /// <c>promptTokens[i]</c> prompt tokens (the last entry past them; none when empty).
    /// </summary>
    private sealed class Handler(string[][]? responses = null, params long[] promptTokens) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            int index = Bodies.Count - 1;
            var chunks = responses is not null && index < responses.Length ? responses[index] : [Content("done")];
            if (promptTokens.Length > 0)
            {
                long tokens = promptTokens[Math.Min(index, promptTokens.Length - 1)];
                chunks = [.. chunks, JsonSerializer.Serialize(new
                {
                    choices = Array.Empty<object>(),
                    usage = new { prompt_tokens = tokens, completion_tokens = 1, total_tokens = tokens + 1 }
                })];
            }
            string sse = string.Concat(chunks.Select(c => $"data: {c}\n\n")) + "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private sealed class Hooks(Func<string, HookProcessOutput> run) : IHookProcessExecutor
    {
        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds,
            CancellationToken cancellationToken = default) => Task.FromResult(run(command));
    }

    private static string Content(string text) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text } } } });

    private static string ToolCall(string id, string name, object arguments) =>
        JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    delta = new
                    {
                        tool_calls = new[]
                        {
                            new { index = 0, id, type = "function", function = new { name, arguments = JsonSerializer.Serialize(arguments) } }
                        }
                    },
                    finish_reason = "tool_calls"
                }
            }
        });

    private static Settings CreateSettings(HookSettings? hooks = null) => new(
        DefaultProfile: "p",
        Profiles: new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
        {
            ["p"] = new(ModelId: "m", Provider: new ProviderSettings("https://p.example.com", "k"), PromptVariant: "glm",
                ContextWindow: 100_000)
        },
        Tools: new ToolSettings(MaxIterations: 10),
        Hooks: hooks,
        Jev: new JevSettings(ApiKey: ""));

    private async Task<Repl> CreateReplAsync(Handler handler, string input, bool backgroundLoad = false,
        Func<string, int, CancellationToken, Task<RepoMapSnapshot>>? repoMapFactory = null, Settings? settings = null,
        AgentMode mode = AgentMode.Ask, IHookProcessExecutor? hooks = null)
    {
        settings ??= CreateSettings();
        return await Repl.CreateAsync(Project, settings, settings.Profiles!["p"],
            new ConsoleTerminal(new StringReader(input), _stdout, _stderr, width: 200),
            new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p), SessionFolder = Sessions, ProfileName = "p",
            InitialMode = mode, HookExecutor = hooks, RepoMapFactory = repoMapFactory, UserHomeOverride = Home,
            XdgConfigHomeOverride = Xdg, BackgroundLoad = backgroundLoad });
    }

    private async Task<Handler> Run(string input, params long[] promptTokens)
    {
        var handler = new Handler(null, promptTokens);
        await using var repl = await CreateReplAsync(handler, input);
        Assert.Equal(0, await repl.RunAsync());
        return handler;
    }

    // Non-empty lines without the prompts in front of them.
    private static string[] Lines(string text) =>
        text.Replace("\r\n", "\n").Split('\n').Select(WithoutPrompts).Where(line => line.Length > 0).ToArray();

    private static string WithoutPrompts(string line) => Prompts.StripAll(line);

    private string[] StdoutLines => Lines(_stdout.ToString());
    private string[] StderrLines => Lines(_stderr.ToString());

    [Fact]
    public async Task Config_ListsEveryKeyWithItsValueAndSource_AndSendsNothing()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(UserPath)!);
        File.WriteAllText(UserPath, """{ "tools": { "maxIterations": 60 } }""");

        var handler = await Run("/config\n/exit\n");

        Assert.Contains(StdoutLines, line => line.StartsWith("context.warnPercent ", StringComparison.Ordinal)
            && line.EndsWith("  60  (default)", StringComparison.Ordinal));
        Assert.Contains(StdoutLines, line => line.StartsWith("tools.maxIterations ", StringComparison.Ordinal)
            && line.EndsWith("  60  (user)", StringComparison.Ordinal));
        Assert.Equal(SettingsEditor.Catalog.Count,
            StdoutLines.Count(line => SettingsEditor.Catalog.Any(key => line.StartsWith(key.Name + " ", StringComparison.Ordinal))));
        Assert.Empty(handler.Bodies);
        Assert.Empty(Directory.Exists(Sessions) ? Directory.GetFiles(Sessions, "*.jsonl") : []);
    }

    [Fact]
    public async Task Config_Key_ShowsEachLayerAndTheEffectiveValue_AndTheAliasDoesTheSame()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(UserPath)!);
        File.WriteAllText(UserPath, """{ "context": { "warnPercent": 70 } }""");

        await Run("/config context.warnPercent\n/SETTINGS Context.WarnPercent\n/exit\n");

        string[] expected = ["context.warnPercent = 70 (user)", "  default  60", $"  user     70  {UserPath}"];
        Assert.Equal([.. expected, .. expected], StdoutLines.Where(line => !line.StartsWith("CodeNinja", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task SettingALiveKey_SavesIt_AppliesItToTheNextTurnAtOnce()
    {
        // 54% of the window: under the default 60, over the 50 set below.
        await Run("/config context.warnPercent 50\nhi\n/exit\n", 54_000);

        Assert.Contains($"Set context.warnPercent = 50 in {UserPath}. Applied now.", StdoutLines);
        Assert.Contains(ContextMeter.WarningLine(54, 50), StderrLines);
        Assert.Equal(50, SettingsLoader.LoadAndValidateSettingsFile(UserPath).Context!.WarnPercent);
    }

    [Fact]
    public async Task UnsettingALiveKey_AppliesTheLowerValueAtOnce()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(UserPath)!);
        File.WriteAllText(UserPath, """{ "context": { "warnPercent": 50 } }""");
        var settings = CreateSettings() with { Context = new ContextSettings(WarnPercent: 50) };
        var handler = new Handler(null, 54_000);
        await using var repl = await CreateReplAsync(handler, "/config context.warnPercent --unset\nhi\n/exit\n", settings: settings);

        Assert.Equal(0, await repl.RunAsync());

        // 54% is over the 50 the session started with, but under the default 60 that applies once it is unset.
        Assert.Contains($"Removed context.warnPercent from {UserPath}. Applied now.", StdoutLines);
        Assert.DoesNotContain(StderrLines, line => line.StartsWith("warning: the context", StringComparison.Ordinal));
        Assert.Single(handler.Bodies);
    }

    [Fact]
    public async Task RaisingWarnPercentAboveTheFill_RearmsTheWarning()
    {
        // 54% warns at 50 and disarms; 70 is above that fill, so the 75% of the next turn warns again.
        await Run("/config context.warnPercent 50\nhi\n/config context.warnPercent 70\nagain\n/exit\n", 54_000, 75_000);

        Assert.Equal([ContextMeter.WarningLine(54, 50), ContextMeter.WarningLine(75, 70)],
            StderrLines.Where(line => line.StartsWith("warning: the context", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task SettingMaxStopContinuations_LimitsTheNextTurnsContinuations()
    {
        var settings = CreateSettings(new HookSettings(MaxStopContinuations: 3,
            Stop: [new(Matcher: "*", Hooks: [new HookCommandEntry(Command: "always-block")])]));
        var stopHook = new Hooks(_ => new HookProcessOutput(0, "{\"decision\":\"block\",\"reason\":\"more\"}", "", false,
            TimeSpan.FromMilliseconds(1)));
        var handler = new Handler();
        await using var repl = await CreateReplAsync(handler, "/config hooks.maxStopContinuations 1\nwork\n/exit\n", settings: settings,
            hooks: stopHook);

        Assert.Equal(0, await repl.RunAsync());

        Assert.Contains($"Set hooks.maxStopContinuations = 1 in {UserPath}. Applied now.", StdoutLines);
        // The turn and one continuation, not three.
        Assert.Equal(2, handler.Bodies.Count);
    }

    [Fact]
    public async Task SettingTestCommands_ChangesWhatTheNextHandoffShows()
    {
        var handler = new Handler(
        [
            [ToolCall("b1", "Bash", new { command = "make() { echo checked; }; make check" })],
            [ToolCall("b2", "Bash", new { command = "dotnet() { echo ignored; }; dotnet test" })],
            [Content("done")],
            [Content("### Decisions\n- None.\n\n### Dead ends\n- None.\n\n### Next steps\n- None.")]
        ]);
        await using var repl = await CreateReplAsync(handler,
            "/config handoff.testCommands [\"make check\"]\nRun checks\n/handoff\nn\n/exit\n", mode: AgentMode.Edit);

        Assert.Equal(0, await repl.RunAsync());

        Assert.Contains($"Set handoff.testCommands = [\"make check\"] in {UserPath}. Applied now.", StdoutLines);
        string text = File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(Project, ".agents", "handoffs"))));
        Assert.Contains("## Latest test output\n\n`make() { echo checked; }; make check` (exit code 0)\n\n```text\nchecked\n```\n", text);
    }

    [Fact]
    public async Task SettingAStartupKey_SavesIt_ForTheNextStart()
    {
        await Run("/config tools.maxIterations 60\n/settings hooks.askDefault deny --local\n/exit\n");

        Assert.Contains($"Set tools.maxIterations = 60 in {UserPath}. Applies from the next start.", StdoutLines);
        Assert.Contains($"Set hooks.askDefault = \"deny\" in {LocalPath}. Applies from the next start.", StdoutLines);
        Assert.Equal(60, SettingsLoader.LoadAndValidateSettingsFile(UserPath).Tools!.MaxIterations);
    }

    [Fact]
    public async Task Unset_RemovesTheKey_AndAShadowedSetGetsANote()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LocalPath)!);
        File.WriteAllText(LocalPath, """{ "context": { "maxHandoffs": 1 } }""");

        await Run("/config context.maxHandoffs 5\n/config --local context.maxHandoffs --unset\n/exit\n");

        // Only one-shot runs read context.maxHandoffs, so it is a next-start key.
        Assert.Contains($"Set context.maxHandoffs = 5 in {UserPath}. Applies from the next start.", StdoutLines);
        Assert.Contains($"note: {LocalPath} also sets context.maxHandoffs, and its value applies.", StderrLines);
        Assert.Contains($"Removed context.maxHandoffs from {LocalPath}. Applies from the next start.", StdoutLines);
        Assert.Equal("{}\n", File.ReadAllText(LocalPath));
    }

    [Fact]
    public async Task Errors_AreOneLineAndChangeNothing()
    {
        await Run("/config nope\n/config context.warnPercent 300\n/config context.warnPercent --unset\n" +
                  "/config search.respectIgnore true --project --local\n/config --unset\n/config --local\n" +
                  "/config context.warnPercent --project\n/exit\n");

        Assert.Equal(
        [
            "unknown setting 'nope'; type /config to list the settings",
            "cannot set context.warnPercent: Expected an integer from 1 to 100 for key 'context.warnPercent'",
            $"cannot unset context.warnPercent: not set in '{UserPath}'"
        ], StderrLines);
        Assert.Equal(4, StdoutLines.Count(line => line == Repl.ConfigUsage));
        Assert.False(File.Exists(UserPath));
        Assert.False(Directory.Exists(Path.Combine(Project, ".codeninja")));
    }

    [Fact]
    public async Task Help_ListsConfig()
    {
        await Run("/help\n/exit\n");

        Assert.Contains(StdoutLines, line => line.StartsWith("  /config [<key> [<value>|--unset]] [--project|--local]", StringComparison.Ordinal));
        Assert.Contains("alias /settings", _stdout.ToString());
    }

    [Fact]
    public async Task UnsetWithAValue_PrintsTheUsageAndChangesNothing()
    {
        const string original = """{ "context": { "warnPercent": 50 } }""";
        Directory.CreateDirectory(Path.GetDirectoryName(UserPath)!);
        File.WriteAllText(UserPath, original);

        await Run("/config context.warnPercent 70 --unset\n/config --unset context.warnPercent 70\n/exit\n");

        Assert.Equal(2, StdoutLines.Count(line => line == Repl.ConfigUsage));
        Assert.Equal(original, File.ReadAllText(UserPath));
    }

    [Fact]
    public async Task AFlagWordInsideTheValue_IsPartOfTheValue()
    {
        await Run("/config handoff.testCommands [\"x --local y\"]\n/exit\n");

        Assert.Equal(["x --local y"], SettingsLoader.LoadAndValidateSettingsFile(UserPath).Handoff!.TestCommands!);
        Assert.False(File.Exists(LocalPath));
    }

    [Theory]
    [InlineData("/config")]
    [InlineData("/settings")]
    public async Task Config_RunsDuringTheBackgroundLoadWithoutWaiting(string command)
    {
        var held = new TaskCompletionSource<RepoMapSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler();
        await using var repl = await CreateReplAsync(handler, $"{command} context.warnPercent 70\n{command}\n/exit\n", backgroundLoad: true,
            repoMapFactory: (_, _, ct) => held.Task.WaitAsync(ct));

        Assert.Equal(0, await repl.RunAsync().WaitAsync(TimeSpan.FromSeconds(20)));

        Assert.False(held.Task.IsCompleted);
        Assert.DoesNotContain("loading repository map…", _stderr.ToString());
        Assert.Contains($"Set context.warnPercent = 70 in {UserPath}. Applied now.", StdoutLines);
        Assert.Contains(StdoutLines, line => line.StartsWith("context.warnPercent ", StringComparison.Ordinal)
            && line.EndsWith("  70  (user)", StringComparison.Ordinal));
        Assert.Empty(handler.Bodies);
    }

    private ReplSuggestions Suggestions(Func<Settings>? effective = null)
    {
        var source = new ReplSuggestions(Project, new Settings(), () => SkillCatalog.Empty, _ => true, Sessions, () => null,
            new SensitiveFiles(Project), _ => Task.FromResult(new List<string>()), effective);
        source.BeginPrompt();
        return source;
    }

    [Fact]
    public void Suggestions_OfferConfigAndItsKeysWithTheirEffectiveValues()
    {
        var effective = SettingsLoader.MergeSettings(BuiltInProfiles.GetDefaultSettings(),
            new Settings(Context: new ContextSettings(WarnPercent: 75)));
        var source = Suggestions(() => effective);

        Assert.Contains("/config", source.Suggest("/co", 3)!.Items.Select(i => i.Item));
        Assert.True(ReplSuggestions.IsBuiltInCommand("/settings"));
        Assert.True(ReplSuggestions.IsBuiltInCommand("/CONFIG"));

        var keys = source.Suggest("/config ", 8)!;
        Assert.Equal(SettingsEditor.Catalog.Select(k => k.Name), keys.Items.Select(i => i.Item));
        Assert.Equal("75", keys.Items.Single(i => i.Item == "context.warnPercent").Description);

        var filtered = source.Suggest("/settings context.w", 19)!;
        Assert.Equal(["context.warnPercent"], filtered.Items.Select(i => i.Item));
        Assert.Equal((10, 19), (filtered.Start, filtered.End));
        Assert.Null(source.Suggest("/config context.warnPercent 7", 29));
    }

    [Fact]
    public void Suggestions_ShowTheEffectiveValueOfEachPrompt()
    {
        int warnPercent = 60;
        var source = Suggestions(() => SettingsLoader.MergeSettings(BuiltInProfiles.GetDefaultSettings(),
            new Settings(Context: new ContextSettings(WarnPercent: warnPercent))));
        string Shown() => source.Suggest("/config context.warnPercent", 27)!.Items.Single().Description;

        Assert.Equal("60", Shown());
        warnPercent = 70;
        Assert.Equal("60", Shown());
        source.BeginPrompt();
        Assert.Equal("70", Shown());
    }

    [Fact]
    public void Suggestions_WithoutAnEffectiveSource_ShowTheGivenSettings()
    {
        var keys = Suggestions().Suggest("/config tools.bash.t", 20)!;

        Assert.Equal("tools.bash.timeout", Assert.Single(keys.Items).Item);
    }

    [Fact]
    public async Task ASkillNamedSettingsOrConfig_DoesNotShadowTheCommand()
    {
        foreach (string name in new[] { "settings", "config" })
        {
            string folder = Directory.CreateDirectory(Path.Combine(Project, ".agents", "skills", name)).FullName;
            File.WriteAllText(Path.Combine(folder, "SKILL.md"), $"---\nname: {name}\ndescription: d\n---\nbody");
        }

        var handler = await Run("/settings\n/config\n/exit\n");

        Assert.Empty(handler.Bodies);
        Assert.Equal(2, StdoutLines.Count(line => line.StartsWith("context.warnPercent ", StringComparison.Ordinal)));
    }
}
