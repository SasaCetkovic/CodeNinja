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
}
