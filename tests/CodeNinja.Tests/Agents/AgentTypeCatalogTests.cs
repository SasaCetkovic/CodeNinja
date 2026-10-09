using CodeNinja.Agents;
using CodeNinja.Config;

namespace CodeNinja.Tests.Agents;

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
    private AgentTypeCatalog Discover(List<string>? warnings = null, Settings? settings = null,
        Func<string, string?>? resolveExecutable = null) =>
        AgentTypeCatalog.Discover(Project, settings, Home, warnings is null ? null : warnings.Add, resolveExecutable ?? (_ => null));

    [Fact]
    public void RunnerTypesAreBuiltInOnlyForBinariesOnPath_AndADiscoveredTypeReplacesOne()
    {
        Assert.Equal(["claude", "reviewer"],
            Discover(resolveExecutable: name => name == "claude" ? "/bin/claude" : null).Entries.Select(e => e.Name));
        var builtIn = Discover(resolveExecutable: name => "/bin/" + name).Find("agy")!;
        Assert.Equal("agy", builtIn.Runner);
        Assert.Contains("agy -p", builtIn.Description);

        Write(Native, "claude", Agent("claude", "runner: agy\n"));
        var replaced = Discover(resolveExecutable: name => "/bin/" + name).Find("claude")!;
        Assert.Equal("agy", replaced.Runner);
        Assert.Equal("description of claude", replaced.Description);
    }

    [Fact]
    public void RunnerFrontmatter_KeepsModelVerbatim_IgnoresListsWithAWarning_AndRejectsUnknownRunners()
    {
        Write(Native, "fast", Agent("fast", "runner: claude\nmodel: haiku\neffort: low\ntools: [Read]\nskills: [x]\n"));
        string bad = Write(Native, "bad", Agent("bad", "runner: codex\n"));
        var warnings = new List<string>();

        var catalog = Discover(warnings);
        var fast = catalog.Find("fast")!;

        Assert.Equal(("claude", "haiku", "low"), (fast.Runner, fast.Model, fast.Effort));
        Assert.Null(catalog.Find("bad"));
        Assert.Contains(warnings, w => w.Contains("agent type 'fast'") && w.Contains("tools and skills are ignored for the claude runner"));
        Assert.Contains($"warning: cannot discover agent at {bad}: runner must be claude or agy", warnings);
        var unknown = new List<string>();
        catalog.WarnUnknownReferences([], [], unknown.Add);
        Assert.Empty(unknown);
    }

    [Fact]
    public void FourRootsChooseProjectThenNativeAndSortNamesWithoutPublishingBodies()
    {
        Write(Native, "arbitrary-filename", Agent("a", body: "native"));
        foreach (string root in new[] { Claude, UserNative, UserClaude }) Write(root, "a", Agent("a", body: "loser"));
        Write(Claude, "b", Agent("b", body: "project Claude"));
        Write(UserNative, "b", Agent("b", body: "loser"));
        Write(UserNative, "c", Agent("c", body: "user native"));
        Write(UserClaude, "c", Agent("c", body: "loser"));
        Write(UserClaude, "z", Agent("z"));
        var warnings = new List<string>();
        var catalog = Discover(warnings);
        Assert.Equal(["a", "b", "c", "reviewer", "z"], catalog.Entries.Select(e => e.Name));
        Assert.Equal("native", catalog.Find("a")!.Body);
        Assert.Equal("project Claude", catalog.Find("b")!.Body);
        Assert.Equal("user native", catalog.Find("c")!.Body);
        Assert.DoesNotContain("PRIVATE BODY", catalog.Text);
        Assert.DoesNotContain(_root, catalog.Text);
        Assert.Empty(warnings);
    }

    [Fact]
    public void NestedDirectoriesDiscoverAgentDefinitions()
    {
        string path = Write(Path.Combine(Native, "team", "specialists"), "special",
            Agent("special", body: "Nested agent instructions"));
        var warnings = new List<string>();

        var catalog = Discover(warnings);

        var definition = Assert.IsType<AgentTypeDefinition>(catalog.Find("special"));
        Assert.Equal("Nested agent instructions", definition.Body);
        Assert.Equal(Path.GetFullPath(path), definition.FilePath);
        Assert.Contains("\"special\": \"description of special\"", catalog.Text);
        Assert.Empty(warnings);
    }

    [Fact]
    public void ModelFacingCatalogKeepsNonAsciiNamesAndDescriptionsReadable()
    {
        Write(Native, "pruefer", "---\nname: prüfer\ndescription: \"Prüft <Code> & 'Tests'\"\n---\nbody");
        var warnings = new List<string>();
        var catalog = Discover(warnings);
        Assert.Contains("\n- \"prüfer\": \"Prüft <Code> & 'Tests'\"", catalog.Text);
        Assert.DoesNotContain("\\u", catalog.Text);
        Assert.Empty(warnings);
    }

    [Fact]
    public void AllFieldsRetainBodyCanonicalizeModelAndNativeModeWins()
    {
        string body = "## Instructions\r\nExact body\r\n";
        Write(Native, "file", Agent("special", "tools: Read, Grep, Skill\nmodel: FAST\nmode: ask\npermissionMode: plan\nwriteScope: [src/**]\ncontext: fork\nskills: [one, two]\neffort: high\n", body));
        var settings = new Settings(Profiles: new() { ["fast"] = new() });
        var entry = Discover(settings: settings).Find("special")!;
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
    }

    [Theory]
    [InlineData("plan", "plan")]
    [InlineData("default", "edit")]
    [InlineData("anything", "edit")]
    public void PermissionAliasMapsAndOptionalListsDistinguishEmptyFromAbsent(string permission, string mode)
    {
        Write(Native, "empty", Agent("empty", $"permissionMode: {permission}\ntools: []\nwriteScope: []\nskills: []\n"));
        Write(Native, "absent", Agent("absent"));
        var catalog = Discover();
        var empty = catalog.Find("empty")!;
        Assert.Equal(mode, empty.Mode);
        Assert.Empty(empty.Tools!); Assert.Empty(empty.Skills!); Assert.Empty(empty.WriteScope!);
        var absent = catalog.Find("absent")!;
        Assert.Null(absent.Tools); Assert.Null(absent.Skills); Assert.Null(absent.WriteScope);
    }

    [Theory]
    [InlineData("sonnet")]
    [InlineData("inherit")]
    [InlineData("unknown")]
    public void UnknownModelsAreAbsentAndDiagnosed(string model)
    {
        string path = Write(Native, "file", Agent("valid", $"model: {model}\n"));
        var warnings = new List<string>();
        Assert.Null(Discover(warnings).Find("valid")!.Model);
        Assert.Contains(path, Assert.Single(warnings));
        Assert.Contains(model, warnings[0]);
    }

    public static IEnumerable<object[]> InvalidFiles() => new[]
    {
        "", "body", "---\nname: invalid", "---\n[]\n---", "---\nname: invalid\n---",
        Agent("invalid", "mode: strange\n"), Agent("invalid", "context: strange\n"),
        Agent("invalid", "tools: {Read: yes}\n"), Agent("invalid", "skills: one,two\n"),
        Agent("invalid", "writeScope: src/**\n"), Agent("invalid", "tools: [Read, null]\n"),
        Agent("invalid", "tools: Read,,Write\n"), Agent("invalid", "model: []\n"),
        Agent("invalid", "effort: {}\n"), Agent("invalid", "mode: null\n"),
        Agent("invalid", "name: duplicate\n"), Agent("invalid", "skills: [unterminated\n")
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

    [Fact]
    public void ClaudeToggleMissingRootsAndReviewerFallback()
    {
        var warnings = new List<string>();
        var builtin = Assert.Single(Discover(warnings).Entries);
        Assert.Equal("reviewer", builtin.Name); Assert.Equal("ask", builtin.Mode); Assert.Equal("fresh", builtin.Context);
        Assert.Empty(warnings);
        Write(Claude, "bad", "invalid"); Write(UserClaude, "bad", "invalid");
        Assert.Single(Discover(warnings, new(Claude: new(Agents: false))).Entries);
        Assert.Empty(warnings);
        Write(Native, "reviewer", Agent("reviewer", "mode: edit\n", "custom reviewer"));
        Assert.Equal("custom reviewer", Discover().Find("reviewer")!.Body);
        Write(Native, "reviewer", "invalid");
        Assert.Equal("ask", Discover().Find("reviewer")!.Mode);
    }

    [Fact]
    public void SnapshotFreezesBodiesAndUnreadableFilesWarn()
    {
        string path = Write(Native, "special", Agent("special", body: "original"));
        var snapshot = Discover();
        File.WriteAllText(path, Agent("special", body: "changed"));
        Assert.Equal("original", snapshot.Find("special")!.Body);
        Assert.Equal("changed", Discover().Find("special")!.Body);
        using var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var warnings = new List<string>();
        Assert.Null(Discover(warnings).Find("special"));
        Assert.Contains(path, Assert.Single(warnings));
    }

    [Fact]
    public void DirectorySymlinksAreNotFollowedAndRootErrorsWarn()
    {
        Write(UserNative, "healthy", Agent("healthy"));
        Directory.CreateDirectory(Path.GetDirectoryName(Native)!);
        File.WriteAllText(Native, "not a directory");
        var warnings = new List<string>();
        Assert.NotNull(Discover(warnings).Find("healthy"));
        Assert.Contains(Native, Assert.Single(warnings));
        File.Delete(Native);
        if (OperatingSystem.IsWindows()) return;
        string outside = Path.Combine(_root, "outside");
        Write(outside, "hidden", Agent("hidden"));
        Directory.CreateSymbolicLink(Native, outside);
        Assert.Null(Discover().Find("hidden"));
    }

    private List<string> WarnUnknown(string fields, params string[] skills)
    {
        Write(Native, "typed", Agent("typed", fields));
        var catalog = Discover();
        var warnings = new List<string>();
        catalog.WarnUnknownReferences(["Read", "Skill", "Agent"], skills, warnings.Add);
        Assert.NotNull(catalog.Find("typed"));
        return warnings;
    }

    [Theory]
    [InlineData("tools: [Read, Skill]\nskills: [one]\n")]
    [InlineData("")]
    [InlineData("tools: []\nskills: []\n")]
    public void KnownOmittedAndEmptyReferencesDoNotWarn(string fields) =>
        Assert.Empty(WarnUnknown(fields, "one"));

    [Theory]
    [InlineData("tools: [Read, Bash(git:*)]\n", "Bash(git:*)")]
    [InlineData("tools: [read]\n", "read")]
    [InlineData("tools: [Nope, Nope]\n", "Nope")]
    public void UnknownOrCaseMismatchedToolsWarnOncePerNameAndKeepTheDefinition(string fields, string tool)
    {
        string warning = Assert.Single(WarnUnknown(fields, "one"));
        Assert.Equal($"warning: agent type 'typed' at {Path.GetFullPath(Path.Combine(Native, "typed.md"))}: " +
            $"unknown tool '{tool}' never matches the case-sensitive tools allow-list", warning);
    }

    [Fact]
    public void UnknownSkillsWarnInDeclarationOrderAfterTools()
    {
        var warnings = WarnUnknown("tools: [Nope]\nskills: [missing, one, One, missing]\n", "one");
        Assert.Equal(3, warnings.Count);
        Assert.Contains("unknown tool 'Nope'", warnings[0]);
        Assert.EndsWith("unknown skill 'missing' is omitted from its skill catalog", warnings[1]);
        Assert.EndsWith("unknown skill 'One' is omitted from its skill catalog", warnings[2]);
    }

    [Fact]
    public void ReferenceWarningsStayOnOneLineForMultilineNames()
    {
        Write(Native, "typed", Agent("\"multi\\nline\"", "tools: [\"bad\\nname\"]\nskills: [\"lost\\r\\nskill\"]\n"));
        var warnings = new List<string>();
        Discover().WarnUnknownReferences([], [], warnings.Add);
        Assert.Equal(2, warnings.Count);
        Assert.Contains("unknown tool 'bad name'", warnings[0]);
        Assert.Contains("unknown skill 'lost skill'", warnings[1]);
        Assert.All(warnings, w => Assert.Contains("agent type 'multi line'", w));
        Assert.All(warnings, w => Assert.DoesNotContain('\n', w));
        Assert.All(warnings, w => Assert.DoesNotContain('\r', w));
    }

    [Fact]
    public void ReferenceWarningsFollowEntryOrderAndTheDefaultCatalogNeverWarns()
    {
        Write(Native, "b", Agent("b", "tools: [Zeta]\n"));
        Write(Native, "a", Agent("a", "skills: [ghost]\n"));
        var warnings = new List<string>();
        Discover().WarnUnknownReferences([], [], warnings.Add);
        Assert.Equal(2, warnings.Count);
        Assert.Contains("agent type 'a'", warnings[0]);
        Assert.Contains("agent type 'b'", warnings[1]);
        AgentTypeCatalog.Default.WarnUnknownReferences([], [], warnings.Add);
        Assert.Equal(2, warnings.Count);
    }

    // agents.runners: a type's own entry, else "*", else its own runner, else a CodeNinja child.
    private static Settings Runners(params (string Name, string Runner)[] entries) =>
        new(Agents: new AgentsSettings(entries.ToDictionary(e => e.Name, e => e.Runner)));

    private static string? BothRunners(string name) => "/bin/" + name;

    [Fact]
    public void WithoutAgentsRunners_TheCatalogTextIsUnchanged()
    {
        const string expected = "Available agent types\n" +
            "- \"agy\": \"Delegate the task to Antigravity (agy -p) with its own tools and models; read-only unless the session is in edit mode.\" (runner agy: model and effort are agy's own values, not profile names)\n" +
            "- \"claude\": \"Delegate the task to Claude Code (claude -p) with its own tools and models; read-only unless the session is in edit mode.\" (runner claude: model and effort are claude's own values, not profile names)\n" +
            "- \"reviewer\": \"Independently review a change for correctness, risks and missing verification.\"";
        foreach (var settings in new Settings?[] { null, new(), new(Agents: new()), new(Agents: new(new())) })
        {
            var catalog = Discover(settings: settings, resolveExecutable: BothRunners);
            Assert.Equal(expected, catalog.Text);
            Assert.Null(catalog.DefaultRunner);
        }

        Assert.Equal("Available agent types\n- \"reviewer\": \"Independently review a change for correctness, risks and missing verification.\"",
            AgentTypeCatalog.Default.Text);
        Assert.Null(AgentTypeCatalog.Default.DefaultRunner);
    }

    [Fact]
    public void AllIntoClaude_KeepsBuiltInClaude_HidesBuiltInAgy_MovesTheReviewer_AndNotesUnnamedCalls()
    {
        Write(Native, "explore", Agent("explore"));
        var warnings = new List<string>();

        var catalog = Discover(warnings, Runners(("*", "claude")), BothRunners);

        Assert.Equal(["claude", "explore", "reviewer"], catalog.Entries.Select(e => e.Name));
        Assert.Equal(("claude", "claude", "claude"),
            (catalog.Find("claude")!.Runner, catalog.Find("explore")!.Runner, catalog.Find("reviewer")!.Runner));
        Assert.Equal("ask", catalog.Find("reviewer")!.Mode);
        Assert.Equal("claude", catalog.DefaultRunner);
        Assert.Contains("\n- \"reviewer\": \"Independently review a change for correctness, risks and missing verification.\" " +
            "(runner claude: model and effort are claude's own values, not profile names)", catalog.Text);
        Assert.EndsWith("\nCalls without subagent_type run in claude: model and effort are claude's own values, not profile names",
            catalog.Text);
        Assert.DoesNotContain("agy", catalog.Text);
        Assert.Empty(warnings);
    }

    [Fact]
    public void ReviewIntoAgy_RestIntoClaude()
    {
        var catalog = Discover(settings: Runners(("reviewer", "agy"), ("*", "claude")), resolveExecutable: BothRunners);

        Assert.Equal(["claude", "reviewer"], catalog.Entries.Select(e => e.Name));
        Assert.Equal("agy", catalog.Find("reviewer")!.Runner);
        Assert.Equal("claude", catalog.DefaultRunner);
    }

    [Fact]
    public void UserAllIntoClaude_AndProjectReviewerIntoAgy_MergeIntoOneTypeList()
    {
        string xdg = Path.Combine(_root, "xdg");
        Directory.CreateDirectory(Path.Combine(xdg, "codeninja"));
        Directory.CreateDirectory(Path.Combine(Project, ".codeninja"));
        File.WriteAllText(Path.Combine(xdg, "codeninja", "settings.json"), """{ "agents": { "runners": { "*": "claude" } } }""");
        File.WriteAllText(Path.Combine(Project, ".codeninja", "settings.json"), """{ "agents": { "runners": { "reviewer": "agy" } } }""");

        var catalog = Discover(settings: SettingsLoader.Load(Project, null, xdg, Home), resolveExecutable: BothRunners);

        Assert.Contains("\n- \"reviewer\": \"Independently review a change for correctness, risks and missing verification.\" " +
            "(runner agy: model and effort are agy's own values, not profile names)", catalog.Text);
        Assert.Contains("\nCalls without subagent_type run in claude:", catalog.Text);
    }

    [Fact]
    public void ANativeTypeForcedIntoACli_DropsItsModelAndEffort_WithAWarning()
    {
        string path = Write(Native, "fast", Agent("fast", "model: child\neffort: high\nmode: ask\n"));
        var warnings = new List<string>();
        var settings = Runners(("fast", "claude")) with { Profiles = new() { ["child"] = new() } };

        var fast = Discover(warnings, settings).Find("fast")!;

        Assert.Equal(("claude", "ask"), (fast.Runner, fast.Mode));
        Assert.Null(fast.Model);
        Assert.Null(fast.Effort);
        Assert.Equal($"warning: agent type 'fast' at {Path.GetFullPath(path)}: agents.runners runs it in claude, so its model and effort are ignored",
            Assert.Single(warnings));
    }

    [Theory]
    [InlineData("effort: low\n", "its effort is ignored")]
    [InlineData("model: sonnet\ntools: [Read]\nskills: [x]\n", "its model, tools and skills are ignored")]
    [InlineData("tools: [Read]\n", "its tools are ignored")]
    public void ANativeTypeForcedIntoACli_NamesEveryIgnoredField(string fields, string ignored)
    {
        Write(Native, "typed", Agent("typed", fields));
        var warnings = new List<string>();

        var typed = Discover(warnings, Runners(("*", "agy"))).Find("typed")!;

        Assert.Equal("agy", typed.Runner);
        Assert.EndsWith($": agents.runners runs it in agy, so {ignored}", Assert.Single(warnings));
        var unknown = new List<string>();
        Discover(settings: Runners(("*", "agy"))).WarnUnknownReferences([], [], unknown.Add);
        Assert.Empty(unknown);
    }

    [Fact]
    public void ARunnerTypeForcedNative_RunsAsAChildOnTheParentProfile_AndTheBuiltInRunnersAreNotOffered()
    {
        string path = Write(Native, "look", Agent("look", "runner: agy\nmodel: gemini-3.8-flash-low\ntools: [Nope]\n"));
        Write(Native, "plain", Agent("plain", "runner: claude\n"));
        var warnings = new List<string>();

        var catalog = Discover(warnings, Runners(("*", "codeninja")), BothRunners);

        Assert.Equal(["look", "plain", "reviewer"], catalog.Entries.Select(e => e.Name));
        Assert.All(catalog.Entries, e => Assert.Null(e.Runner));
        Assert.Null(catalog.Find("look")!.Model);
        Assert.Equal(["Nope"], catalog.Find("look")!.Tools);
        Assert.Null(catalog.DefaultRunner);
        Assert.DoesNotContain("runner", catalog.Text);
        Assert.DoesNotContain("Calls without", catalog.Text);
        Assert.Equal($"warning: agent type 'look' at {Path.GetFullPath(path)}: agents.runners runs it in codeninja, so its model is ignored",
            Assert.Single(warnings));

        // Its tools now apply, so they are checked like any CodeNinja child's.
        catalog.WarnUnknownReferences(["Read"], [], warnings.Add);
        Assert.Contains("unknown tool 'Nope'", warnings[^1]);
    }

    [Fact]
    public void ARunnerTypeForcedIntoTheOtherCli_DropsItsModelAndNamesItsLists()
    {
        Write(Native, "fast", Agent("fast", "runner: claude\nmodel: haiku\ntools: [Read]\n"));
        var warnings = new List<string>();

        var fast = Discover(warnings, Runners(("fast", "agy"))).Find("fast")!;

        Assert.Equal("agy", fast.Runner);
        Assert.Null(fast.Model);
        Assert.EndsWith(": agents.runners runs it in agy, so its model and tools are ignored", Assert.Single(warnings));
    }

    [Fact]
    public void ATypesOwnEntryBeatsTheStar_AndAnEntryForItsOwnRuntimeChangesNothing()
    {
        Write(Native, "explore", Agent("explore", "model: child\n"));
        Write(Native, "fast", Agent("fast", "runner: claude\nmodel: haiku\n"));
        var warnings = new List<string>();
        var settings = Runners(("*", "agy"), ("explore", "codeninja"), ("fast", "claude"), ("claude", "claude"))
            with { Profiles = new() { ["child"] = new() } };

        var catalog = Discover(warnings, settings, BothRunners);

        Assert.Equal(["agy", "claude", "explore", "fast", "reviewer"], catalog.Entries.Select(e => e.Name));
        Assert.Null(catalog.Find("explore")!.Runner);
        Assert.Equal("child", catalog.Find("explore")!.Model);
        Assert.Equal(("claude", "haiku"), (catalog.Find("fast")!.Runner, catalog.Find("fast")!.Model));
        Assert.Equal("claude", catalog.Find("claude")!.Runner);
        Assert.Equal("agy", catalog.Find("reviewer")!.Runner);
        Assert.Equal("agy", catalog.DefaultRunner);
        Assert.Empty(warnings);
    }

    [Fact]
    public void UnknownNames_WarnAndLeaveTheCatalogUnchanged()
    {
        var warnings = new List<string>();

        var catalog = Discover(warnings, Runners(("nope", "agy"), ("Reviewer", "claude"), ("agy", "claude")),
            name => name == "claude" ? "/bin/claude" : null);

        Assert.Equal(Discover(resolveExecutable: name => name == "claude" ? "/bin/claude" : null).Text, catalog.Text);
        Assert.Null(catalog.DefaultRunner);
        Assert.Equal(["warning: agents.runners names agent type 'Reviewer', which was not found",
            "warning: agents.runners names agent type 'agy', which was not found",
            "warning: agents.runners names agent type 'nope', which was not found"], warnings);
    }

    [Fact]
    public void AForcedBuiltInRunnerType_IsFoundButNotOffered()
    {
        var warnings = new List<string>();

        var catalog = Discover(warnings, Runners(("claude", "agy")), BothRunners);

        Assert.Equal(["agy", "reviewer"], catalog.Entries.Select(e => e.Name));
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("context: fork\n", "which refuses its fork context")]
    [InlineData("writeScope: []\n", "which refuses its writeScope in edit mode")]
    [InlineData("context: fork\nwriteScope: [src/**]\n", "which refuses its fork context and its writeScope in edit mode")]
    public void ATypeForcedIntoACli_WarnsAboutTheForkContextOrWriteScopeTheCliRefuses(string fields, string refusal)
    {
        string path = Write(Native, "typed", Agent("typed", fields));
        var warnings = new List<string>();

        Assert.Equal("claude", Discover(warnings, Runners(("*", "claude"))).Find("typed")!.Runner);

        Assert.Equal($"warning: agent type 'typed' at {Path.GetFullPath(path)}: agents.runners runs it in claude, {refusal}",
            Assert.Single(warnings));
        warnings.Clear();
        Discover(warnings, Runners(("*", "codeninja")));
        Assert.Empty(warnings);
    }

    [Fact]
    public void DiscoveredClaudeAndReviewerTypes_AreForcedLikeAnyDiscoveredType_AndNeverDropped()
    {
        Write(Native, "claude", Agent("claude"));
        Write(Native, "reviewer", Agent("reviewer"));

        var native = Discover(settings: Runners(("*", "codeninja")), resolveExecutable: BothRunners);

        Assert.Equal(["claude", "reviewer"], native.Entries.Select(e => e.Name));
        Assert.All(native.Entries, e => Assert.Null(e.Runner));
        Assert.All(native.Entries, e => Assert.Equal($"description of {e.Name}", e.Description));

        var agy = Discover(settings: Runners(("*", "agy")), resolveExecutable: BothRunners);

        Assert.Equal(["agy", "claude", "reviewer"], agy.Entries.Select(e => e.Name));
        Assert.All(agy.Entries, e => Assert.Equal("agy", e.Runner));
        Assert.Equal("description of claude", agy.Find("claude")!.Description);
        Assert.Equal("description of reviewer", agy.Find("reviewer")!.Description);
    }
}
