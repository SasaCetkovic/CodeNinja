using CodeNinja.Agents;
using CodeNinja.Config;
using CodeNinja.Session;
using CodeNinja.Skills;
using CodeNinja.Tests.Cli;
using CodeNinja.Tests.Providers.ChatGpt;

namespace CodeNinja.Tests;

[Collection("SequentialCli")]
public sealed class HermeticUserConfigTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-profile-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RejectsTempUnderAnEnclosingCheckoutBeforeGrantingTrust(bool worktree)
    {
        var temp = Directory.CreateDirectory(Path.Combine(_root, "temp", "plain")).FullName;
        HermeticUserConfig.RequireStandaloneTemp(temp);
        var marker = Path.Combine(_root, ".git");
        if (worktree) File.WriteAllText(marker, "gitdir: ../outside");
        else Directory.CreateDirectory(marker);
        var error = Assert.Throws<InvalidOperationException>(() => HermeticUserConfig.RequireStandaloneTemp(temp));
        Assert.Contains("outside any Git checkout", error.Message);
        Assert.False(ProjectTrust.IsGranted(_root));
    }

    [Fact]
    public void TestHost_DefaultsArePrivateEvenOutsideAHarnessRun()
    {
        var root = HermeticUserConfig.HostRoot;
        AssertProfile(root, Path.Combine(root, "state"));
        Assert.Null(Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT"));
        foreach (var provider in DefaultProviders.Load().Values)
        {
            if (provider.ApiKey is not { } key) continue;
            Assert.StartsWith("${", key);
            Assert.EndsWith("}", key);
            Assert.True(Environment.GetEnvironmentVariable(key[2..^1]) is null, $"Inherited {key}");
        }
        Assert.True(Environment.GetEnvironmentVariable("TYPESAFE_API_KEY") is null);
    }

    [Fact]
    public void UnsetCodexAndInvalidXdgPaths_FallBackToInjectedHomeNotAmbientHome()
    {
        using var user = new HermeticUserConfig(_root);
        var decoy = Directory.CreateDirectory(Path.Combine(_root, "decoy")).FullName;
        Environment.SetEnvironmentVariable("HOME", decoy);
        if (OperatingSystem.IsWindows()) Environment.SetEnvironmentVariable("USERPROFILE", decoy);
        Environment.SetEnvironmentVariable("CODEX_HOME", null);
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", "relative");
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", "relative");

        Assert.Equal(user.CodexHome, AuthPaths.CodexHome());
        Assert.Equal(Path.Combine(user.Home, ".config", "codeninja", "settings.json"), SettingsLoader.ResolveUserConfigPath());
        var state = Path.Combine(user.Home, ".local", "state", "codeninja");
        Assert.Equal(Path.Combine(state, "auth.json"), AuthPaths.CodeNinjaAuthFile());
        Assert.Equal(Path.Combine(state, "sessions"), SessionPaths.GetSessionsRoot());
        Assert.Equal(Path.Combine(state, "worktrees"), SessionPaths.GetWorktreesRoot());
        Assert.True(AdditionalDirectoryPaths.TryResolveExisting("~", _root, null, out var home, out var error), error);
        Assert.Equal(ProjectTrust.Canonical(user.Home), home);
    }

    [Fact]
    public void DiscoveryAndTrust_UseOnlyTheInnermostProfile()
    {
        var project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
        using var outer = new HermeticUserConfig(Path.Combine(_root, "outer"));
        var claude = Path.Combine(outer.Home, ".claude");
        Write(Path.Combine(claude, "settings.json"), """{"hooks":{"PreToolUse":[{"hooks":[{"command":"fixture-only"}]}]}}""");
        Write(Path.Combine(claude, "CLAUDE.md"), "outer instructions");
        Write(Path.Combine(claude, "skills", "outer", "SKILL.md"), "---\nname: outer\ndescription: fixture\n---\nBody");
        Write(Path.Combine(claude, "agents", "outer.md"), "---\nname: outer\ndescription: fixture\n---\nBody");
        Write(Path.Combine(outer.Home, ".agents", "agents", "native.md"), "---\nname: native\ndescription: fixture\n---\nBody");
        ProjectTrust.Set(project, true);
        var profile = new Profile(PromptVariant: "glm");

        using (new HermeticUserConfig(Path.Combine(_root, "inner")))
        {
            Assert.Empty(SinkLoggers.UnloggedSettings.Load(project).Hooks?.PreToolUse ?? []);
            Assert.Empty(PromptAssembler.BuildPrefixParts(project, profile).Instructions);
            Assert.Empty(SkillCatalog.Discover(project).Entries);
            var catalog = AgentTypeCatalog.Discover(project);
            Assert.Null(catalog.Find("outer"));
            Assert.Null(catalog.Find("native"));
            Assert.False(ProjectTrust.IsGranted(project));
        }

        var hooks = Assert.Single(SinkLoggers.UnloggedSettings.Load(project).Hooks!.PreToolUse!);
        Assert.Equal("fixture-only", Assert.Single(hooks.Hooks!).Command);
        Assert.Equal("outer instructions", PromptAssembler.BuildPrefixParts(project, profile).Instructions);
        Assert.Equal("outer", Assert.Single(SkillCatalog.Discover(project).Entries).Name);
        Assert.NotNull(AgentTypeCatalog.Discover(project).Find("outer"));
        Assert.NotNull(AgentTypeCatalog.Discover(project).Find("native"));
        Assert.True(ProjectTrust.IsGranted(project));
    }

    [Fact]
    public async Task Harness_ShadowsSyntheticSignInsAndRestoresProfileEvenOnFailure()
    {
        using var outer = new HermeticUserConfig(_root);
        var seed = new SeededSecrets();
        seed.WriteCodex(outer.CodexHome, DateTimeOffset.UtcNow.AddHours(2));
        var inner = Path.Combine(_root, "other user");
        var state = Path.Combine(_root, "other state");
        var empty = await ProgramHarness.RunAsync(["login", "status"], userRoot: inner, stateHome: state,
            configureServices: _ => AssertProfile(inner, state));
        Assert.Equal(0, empty.ExitCode);
        Assert.Contains("not signed in", empty.Stdout);
        var seeded = await ProgramHarness.RunAsync(["login", "status"], userRoot: _root);
        Assert.Equal(0, seeded.ExitCode);
        Assert.Contains("signed in (Codex CLI", seeded.Stdout);
        Assert.Contains(outer.CodexHome, seeded.Stdout);

        await Assert.ThrowsAsync<InvalidOperationException>(() => ProgramHarness.RunAsync(["--help"],
            configureServices: _ => throw new InvalidOperationException("synthetic startup failure")));
        AssertProfile(_root, outer.StateHome);
        Assert.Null(Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT"));
    }

    private static void AssertProfile(string root, string state)
    {
        var home = Path.Combine(root, "home");
        Assert.Equal(home, UserProfile.GetHome());
        Assert.Equal(home, Environment.GetEnvironmentVariable("HOME"));
        if (OperatingSystem.IsWindows()) Assert.Equal(home, Environment.GetEnvironmentVariable("USERPROFILE"));
        Assert.Equal(Path.Combine(home, ".codex"), Environment.GetEnvironmentVariable("CODEX_HOME"));
        Assert.Equal(Path.Combine(home, ".codex"), AuthPaths.CodexHome());
        Assert.Equal(Path.Combine(root, "config", "codeninja", "settings.json"), SettingsLoader.ResolveUserConfigPath());
        Assert.Equal(Path.Combine(root, "config", "codeninja", "prompts"), PromptPaths.UserDirectory());
        Assert.Equal(Path.Combine(state, "codeninja", "auth.json"), AuthPaths.CodeNinjaAuthFile());
        Assert.Equal(Path.Combine(state, "codeninja", "sessions"), SessionPaths.GetSessionsRoot());
    }

    private static void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
