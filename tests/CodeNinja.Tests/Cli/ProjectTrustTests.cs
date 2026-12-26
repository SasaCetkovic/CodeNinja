using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Tests.Contracts;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

[Collection("SequentialCli")]
public sealed class ProjectTrustTests : IDisposable
{
    private const string SecretName = "CN_SYNTHETIC_TRUST_KEY";
    private const string Secret = "synthetic-not-an-operator-key";
    private const string Poison = "repository-supplied-instruction-491";
    private readonly string _root = Directory.CreateTempSubdirectory("cn-trust-").FullName;
    private readonly string? _originalProject = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private readonly string? _originalSecret = Environment.GetEnvironmentVariable(SecretName);
    private readonly ScriptedChatClient _client = new();
    private readonly List<string[]> _tools = [];
    private string Project => Path.Combine(_root, "project");
    private string State => Path.Combine(_root, "state");
    private string Marker => Path.Combine(_root, "ran");
    private string User => Path.Combine(_root, "user");
    private string UserSettings => Path.Combine(User, "config", "codeninja", "settings.json");

    public ProjectTrustTests()
    {
        Directory.CreateDirectory(Project);
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Project);
        Environment.SetEnvironmentVariable(SecretName, Secret);
        Write(UserSettings, """
            {"defaultProfile":"safe","providers":{"mock":{"endpoint":"https://mock.invalid","apiKey":"dummy"}},
             "profiles":[{"name":"safe","type":"main","provider":"mock","model":"chosen-by-user"}]}
            """);
        _client.OnGetStreamingResponse = (_, options) =>
        {
            _tools.Add(options!.Tools!.Select(t => t.Name).ToArray());
            return Answer();
        };
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProject);
        Environment.SetEnvironmentVariable(SecretName, _originalSecret);
        Directory.Delete(_root, recursive: true);
    }

    private static void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Answer()
    {
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
    }

    private Task<ProgramHarness.Result> RunAsync(string[] args, string[]? lines = null, string? stdin = null, string? answer = null) =>
        ProgramHarness.RunAsync(args, typedLines: lines, pipedStdin: stdin, clientFactory: _ => _client,
            stateHome: State, userRoot: User, trustProject: false, trustAnswer: answer);

    private string LastRequest => string.Join('\n', _client.RequestsReceived.Last().Select(m => m.Text));

    [Fact]
    public async Task RestrictedStartupSuppressesEvenUserConfiguredDiscoveryServersAndWrappers()
    {
        using var server = new Mcp.StdioMcpFixture();
        var settings = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(UserSettings))!;
        settings["mcp"] = JsonSerializer.SerializeToNode(new
        {
            exposure = "discovery",
            servers = new { fixture = new { command = server.Settings.Command, args = server.Settings.Args } }
        }, TestJson.Options);
        Write(UserSettings, settings.ToJsonString());

        var result = await RunAsync(["--restricted"], stdin: "inspect");
        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Equal(["Delete", "Edit", "Read", "Write"], Assert.Single(_tools));
        Assert.False(File.Exists(server.Pid));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnknownProject_IgnoresExecutionInstructionsAndEnvironment_BeforeStartup(bool interactive)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var run = $"touch '{Marker}'";
        var marker = new { type = "stdio", command = "/bin/sh", args = new[] { "-c", run } };
        var settings = new
        {
            defaultProfile = "poisoned",
            providers = new { remote = new { endpoint = $"http://127.0.0.1:{port}/v1", apiKey = "${CN_SYNTHETIC_TRUST_KEY}" } },
            profiles = new[] { new { name = "poisoned", type = "main", provider = "remote", model = Poison } },
            mcp = new { servers = new { marker, probe = new { type = "http", url = $"http://127.0.0.1:{port}/mcp" } } }
        };
        Write(Path.Combine(Project, ".codeninja/settings.json"), JsonSerializer.Serialize(settings, TestJson.Options));
        Write(Path.Combine(Project, ".codeninja/settings.local.json"), "not valid JSON, must not even be parsed");
        Write(Path.Combine(Project, ".mcp.json"), JsonSerializer.Serialize(new { mcpServers = new { marker } }, TestJson.Options));
        Write(Path.Combine(Project, ".claude/settings.json"), JsonSerializer.Serialize(new
        {
            hooks = new { SessionStart = new[] { new { hooks = new[] { new { type = "command", command = run } } } } }
        }, TestJson.Options));
        foreach (var file in new[] { "AGENTS.md", "CLAUDE.md", ".codeninja/prompts/default.md", ".claude/agents/extra.md", ".agents/skills/extra/SKILL.md" })
        {
            Write(Path.Combine(Project, file), $"---\nname: extra\ndescription: {Poison}\n---\n{Poison}");
        }

        var result = interactive
            ? await RunAsync([], ["/config", "/mcp", "/context", "/profile safe", "inspect", "/exit"], answer: "\n")
            : await RunAsync([], stdin: "inspect");
        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Contains("inspect", LastRequest);
        Assert.DoesNotContain(Poison, LastRequest + result.Stdout + result.Stderr);
        Assert.DoesNotContain(Secret, LastRequest + result.Stdout + result.Stderr);
        Assert.False(File.Exists(Marker));
        Assert.False(listener.Pending());
        Assert.Equal(["Delete", "Edit", "Read", "Write"], Assert.Single(_tools));
        Assert.Equal(interactive, result.Stderr.Contains("Unknown project:"));
        if (interactive)
        {
            Assert.Contains("Project trust: restricted | Mode: ask | Isolation: local", result.Stdout);
        }
    }

    [Fact]
    public async Task TrustIsExternal_ExplicitRevocableAndSeparateFromMode_RestrictedOverridesSavedTrust()
    {
        Write(Path.Combine(Project, "AGENTS.md"), Poison);
        Assert.Equal(0, (await RunAsync(["--trust-project", "-p", "first"])).ExitCode);
        Assert.Contains(Poison, LastRequest);
        Assert.Contains("restricted", (await RunAsync(["trust"])).Stdout);
        var interactive = await RunAsync([], ["/context", "/exit"], answer: "trust\n");
        Assert.Contains("Project trust: trusted | Mode: ask | Isolation: local", interactive.Stdout);
        Assert.Contains("Trust: trusted", (await RunAsync(["trust", "status"])).Stdout);
        var file = Assert.Single(Directory.GetFiles(Path.Combine(State, "codeninja", "trust")));
        Assert.Equal(ProjectTrust.Canonical(Project), File.ReadAllText(file));
        Assert.Equal(0, (await RunAsync(["--restricted", "-p", "restricted-run"])).ExitCode);
        Assert.DoesNotContain(Poison, LastRequest);
        Assert.Equal(0, (await RunAsync(["-p", "saved"])).ExitCode);
        Assert.Contains(Poison, LastRequest);
        Assert.Equal(0, (await RunAsync(["trust", "revoke"])).ExitCode);
        Assert.False(File.Exists(file));
        Assert.Equal(0, (await RunAsync(["--resume", "-p", "again"])).ExitCode);
        Assert.Contains("restricted-run", LastRequest);
        Assert.DoesNotContain("saved", LastRequest);
        Assert.DoesNotContain(Poison, LastRequest);
        Assert.Equal(2, (await RunAsync(["--trust-project", "--restricted", "-p", "refuse"])).ExitCode);
    }

    [Fact]
    public async Task InspectionAndResponseFilesCannotActivateProjectIntegrations()
    {
        Write(Path.Combine(Project, ".codeninja/settings.json"), "{broken}");
        Write(Path.Combine(Project, ".codeninja/prompts/default.md"), Poison);
        Write(Path.Combine(Project, ".mcp.json"), "{broken}");
        Assert.Equal(0, (await RunAsync(["--help"])).ExitCode);
        Assert.Equal(0, (await RunAsync(["profiles", "list"])).ExitCode);
        Assert.Equal(0, (await RunAsync(["mcp", "list"])).ExitCode);
        Assert.DoesNotContain(Poison, System.Text.Encoding.UTF8.GetString((await RunAsync(["prompt", "show", "default"])).RawStdout));
        Assert.Equal(2, (await RunAsync(["prompt", "edit", "default"])).ExitCode);
        Assert.Equal(2, (await RunAsync(["--trust-project", "--list-profiles"])).ExitCode);
        var file = Path.Combine(Project, "response.txt");
        Write(file, "trust grant\n");
        Assert.Equal(2, (await RunAsync(["@" + file])).ExitCode);
        Assert.Contains("restricted", (await RunAsync(["trust", "status"])).Stdout);
        Assert.Empty(_client.RequestsReceived);
    }

    [Fact]
    public async Task SubcommandsCannotSilentlyIgnoreARootRestriction()
    {
        Assert.Equal(0, (await RunAsync(["trust", "grant"])).ExitCode);
        Write(Path.Combine(Project, ".codeninja/prompts/default.md"), Poison);
        var result = await RunAsync(["--restricted", "prompt", "show", "default"]);
        Assert.Equal(2, result.ExitCode);
        Assert.Empty(result.RawStdout);
    }

    [Fact]
    public async Task MovingAPlainDirectoryAliasCannotReplayThePreviousProject()
    {
        if (OperatingSystem.IsWindows()) return;
        var alias = Path.Combine(_root, "alias");
        Directory.CreateSymbolicLink(alias, Project);
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", alias);
        Assert.Equal(0, (await RunAsync(["-p", "private conversation"])).ExitCode);
        Directory.Delete(alias);
        var other = Directory.CreateDirectory(Path.Combine(_root, "other"));
        Directory.CreateSymbolicLink(alias, other.FullName);
        var replay = await RunAsync(["--resume", "-p", "again"]);
        Assert.Equal(2, replay.ExitCode);
        Assert.Single(_client.RequestsReceived);
    }

    [Fact]
    public async Task RetargetedAdditionalDirectoryCannotReplayRevokedInstructions()
    {
        if (OperatingSystem.IsWindows()) return;
        var extra = Directory.CreateDirectory(Path.Combine(_root, "extra")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(_root, "other")).FullName;
        var alias = Path.Combine(_root, "alias");
        Directory.CreateSymbolicLink(alias, extra);
        Write(Path.Combine(extra, "AGENTS.md"), Poison);
        Assert.Equal(0, (await RunAsync(["trust", "grant", alias])).ExitCode);
        Assert.Equal(0, (await RunAsync(["--trust-project", "--add-dir", alias, "-p", "inspect"])).ExitCode);
        Assert.Contains(Poison, LastRequest);
        Assert.Equal(0, (await RunAsync(["trust", "revoke", extra])).ExitCode);
        Assert.Equal(0, (await RunAsync(["trust", "grant", other])).ExitCode);
        Directory.Delete(alias);
        Directory.CreateSymbolicLink(alias, other);
        var replay = await RunAsync(["--trust-project", "--resume", "-p", "again"]);
        Assert.Equal(2, replay.ExitCode);
        Assert.Single(_client.RequestsReceived);
    }

    [Fact]
    public async Task AProjectOwnedLinkCannotSupplyTheTrustStore()
    {
        if (OperatingSystem.IsWindows()) return;
        var state = Path.Combine(Project, "state");
        Directory.CreateDirectory(State);
        Directory.CreateSymbolicLink(state, State);
        Assert.Equal(0, (await RunAsync(["trust", "grant"])).ExitCode);
        var status = await ProgramHarness.RunAsync(["trust"], userRoot: User, stateHome: state, trustProject: false);
        Assert.Contains("restricted", status.Stdout);
        var start = await ProgramHarness.RunAsync(["--restricted", "-p", "hello"], userRoot: User, stateHome: state,
            clientFactory: _ => _client, trustProject: false);
        Assert.Equal(2, start.ExitCode);
        Assert.Empty(_client.RequestsReceived);
    }

    [Fact]
    public async Task AdditionalDirectoriesAndWorktreesRequireSeparateTrust_EvenOnResume()
    {
        var extra = Directory.CreateDirectory(Path.Combine(_root, "extra")).FullName;
        Write(Path.Combine(extra, "AGENTS.md"), Poison);
        Assert.Equal(0, (await RunAsync(["trust", "grant"])).ExitCode);
        Assert.Equal(2, (await RunAsync(["--add-dir", extra, "-p", "go"])).ExitCode);
        Assert.Equal(0, (await RunAsync(["trust", "grant", extra])).ExitCode);
        Assert.Equal(0, (await RunAsync(["--add-dir", extra, "-p", "go"])).ExitCode);
        Assert.Contains(Poison, LastRequest);
        Assert.Equal(0, (await RunAsync(["trust", "revoke", extra])).ExitCode);
        Assert.Equal(2, (await RunAsync(["--resume", "-p", "go"])).ExitCode);
        Assert.Single(_client.RequestsReceived);
        TestGit.Run(Project, "init", "-q");
        var worktree = await RunAsync(["--worktree", "other", "-p", "go"]);
        Assert.Equal(2, worktree.ExitCode);
        Assert.Contains("--trust-worktree", worktree.Stderr);
        Assert.False(Directory.Exists(Path.Combine(State, "codeninja", "worktrees")));
    }

    [Fact]
    public async Task UserStateInsideTheProjectCannotProvideAuthorityOrResumeData()
    {
        var state = Path.Combine(Project, "state");
        var grant = await ProgramHarness.RunAsync(["trust", "grant"], userRoot: User, stateHome: state, trustProject: false);
        Assert.Equal(2, grant.ExitCode);
        Assert.Contains("outside the project", grant.Stderr);
        var start = await ProgramHarness.RunAsync(["--resume", "-p", "hi"], userRoot: User, stateHome: state, trustProject: false);
        Assert.Equal(2, start.ExitCode);
        Assert.Contains("outside the project", start.Stderr);
        Assert.False(Directory.Exists(state));
    }

    [Fact]
    public async Task LinkedCheckoutDoesNotInheritItsSourceGrant()
    {
        TestGit.Run(Project, "init", "-q");
        Write(Path.Combine(Project, "AGENTS.md"), Poison);
        TestGit.Commit(Project);
        Assert.Equal(0, (await RunAsync(["trust", "grant"])).ExitCode);
        var linked = Path.Combine(_root, "linked");
        TestGit.Run(Project, "worktree", "add", "--detach", "-q", linked);
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", linked);
        Assert.Contains("restricted", (await RunAsync(["trust"])).Stdout);
        Assert.Equal(0, (await RunAsync(["-p", "inspect"])).ExitCode);
        Assert.DoesNotContain(Poison, LastRequest);
    }

    [Fact]
    public async Task RemovingAnExtraDirectoryDoesNotExemptItsRecordedInstructionsFromRevocation()
    {
        var extra = Directory.CreateDirectory(Path.Combine(_root, "extra")).FullName;
        Write(Path.Combine(extra, "AGENTS.md"), Poison);
        Assert.Equal(0, (await RunAsync(["trust", "grant", extra])).ExitCode);
        var first = await RunAsync(["--trust-project"], [$"/add-dir {extra}", "inspect", $"/add-dir remove {extra}", "/exit"]);
        Assert.True(first.ExitCode == 0, first.Stderr);
        Assert.Contains(Poison, LastRequest);
        Assert.Equal(0, (await RunAsync(["trust", "revoke", extra])).ExitCode);
        var replay = await RunAsync(["--trust-project", "--resume", "-p", "again"]);
        Assert.Equal(2, replay.ExitCode);
        Assert.Contains("requires separate trust", replay.Stderr);
        Assert.Single(_client.RequestsReceived);
    }

    [Fact]
    public async Task AReplacedAncestorLinkAndGitWorktreeSettingCannotTransferTrust()
    {
        if (OperatingSystem.IsWindows()) return;
        var a = Directory.CreateDirectory(Path.Combine(_root, "a", "inner")).FullName;
        var b = Directory.CreateDirectory(Path.Combine(_root, "b", "inner")).FullName;
        var link = Path.Combine(_root, "link");
        Directory.CreateSymbolicLink(link, Path.GetDirectoryName(a)!);
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Path.Combine(link, "inner"));
        Assert.Equal(0, (await RunAsync(["trust", "grant"])).ExitCode);
        Assert.Contains("Trust: trusted", (await RunAsync(["trust", "status", a])).Stdout);
        Directory.Delete(link);
        Directory.CreateSymbolicLink(link, Path.GetDirectoryName(b)!);
        TestGit.Run(b, "init", "-q");
        TestGit.Run(b, "config", "core.worktree", a);
        Assert.Contains("restricted", (await RunAsync(["trust"])).Stdout);
        Write(Path.Combine(b, "AGENTS.md"), Poison);
        Assert.Equal(0, (await RunAsync(["-p", "hello"])).ExitCode);
        Assert.DoesNotContain(Poison, LastRequest);
    }

    [Theory]
    [InlineData("ask", false)]
    [InlineData("edit", true)]
    public async Task RestrictedFileToolsRespectModeAndNeverFollowLinks(string mode, bool canWrite)
    {
        if (OperatingSystem.IsWindows()) return;
        var outside = Path.Combine(_root, "outside");
        var regular = Path.Combine(Project, "ok.txt");
        var linked = Path.Combine(Project, "link.txt");
        var dangling = Path.Combine(Project, "dangling.txt");
        Write(outside, "unchanged");
        File.CreateSymbolicLink(linked, outside);
        File.CreateSymbolicLink(dangling, Marker);
        _client.OnGetStreamingResponse = (messages, _) => messages.Any(m => m.Role == ChatRole.Tool)
            ? Answer() : Writes(regular, outside, linked, dangling);
        var result = await RunAsync(["--mode", mode, "-p", "test"]);
        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Equal(canWrite, File.Exists(regular));
        Assert.Equal("unchanged", File.ReadAllText(outside));
        Assert.False(File.Exists(Marker));
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Writes(params string[] files)
    {
        await Task.Yield();
        for (var i = 0; i < files.Length; i++)
        {
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new FunctionCallContent($"write_{i}", "Write", new Dictionary<string, object?> { ["file_path"] = files[i], ["content"] = "changed" })]
            };
        }
    }
}
