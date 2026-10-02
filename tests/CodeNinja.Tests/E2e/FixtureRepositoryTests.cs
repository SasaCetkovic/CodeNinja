using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Skills;

namespace CodeNinja.Tests.E2e;

/// <summary>
/// Keeps the e2e fixture repository (<c>tests/e2e/fixture</c>) loadable by CodeNinja's own loaders: its project skill,
/// its stdio MCP server in <c>.mcp.json</c> and its Claude Code PreToolUse hook. Home and XDG folders are isolated so
/// user settings, skills and hooks on the machine never take part.
/// </summary>
public sealed class FixtureRepositoryTests : IDisposable
{
    private const string HookReason =
        "Blocked by project policy: commits and pushes are made by the maintainer. Leave your changes uncommitted.";

    private readonly string _root = Directory.CreateTempSubdirectory("cn-e2e-fixture-").FullName;
    private string Home => Path.Combine(_root, "home");
    private string XdgConfig => Path.Combine(_root, "xdg-config");
    private static string Fixture => Path.Combine(FindRepoRoot(), "tests", "e2e", "fixture");

    public FixtureRepositoryTests()
    {
        Directory.CreateDirectory(Home);
        Directory.CreateDirectory(XdgConfig);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string FindRepoRoot()
    {
        string? dir = Directory.GetCurrentDirectory();
        while (dir != null && !File.Exists(Path.Combine(dir, "CodeNinja.slnx")))
        {
            dir = Directory.GetParent(dir)?.FullName;
        }

        return dir ?? throw new InvalidOperationException("Could not find repository root containing CodeNinja.slnx");
    }

    private Settings LoadSettings(StringWriter stderr) =>
        SettingsLoader.Load(Fixture, xdgConfigHomeOverride: XdgConfig, userHomeOverride: Home, stderr: stderr);

    [Fact]
    public void ChangelogSkillIsDiscoveredWithoutWarnings()
    {
        var warnings = new List<string>();
        var stderr = new StringWriter();
        var settings = LoadSettings(stderr);

        var catalog = SkillCatalog.Discover(Fixture, settings, Home, XdgConfig, warnings.Add);

        Assert.Empty(warnings);
        var skill = Assert.Single(catalog.Entries);
        Assert.Equal("changelog", skill.Name);
        Assert.Contains("CHANGELOG.md", skill.Description);
        Assert.Equal(Path.GetFullPath(Path.Combine(Fixture, ".agents", "skills", "changelog", "SKILL.md")), skill.FilePath);
        Assert.Equal(string.Empty, stderr.ToString());
    }

    [Fact]
    public void McpJsonYieldsTheStdioFixtureServer()
    {
        var stderr = new StringWriter();
        var settings = LoadSettings(stderr);

        Assert.Equal(string.Empty, stderr.ToString());
        var server = Assert.Single(settings.Mcp!.Servers!);
        Assert.Equal("fixture", server.Key);
        Assert.Equal("python3", server.Value.Command);
        Assert.Equal(["tools/mcp/fixture_server.py"], server.Value.Args);
        Assert.Null(server.Value.Url);
        Assert.True(File.Exists(Path.Combine(Fixture, "tools", "mcp", "fixture_server.py")));
    }

    [Fact]
    public void ClaudeHooksYieldABashPreToolUseCommand()
    {
        var settings = LoadSettings(new StringWriter());

        var entry = Assert.Single(settings.Hooks!.PreToolUse!);
        Assert.Equal("Bash", entry.Matcher);
        var hook = Assert.Single(entry.Hooks!);
        Assert.Equal("command", hook.Type);
        Assert.Contains(".claude/hooks/block-git-commit.sh", hook.Command);
    }

    [Theory]
    [InlineData("git commit -m x", 2)]
    [InlineData("git push", 2)]
    [InlineData("git status", 0)]
    public async Task HookCommandBlocksCommitsAndPushesAndAllowsOtherCommands(string command, int expectedExit)
    {
        var settings = LoadSettings(new StringWriter());
        string hookCommand = settings.Hooks!.PreToolUse!.Single().Hooks!.Single().Command!;
        var context = new HookContext(
            SessionId: "fixture-session",
            TranscriptPath: Path.Combine(_root, "session.jsonl"),
            Cwd: Fixture,
            ToolName: "Bash",
            ToolInput: new Dictionary<string, object?> { ["command"] = command });

        // A host CLAUDE_PROJECT_DIR (e.g. tests started from a Claude Code hook) would point the command elsewhere.
        var output = await new DefaultHookProcessExecutor().ExecuteAsync(
            "unset CLAUDE_PROJECT_DIR; " + hookCommand, Fixture, HookRunner.FormatStdin("PreToolUse", context), timeoutSeconds: 30);

        Assert.False(output.TimedOut);
        Assert.Null(output.Exception);
        Assert.Equal(expectedExit, output.ExitCode);
        Assert.Equal(expectedExit == 2 ? HookReason : string.Empty, output.Stderr.Trim());
    }
}
