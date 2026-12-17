using CodeNinja.Agents;
using CodeNinja.Config;

namespace CodeNinja.Tests.Agents;

/// <summary>
/// Agent type discovery: root precedence, frontmatter fields, invalid files, the built-in types and
/// <c>agents.runners</c> forcing.
/// </summary>
public sealed class AgentTypeCatalogTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-agent-types-").FullName;
    private string Project => Path.Combine(_root, "project");
    private string Home => Path.Combine(_root, "home");
    private string Native => Path.Combine(Project, ".agents", "agents");
    private string Claude => Path.Combine(Project, ".claude", "agents");
    private string UserNative => Path.Combine(Home, ".agents", "agents");
    private string UserClaude => Path.Combine(Home, ".claude", "agents");
    public void Dispose() => Directory.Delete(_root, true);
    private static string Write(string root, string file, string source)
    {
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, file + ".md");
        File.WriteAllText(path, source);
        return path;
    }
    private static string Agent(string name, string fields = "", string body = "PRIVATE BODY") =>
        $"---\nname: {name}\ndescription: description of {name}\n{fields}---\n{body}";
    private AgentTypeCatalog Discover(List<string>? warnings = null, Settings? settings = null) =>
        AgentTypeCatalog.Discover(Project, settings, Home, warnings is null ? null : warnings.Add);

    [Fact]
    public void FourRootsChooseProjectThenNativeAndSortNamesWithoutPublishingBodies()
    {
        Write(Native, "arbitrary-filename", Agent("a", body: "native"));
        foreach (string root in new[] { Claude, UserNative, UserClaude }) Write(root, "a", Agent("a", body: "loser"));
        Write(Claude, "b", Agent("b", body: "project Claude"));
        Write(UserNative, "b", Agent("b", body: "user native b"));
        Write(UserNative, "c", Agent("c", body: "user native"));
        Write(UserClaude, "c", Agent("c", body: "loser"));
        Write(UserClaude, "z", Agent("z"));
        string nested = Write(Path.Combine(Native, "team", "specialists"), "special", Agent("special", body: "nested"));
        if (!OperatingSystem.IsWindows())
        {
            string outside = Path.Combine(_root, "outside");
            Write(outside, "hidden", Agent("hidden"));
            Directory.CreateSymbolicLink(Path.Combine(Native, "linked"), outside);
        }
        var warnings = new List<string>();

        var catalog = Discover(warnings);

        Assert.Equal(["a", "b", "c", "explorer", "reviewer", "special", "z"], catalog.Entries.Select(e => e.Name));
        Assert.Equal("native", catalog.Find("a")!.Body);
        Assert.Equal("project Claude", catalog.Find("b")!.Body);
        Assert.Equal("user native", catalog.Find("c")!.Body);
        Assert.Equal(Path.GetFullPath(nested), catalog.Find("special")!.FilePath);
        Assert.DoesNotContain("PRIVATE BODY", catalog.Text);
        Assert.DoesNotContain(_root, catalog.Text);
        Assert.Empty(warnings);
        // claude.agents: false leaves out both .claude roots.
        var withoutClaude = Discover(warnings, new Settings(Claude: new(Agents: false)));
        Assert.Equal(["a", "b", "c", "explorer", "reviewer", "special"], withoutClaude.Entries.Select(e => e.Name));
        Assert.Equal("user native b", withoutClaude.Find("b")!.Body);
        Assert.Empty(warnings);
    }

    [Fact]
    public void AllFieldsRetainBodyCanonicalizeModelAndNativeModeWins()
    {
        string body = "## Instructions\r\nExact body\r\n";
        Write(Native, "file", Agent("special", "tools: Read, Grep, Skill\nmodel: FAST\nmode: ask\npermissionMode: plan\nwriteScope: [src/**]\ncontext: fork\nskills: [one, two]\neffort: high\n", body));
        Write(Native, "empty", Agent("empty", "permissionMode: default\ntools: []\nwriteScope: []\nskills: []\n"));
        Write(Native, "absent", Agent("absent", "permissionMode: plan\n"));
        string unknown = Write(Native, "unknown", Agent("unknown", "model: sonnet\n"));
        var settings = new Settings(Profiles: [ new("fast") ]);
        var warnings = new List<string>();

        var catalog = Discover(warnings, settings);

        var entry = catalog.Find("special")!;
        Assert.Equal("fast", entry.Model);
        Assert.Equal("ask", entry.Mode);
        Assert.Equal("plan", entry.PermissionMode);
        Assert.Equal("fork", entry.Context);
        Assert.Equal("high", entry.Effort);
        Assert.Equal(["Read", "Grep", "Skill"], entry.Tools);
        Assert.Equal(["src/**"], entry.WriteScope);
        Assert.Equal(["one", "two"], entry.Skills);
        Assert.Equal(body, entry.Body);
        Assert.Throws<NotSupportedException>(() => ((IList<string>)entry.Tools!)[0] = "Write");
        // Empty lists stay empty, absent ones null; a permissionMode other than plan maps to edit.
        var empty = catalog.Find("empty")!;
        Assert.Equal("edit", empty.Mode);
        Assert.Empty(empty.Tools!); Assert.Empty(empty.Skills!); Assert.Empty(empty.WriteScope!);
        var absent = catalog.Find("absent")!;
        Assert.Equal("plan", absent.Mode);
        Assert.Null(absent.Tools); Assert.Null(absent.Skills); Assert.Null(absent.WriteScope);
        // A model that names no profile is absent, and the file is named in one warning.
        Assert.Null(catalog.Find("unknown")!.Model);
        Assert.Contains(unknown, Assert.Single(warnings));
    }

    public static IEnumerable<object[]> InvalidFiles() => new[]
    {
        "", "---\nname: invalid", Agent("invalid", "mode: strange\n"), Agent("invalid", "tools: [Read, null]\n")
    }.Select(source => new object[] { source });

    [Theory]
    [MemberData(nameof(InvalidFiles))]
    public void InvalidFilesWarnWithoutBreakingStartupAndAllowLowerPriorityFallback(string source)
    {
        string path = Write(Native, "bad", source);
        Write(Claude, "good", Agent("valid"));
        var warnings = new List<string>();
        Assert.NotNull(Discover(warnings).Find("valid"));
        Assert.Contains(path, Assert.Single(warnings));
    }

    /// <summary>
    /// Explorer and reviewer are the only built-in types: an agent CLI is reached through its harness profile or a type
    /// with a <c>runner</c>, so no <c>claude</c> or <c>agy</c> type is offered (the catalog does not look at PATH at all).
    /// </summary>
    [Fact]
    public void ExplorerAndReviewerAreTheOnlyBuiltInTypes_AndADiscoveredTypeReplacesThem()
    {
        var warnings = new List<string>();
        var builtIns = Discover(warnings).Entries;
        Assert.Equal(
            [("explorer", "ask", "fresh"), ("reviewer", "ask", "fresh")],
            builtIns.Select(e => (e.Name, e.Mode, e.Context)));
        Assert.Null(Discover().Find("claude"));
        Assert.Null(Discover().Find("agy"));

        // A user-defined type may take a runner's name; it is an ordinary type.
        Write(Native, "claude", Agent("claude", "runner: agy\n"));
        var discovered = Discover().Find("claude")!;
        Assert.Equal("agy", discovered.Runner);
        Assert.Equal("description of claude", discovered.Description);

        // A discovered explorer or reviewer replaces the built-in one; an invalid one falls back to it.
        Write(Native, "explorer", Agent("explorer", "mode: edit\n", "custom explorer"));
        Assert.Equal("custom explorer", Discover().Find("explorer")!.Body);
        Write(Native, "explorer", "invalid");
        Assert.Equal("ask", Discover().Find("explorer")!.Mode);

        Write(Native, "reviewer", Agent("reviewer", "mode: edit\n", "custom reviewer"));
        Assert.Equal("custom reviewer", Discover().Find("reviewer")!.Body);
        Write(Native, "reviewer", "invalid");
        Assert.Equal("ask", Discover().Find("reviewer")!.Mode);
        Assert.Empty(warnings);
    }

    /// <summary>
    /// <paramref name="runners"/> is the <c>agents.runners</c> map as <c>name=runner</c> pairs; <paramref name="expected"/>
    /// lists the offered types as <c>name=runner</c>, or the bare name for a CodeNinja child.
    /// </summary>
    [Theory]
    [InlineData("", "explore explorer fast=claude forked reviewer", null, 0)]
    [InlineData("*=claude", "explore=claude explorer=claude fast=claude forked=claude reviewer=claude", "claude", 2)]
    [InlineData("reviewer=agy *=claude", "explore=claude explorer=claude fast=claude forked=claude reviewer=agy", "claude", 2)]
    [InlineData("*=codeninja", "explore explorer fast forked reviewer", null, 1)]
    [InlineData("fast=agy", "explore explorer fast=agy forked reviewer", null, 1)]
    // claude names no type now that no runner type is built in, so it is reported like any unknown name.
    [InlineData("*=agy explore=codeninja fast=claude claude=claude", "explore explorer=agy fast=claude forked=agy reviewer=agy", "agy", 2)]
    [InlineData("nope=agy Reviewer=claude agy=claude", "explore explorer fast=claude forked reviewer", null, 3)]
    [InlineData("claude=agy", "explore explorer fast=claude forked reviewer", null, 1)]
    public void AgentsRunners_ForceTypesOntoARuntime_DroppingTheFieldsItIgnores(string runners, string expected,
        string? defaultRunner, int warningCount)
    {
        Write(Native, "explore", Agent("explore", "model: child\neffort: high\n"));
        Write(Native, "fast", Agent("fast", "runner: claude\nmodel: haiku\n"));
        Write(Native, "forked", Agent("forked", "context: fork\n"));
        var map = runners.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(pair => pair.Split('='))
            .ToDictionary(pair => pair[0], pair => pair[1]);
        var settings = new Settings(Profiles: [ new("child") ], Agents: new AgentsSettings(map));
        var warnings = new List<string>();

        var catalog = Discover(warnings, settings);

        Assert.Equal(expected, string.Join(' ', catalog.Entries.Select(e => e.Runner is null ? e.Name : e.Name + "=" + e.Runner)));
        Assert.Equal(defaultRunner, catalog.DefaultRunner);
        Assert.Equal(warningCount, warnings.Count);
        // A type whose runtime changes loses its model and effort.
        var explore = catalog.Find("explore")!;
        Assert.Equal(explore.Runner is null ? "child" : null, explore.Model);
        Assert.Equal(explore.Runner is null ? "high" : null, explore.Effort);
        Assert.Equal(catalog.Find("fast")!.Runner == "claude" ? "haiku" : null, catalog.Find("fast")!.Model);
    }

    /// <summary>
    /// A <c>claude</c> runner type keeps its <c>tools</c>, which the CLI applies as <c>--tools</c>, so only its
    /// <c>skills</c> are warned about; every other runner still ignores both, with the same warning as before.
    /// </summary>
    [Fact]
    public void RunnerTypes_WarnAboutTheListsTheirCliIgnores_AndClaudeKeepsItsTools()
    {
        Write(Native, "tools-only", Agent("tools-only", "runner: claude\ntools: [Read, Grep]\n"));
        string skills = Write(Native, "with-skills", Agent("with-skills", "runner: claude\ntools: [Read]\nskills: [docs]\n"));
        string codex = Write(Native, "cx", Agent("cx", "runner: codex\ntools: [Read]\n"));
        var warnings = new List<string>();

        var catalog = Discover(warnings);

        Assert.Equal(["Read", "Grep"], catalog.Find("tools-only")!.Tools!);
        Assert.Equal(
        [
            $"warning: agent type 'cx' at {codex}: tools and skills are ignored for the codex runner",
            $"warning: agent type 'with-skills' at {skills}: skills are ignored for the claude runner"
        ], warnings.Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// A type that <c>agents.runners</c> moves onto <c>claude</c> keeps its <c>tools</c>, so the ignored-fields warning does
    /// not list them; moved onto any other CLI, they are listed as before.
    /// </summary>
    [Theory]
    [InlineData("claude", "model is ignored")]
    [InlineData("codex", "model and tools are ignored")]
    public void AgentsRunners_MovingATypeWithToolsOntoClaude_DoesNotListItsToolsAsIgnored(string runner, string ignored)
    {
        string path = Write(Native, "explore", Agent("explore", "model: child\ntools: [Read]\n"));
        var settings = new Settings(Profiles: [new("child")], Agents: new AgentsSettings(new Dictionary<string, string> { ["explore"] = runner }));
        var warnings = new List<string>();

        var catalog = Discover(warnings, settings);

        Assert.Equal($"warning: agent type 'explore' at {path}: agents.runners runs it in {runner}, so its {ignored}", Assert.Single(warnings));
        Assert.Equal(["Read"], catalog.Find("explore")!.Tools!);
    }

    /// <summary>
    /// codex and opencode are runners too: in frontmatter and as <c>agents.runners</c> values. No runner gets a built-in type,
    /// and any other runner name leaves the file out with a warning naming the four.
    /// </summary>
    [Fact]
    public void CodexAndOpencode_AreRunnersInFrontmatterAndAgentsRunners_WithoutBuiltInTypes()
    {
        Write(Native, "cx", Agent("cx", "runner: codex\nmodel: gpt-x\neffort: high\n"));
        Write(Native, "oc", Agent("oc", "runner: opencode\n"));
        Write(Native, "plain", Agent("plain"));
        string bad = Write(Native, "bad", Agent("bad", "runner: gemini\n"));
        var warnings = new List<string>();

        var catalog = Discover(warnings);

        Assert.Equal("cx=codex explorer oc=opencode plain reviewer",
            string.Join(' ', catalog.Entries.Select(e => e.Runner is null ? e.Name : e.Name + "=" + e.Runner)));
        Assert.Equal(("gpt-x", "high"), (catalog.Find("cx")!.Model, catalog.Find("cx")!.Effort));
        Assert.Contains(bad, Assert.Single(warnings));
        Assert.Contains("runner must be claude, agy, codex or opencode", warnings[0]);

        var forced = Discover(settings: new Settings(Agents: new AgentsSettings(new Dictionary<string, string>
            { ["plain"] = "codex", ["*"] = "opencode" })));
        Assert.Equal("codex", forced.Find("plain")!.Runner);
        Assert.Equal("opencode", forced.DefaultRunner);
    }
}
