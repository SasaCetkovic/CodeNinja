using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Tests.Providers;

namespace CodeNinja.Tests.Cli;

[Collection("SequentialCli")]
public sealed class ProgramHarnessPresetTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-presets-").FullName;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private readonly List<int> _budgets = [];
    private readonly ResponsesHandler _wire = new();
    private string Project => Path.Combine(_root, "project");
    private string User => Path.Combine(_root, "operator");
    private string SettingsPath => Path.Combine(Project, ".codeninja", "settings.json");
    private string SessionId => SessionFiles.IdOf(SessionFiles.Single(SessionPaths.GetSessionFolder(Project, Path.Combine(User, "state"))));

    public ProgramHarnessPresetTests()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        var user = Directory.CreateDirectory(Path.Combine(User, "config", "codeninja"));
        File.WriteAllText(Path.Combine(user.FullName, "settings.json"), """
            {
              "defaultProfile":"first", "tools":{"shell":"bash"}, "jev":{"enabled":false},
              "providers":{"fixture":{"endpoint":"https://test.invalid/v1","apiKey":"synthetic"}},
              "profiles":[
                {"name":"first","type":"main","provider":"fixture","model":"one","promptVariant":"glm","effort":"high"},
                {"name":"second","type":"main","provider":"fixture","model":"two","promptVariant":"kimi","effort":"high"},
                {"name":"external","type":"sub","provider":"codex"}
              ]
            }
            """);
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Project);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        _wire.Dispose();
        CommandLineTests.DeleteBestEffort(_root);
    }

    private void Script(params string[] replies)
    {
        foreach (var chunk in replies)
        {
            _wire.Enqueue(() => ResponsesHandler.Sse($"data: {chunk}\n\ndata: [DONE]\n\n"));
        }
    }

    private Task<ProgramHarness.Result> RunAsync(string[] args, params string[] lines) =>
        ProgramHarness.RunAsync(args, lines.Length == 0 ? null : lines,
            profile => new ChatCompletionsClient(new HttpClient(_wire, disposeHandler: false), profile, disposeHttpClient: true),
            userRoot: User, repoMapFactory: (_, budget, _) =>
            {
                _budgets.Add(budget);
                return Task.FromResult(new RepoMapSnapshot("MAP SNAPSHOT", [], 0, 0, 0, 0));
            });

    private static string[] Names(JsonElement request) => request.GetProperty("tools").EnumerateArray()
        .Select(tool => tool.GetProperty("function").GetProperty("name").GetString()!).ToArray();
    private static string Prefix(JsonElement request) => request.GetProperty("messages")[0].GetProperty("content").GetString()!;
    private static string Answer => FakeChatSse.Text("ok");

    [Theory]
    [InlineData("\"pretend\"")]
    [InlineData("{\"preset\":\"unknown\"}")]
    [InlineData("{\"preset\":\"lean\",\"repoMapTokens\":-1}")]
    [InlineData("{\"preset\":\"lean\",\"repoMapTokens\":1.1}")]
    [InlineData("{\"preset\":\"lean\",\"tools\":[\"Read\"]}")]
    [InlineData("{\"preset\":\"custom\"}")]
    [InlineData("{\"preset\":\"custom\",\"tools\":[]}")]
    [InlineData("{\"preset\":\"custom\",\"tools\":[\"Read\",\"Read\"]}")]
    [InlineData("{\"preset\":\"custom\",\"tools\":[\"read\"]}")]
    [InlineData("{\"preset\":\"custom\",\"tools\":[\"InvalidToolCall\"]}")]
    [InlineData("{\"preset\":\"custom\",\"tools\":[\"McpCall\"]}")]
    [InlineData("{\"preset\":\"custom\",\"tools\":[\"mcp__test__find\"]}")]
    [InlineData("{\"preset\":\"custom\",\"tools\":[\"PowerShell\",\"Read\"]}")]
    [InlineData("{\"preset\":\"custom\",\"tools\":[\"Bash\"]}")]
    [InlineData("{\"preset\":\"custom\",\"tools\":[\"Zsh\"]}")]
    [InlineData("{\"preset\":\"custom\",\"tools\":[\"Read\",\"Zsh\"]}")]
    [InlineData("{\"preset\":\"minimal\",\"repoMapTokens\":1}")]
    public async Task InvalidHarnessFailsBeforeProviderAccess(string config)
    {
        File.WriteAllText(SettingsPath, "{\"harness\":" + config + "}");
        var result = await RunAsync(["-p", "task"]);
        Assert.Equal(2, result.ExitCode);
        Assert.Contains("harness", result.Stderr);
        Assert.Empty(_wire.Requests);
        Assert.Empty(_budgets);
    }

    [Fact]
    public async Task CustomExposesSelectedZshInPromptAndSchemasWithItsOwnTimeout()
    {
        File.WriteAllText(SettingsPath, """
            {"tools":{"shell":"zsh","bash":{"timeout":99},"zsh":{"timeout":23}},"harness":{"preset":"custom","tools":["Read","Zsh"]}}
            """);
        Script(Answer);
        var result = await RunAsync(["-p", "task"]);
        Assert.True(result.ExitCode == 0, result.Stderr);
        var request = Assert.Single(_wire.Requests).Json();
        Assert.Equal(["Read", "Zsh"], Names(request));
        Assert.Contains("`Zsh`", Prefix(request));
        Assert.DoesNotContain("`Bash`", Prefix(request));
        var description = request.GetProperty("tools")[1].GetProperty("function").GetProperty("description").GetString();
        Assert.Contains("up to 23000 ms", description);
        Assert.DoesNotContain("Prefer the Read, Grep, Glob", description);
    }

    [Fact]
    public async Task LocalTrustIsNotExecutionIsolation()
    {
        var result = await RunAsync(["--trust-project", "--harness", "minimal", "-p", "task"]);
        Assert.Equal(2, result.ExitCode);
        Assert.Contains("verified Docker isolation", result.Stderr);
        Assert.Empty(_wire.Requests);
        Assert.Empty(_budgets);
    }

    [Fact]
    public async Task StandardKeepsTheOriginalPrefixAndOrderedSchemas()
    {
        Script(Answer, Answer);
        Assert.Equal(0, (await RunAsync(["-p", "task"])).ExitCode);
        Assert.Equal(0, (await RunAsync(["--harness", "standard", "-p", "task"])).ExitCode);
        var before = _wire.Requests[0].Json();
        var after = _wire.Requests[1].Json();
        Assert.Equal([4096, 4096], _budgets);
        Assert.EndsWith("MAP SNAPSHOT", Prefix(before));
        Assert.Equal(["Agent", "Bash", "ChatPost", "ChatRead", "Delete", "Edit", "Glob", "Grep", "LSP", "Read", "RequestInput", "Search", "Skill", "Symbols", "Write"], Names(before));
        Assert.Equal(Prefix(before), Prefix(after));
        Assert.Equal(before.GetProperty("tools").GetRawText(), after.GetProperty("tools").GetRawText());
    }

    [Fact]
    public async Task LeanFreezesSchemasAndBudgetAcrossTurnsAndProfileChanges()
    {
        Script(Answer, Answer, Answer);
        var skills = Directory.CreateDirectory(Path.Combine(Project, ".agents", "skills", "sample"));
        File.WriteAllText(Path.Combine(skills.FullName, "SKILL.md"), "---\nname: sample\ndescription: hidden skill catalog\n---\nbody");
        File.WriteAllText(SettingsPath, """{"harness":{"preset":"lean"},"tools":{"shell":"powershell"}}""");
        var result = await RunAsync([], "task", "/context", "again", "/profile second", "next");
        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Contains("Harness: lean | repo map budget: 512 tokens | schemas: 5", result.Stdout);
        Assert.Contains("built-in tools", result.Stdout);
        Assert.Equal([512], _budgets);
        Assert.Equal(3, _wire.Requests.Count);
        var first = _wire.Requests[0].Json();
        Assert.All(_wire.Requests, captured =>
        {
            var body = captured.Json();
            Assert.Equal(["Edit", "Grep", "PowerShell", "Read", "Write"], Names(body));
            Assert.Equal(first.GetProperty("tools").GetRawText(), body.GetProperty("tools").GetRawText());
            Assert.DoesNotContain("Prefer the Read, Grep, Glob", captured.Body);
            Assert.DoesNotContain("hidden skill catalog", Prefix(body));
            Assert.DoesNotContain("`Bash`", Prefix(body));
            Assert.DoesNotContain("`Delete`", Prefix(body));
            Assert.Contains("`PowerShell`", Prefix(body));
            Assert.EndsWith("MAP SNAPSHOT", Prefix(body));
        });
        Assert.Equal(Prefix(first), Prefix(_wire.Requests[1].Json()));
        Assert.NotEqual(Prefix(first), Prefix(_wire.Requests[2].Json()));
        Assert.Equal("two", _wire.Requests[2].Json().GetProperty("model").GetString());
    }

    [Fact]
    public async Task MergedBudgetAndToolsComeFromCurrentStartupNotResumedHistory()
    {
        Script(Answer, Answer, Answer);
        File.WriteAllText(SettingsPath, """{"harness":{"preset":"lean"}}""");
        var local = Path.Combine(Project, ".codeninja", "settings.local.json");
        File.WriteAllText(local, """{"harness":{"repoMapTokens":37}}""");
        Assert.Equal(0, (await RunAsync(["-p", "first"])).ExitCode);
        var id = SessionId;
        File.WriteAllText(local, """{"harness":{"repoMapTokens":0}}""");
        Assert.Equal(0, (await RunAsync(["--resume", id, "-p", "second"])).ExitCode);
        File.WriteAllText(local, """{"harness":{"preset":"custom","tools":["Read"]}}""");
        Assert.Equal(0, (await RunAsync(["--resume", id, "-p", "third"])).ExitCode);
        Assert.Equal([37, 4096], _budgets);
        Assert.EndsWith("MAP SNAPSHOT", Prefix(_wire.Requests[0].Json()));
        Assert.DoesNotContain("MAP SNAPSHOT", Prefix(_wire.Requests[1].Json()));
        Assert.Equal(["Read"], Names(_wire.Requests[2].Json()));
        Assert.DoesNotContain("`Edit`", Prefix(_wire.Requests[2].Json()));
    }

    [Fact]
    public async Task IncompatibleDefaultCannotBlockResumeOrReplaceASupportedActiveProfile()
    {
        var prompts = Directory.CreateDirectory(Path.Combine(Project, ".codeninja", "prompts"));
        File.WriteAllText(Path.Combine(prompts.FullName, "glm.md"), "Use `Delete`.");
        File.WriteAllText(SettingsPath, """{"harness":{"preset":"lean"}}""");
        Script(Answer, Answer, Answer);
        var run = await RunAsync(["--profile", "second"], "first", "/profile first", "again");
        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Contains("unavailable tool 'Delete'", run.Stderr);
        var id = SessionId;
        var resume = await RunAsync(["--resume", id, "-p", "continue"]);
        Assert.True(resume.ExitCode == 0, resume.Stderr);
        Assert.Equal(3, _wire.Requests.Count);
        Assert.All(_wire.Requests, captured =>
        {
            Assert.Equal("two", captured.Json().GetProperty("model").GetString());
            Assert.Equal(Prefix(_wire.Requests[0].Json()), Prefix(captured.Json()));
        });
        var invalid = await RunAsync(["--profile", "first", "--resume", id, "-p", "must not run"]);
        Assert.Equal(2, invalid.ExitCode);
        Assert.Contains("unavailable tool 'Delete'", invalid.Stderr);
        Assert.Equal(3, _wire.Requests.Count);
    }

    [Fact]
    public async Task PlanRequiresWriteAtStartupDuringModeChangesAndOnInteractiveResume()
    {
        File.WriteAllText(SettingsPath, """{"harness":{"preset":"custom","tools":["Read","Edit"]}}""");
        var rejected = await RunAsync(["--mode", "plan", "-p", "task"]);
        Assert.Equal(2, rejected.ExitCode);
        Assert.Contains("without Write", rejected.Stderr);
        Script(Answer, Answer);
        var plan = await RunAsync(["--harness", "lean", "--mode", "plan"], "first");
        Assert.True(plan.ExitCode == 0, plan.Stderr);
        var resume = await RunAsync(["--resume", SessionId], "no request");
        Assert.NotEqual(0, resume.ExitCode);
        Assert.Contains("without Write", resume.Stderr);
        var ask = await RunAsync([], "/plan", "second");
        Assert.True(ask.ExitCode == 0, ask.Stderr);
        Assert.Contains("without Write", ask.Stderr);
        Assert.Equal(2, _wire.Requests.Count);
        Assert.Contains("ask: read-only", _wire.Requests[1].Body);
    }

    [Fact]
    public async Task RestrictedLeanNeverRestoresShellOrSearch()
    {
        File.WriteAllText(SettingsPath, "invalid ignored project");
        Script(Answer);
        var result = await RunAsync(["--restricted", "--harness", "lean", "-p", "task"]);
        Assert.True(result.ExitCode == 0, result.Stderr);
        var body = Assert.Single(_wire.Requests).Json();
        Assert.Equal(["Edit", "Read", "Write"], Names(body));
        Assert.DoesNotContain("Bash", body.GetProperty("messages").GetRawText());
        Assert.Empty(_budgets);
    }

    [Theory]
    [InlineData("fresh")]
    [InlineData("fork")]
    public async Task ChildCannotRestoreOmittedToolsOrBypassScope(string context)
    {
        File.WriteAllText(SettingsPath, """{"harness":{"preset":"custom","tools":["Agent","Read","Write"]}}""");
        var existing = Path.Combine(Project, "keep.txt");
        var outside = Path.Combine(Project, "outside.txt");
        File.WriteAllText(existing, "keep");
        Script(FakeChatSse.ToolCall("Agent", new { description = "worker", prompt = "task", context, writeScope = new[] { "allowed/**" } }),
            FakeChatSse.ToolCall("Delete", new { file_path = existing }, "hidden"),
            FakeChatSse.ToolCall("Write", new { file_path = outside, content = "never" }, "scope"),
            Answer, Answer);
        var result = await RunAsync(["--mode", "edit", "-p", "task"]);
        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Equal(5, _wire.Requests.Count);
        var first = _wire.Requests[0].Json();
        var child = _wire.Requests[1].Json();
        Assert.Equal(context == "fork", Prefix(child) == Prefix(first));
        Assert.DoesNotContain("RequestInput", Prefix(child));
        Assert.All(_wire.Requests, r => Assert.Equal(["Agent", "Read", "Write"], Names(r.Json())));
        Assert.Contains("outside the write scope", _wire.Requests[3].Body);
        Assert.Equal("keep", File.ReadAllText(existing));
        Assert.False(File.Exists(outside));
    }

    [Fact]
    public async Task LeanKeepsBlockingHooksAndSensitiveSearchFiltering()
    {
        var denied = Path.Combine(Project, "denied.txt");
        File.WriteAllText(Path.Combine(Project, ".env"), "TOKEN=fixture-needle-private");
        File.WriteAllText(Path.Combine(Project, "visible.txt"), "fixture-needle-public");
        var hooks = Directory.CreateDirectory(Path.Combine(Project, ".claude"));
        File.WriteAllText(Path.Combine(hooks.FullName, "settings.json"), """
            {"hooks":{"PreToolUse":[{"matcher":"Write","hooks":[{"type":"command","command":"echo fixture-block >&2; exit 2"}]}]}}
            """);
        Script(FakeChatSse.ToolCall("Write", new { file_path = denied, content = "never" }, "blocked"),
            FakeChatSse.ToolCall("Grep", new { pattern = "fixture-needle", output_mode = "content" }, "search"), Answer);
        var result = await RunAsync(["--harness", "lean", "--mode", "edit", "-p", "task"]);
        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.False(File.Exists(denied));
        var messages = _wire.Requests[^1].Json().GetProperty("messages").GetRawText();
        Assert.Contains("fixture-block", messages);
        Assert.Contains("fixture-needle-public", messages);
        Assert.DoesNotContain("fixture-needle-private", messages);
    }

    [Fact]
    public async Task CustomSchemasAndChatInstructionsNameOnlyExposedTools()
    {
        File.WriteAllText(SettingsPath, """{"harness":{"preset":"custom","tools":["ChatRead","Write"]}}""");
        Script(Answer);
        var result = await RunAsync([], "/chat hello", "task");
        Assert.True(result.ExitCode == 0, result.Stderr);
        var body = Assert.Single(_wire.Requests).Json();
        Assert.Equal(["ChatRead", "Write"], Names(body));
        Assert.DoesNotContain("ChatPost", body.GetRawText());
        Assert.DoesNotContain("Prefer the Edit tool", body.GetRawText());
    }

    [Fact]
    public async Task DirectoryContextAndOversizeReadDoNotRecommendHiddenToolsToRootOrChild()
    {
        File.WriteAllText(SettingsPath, """{"harness":{"preset":"custom","tools":["Agent","Read"]},"tools":{"read":{"maxFullChars":80}}}""");
        var extra = Directory.CreateDirectory(Path.Combine(_root, "extra"));
        File.WriteAllText(Path.Combine(extra.FullName, "AGENTS.md"), "extra instructions");
        var file = Path.Combine(extra.FullName, "large.txt");
        File.WriteAllText(file, new string('x', 100));
        Assert.Equal(0, (await RunAsync(["trust", "grant", extra.FullName])).ExitCode);
        Script(FakeChatSse.ToolCall("Agent", new { description = "worker", prompt = "task" }),
            FakeChatSse.ToolCall("Read", new { file_path = file, full = true }, "oversize"), Answer, Answer);
        var run = await RunAsync(["--add-dir", extra.FullName, "-p", "task"]);
        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Equal(4, _wire.Requests.Count);
        Assert.All(_wire.Requests, captured =>
        {
            var messages = captured.Json().GetProperty("messages").GetRawText();
            Assert.Contains("extra instructions", messages);
            Assert.DoesNotContain("Delete", messages);
            Assert.DoesNotContain("Grep", messages);
        });
        Assert.Contains("tools.read.maxFullChars", _wire.Requests[2].Body);
    }

    [Fact]
    public async Task ConfigCannotPublishAnIncompleteCustomPreset()
    {
        var result = await RunAsync([], "/config harness.preset custom --project");
        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Contains("custom requires", result.Stderr);
        Assert.False(File.Exists(SettingsPath));
    }

    [Fact]
    public async Task NamedAndWildcardExternalRunnersAreNeitherAdvertisedNorReplacedWithNativeChildren()
    {
        File.WriteAllText(SettingsPath, """
            {"harness":{"preset":"custom","tools":["Agent","Read"]},
             "agents":{"runners":{"*":"codex","reviewer":"codeninja"}}}
            """);
        Script(FakeChatSse.ToolCall("Agent", new { description = "worker", prompt = "task" }, "unnamed"),
            FakeChatSse.ToolCall("Agent", new { description = "worker", prompt = "task", subagent_type = "explorer" }, "named"), Answer);
        var result = await RunAsync(["-p", "task"]);
        Assert.True(result.ExitCode == 0, result.Stderr);
        var tools = _wire.Requests[0].Json().GetProperty("tools").GetRawText();
        Assert.Contains("reviewer", tools);
        Assert.Contains("without subagent_type are disabled", tools);
        Assert.DoesNotContain("codex", tools);
        Assert.DoesNotContain("explorer", tools);
        var replies = _wire.Requests[2].Json().GetProperty("messages").EnumerateArray()
            .Where(m => m.GetProperty("role").GetString() == "tool").ToArray();
        Assert.Equal(2, replies.Length);
        Assert.All(replies, message => Assert.Contains("external runners cannot enforce", message.GetRawText()));
    }

    [Fact]
    public async Task ExternalRunnerProfilesCannotBypassTheParentToolList()
    {
        File.WriteAllText(SettingsPath, """{"harness":{"preset":"custom","tools":["Agent","Read"]}}""");
        Script(FakeChatSse.ToolCall("Agent", new { model = "external", description = "worker", prompt = "task" }), Answer);
        Assert.Equal(0, (await RunAsync(["-p", "task"])).ExitCode);
        Assert.Equal(2, _wire.Requests.Count);
        Assert.DoesNotContain("external", _wire.Requests[0].Json().GetProperty("tools").GetRawText());
        Assert.Contains("external profiles cannot enforce", _wire.Requests[1].Body);
    }
}
