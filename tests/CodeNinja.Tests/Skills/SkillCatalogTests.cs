using CodeNinja.Config;
using CodeNinja.Skills;

namespace CodeNinja.Tests.Skills;

/// <summary>
/// Skill discovery over the four roots: precedence and ordinal order, a valid fallback for an invalid entry, disabled
/// Claude roots left alone, invalid metadata skipped with a warning naming the file, and deterministic recursion that
/// does not follow directory links.
/// </summary>
public sealed class SkillCatalogTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-skills-").FullName;
    private string Project => Path.Combine(_root, "project");
    private string Home => Path.Combine(_root, "home");
    private string Native => Path.Combine(Project, ".agents", "skills");
    private string Claude => Path.Combine(Project, ".claude", "skills");
    private string UserNative => Path.Combine(Home, ".config", "codeninja", "skills");
    private string UserClaude => Path.Combine(Home, ".claude", "skills");
    public void Dispose() => Directory.Delete(_root, true);

    private static string Write(string root, string folder, string source)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, folder)).FullName;
        string path = Path.Combine(directory, "SKILL.md");
        File.WriteAllText(path, source);
        return path;
    }

    private static string Skill(string name, string description = "description", string body = "BODY MUST STAY PRIVATE") =>
        $"---\nname: {name}\ndescription: {description}\n---\n{body}";

    private SkillCatalog Discover(List<string> warnings, Settings? settings = null) =>
        SkillCatalog.Discover(Project, settings, Home, warning: warnings.Add);

    [Fact]
    public void AllFourRootsUseProjectThenNativePrecedenceAndOrdinalNames()
    {
        Write(UserClaude, "z-last", Skill("z-last", "user Claude"));
        Write(UserNative, "native-wins", Skill("native-wins", "user native"));
        Write(UserClaude, "native-wins", Skill("native-wins", "loser"));
        Write(Claude, "project-wins", Skill("project-wins", "project Claude"));
        Write(UserNative, "project-wins", Skill("project-wins", "loser"));
        string native = Write(Native, "a-first", Skill("a-first", "project native"));
        foreach (string root in new[] { Claude, UserNative, UserClaude }) Write(root, "a-first", Skill("a-first", "loser"));
        var warnings = new List<string>();
        var catalog = Discover(warnings);
        Assert.Empty(warnings);
        Assert.Equal(["a-first", "native-wins", "project-wins", "z-last"], catalog.Entries.Select(s => s.Name));
        Assert.Equal(["project native", "user native", "project Claude", "user Claude"], catalog.Entries.Select(s => s.Description));
        Assert.Equal(native, catalog.Entries[0].FilePath);
        Assert.DoesNotContain("loser", catalog.Text);
        Assert.DoesNotContain("BODY MUST STAY PRIVATE", catalog.Text);
        Assert.DoesNotContain(_root, catalog.Text);
    }

    [Fact]
    public void InvalidHigherPriorityEntryWarnsAndAllowsValidFallback()
    {
        string invalid = Write(Native, "fallback", "missing frontmatter");
        Write(Claude, "fallback", Skill("fallback", "valid fallback"));
        var warnings = new List<string>();
        Assert.Equal("valid fallback", Assert.Single(Discover(warnings).Entries).Description);
        Assert.Contains(invalid, Assert.Single(warnings));
    }

    [Fact]
    public void DisabledClaudeRootsAreNotInspected()
    {
        Write(Claude, "invalid", "not frontmatter");
        Write(UserClaude, "invalid", "not frontmatter");
        Write(Native, "project", Skill("project"));
        Write(UserNative, "user", Skill("user"));
        var warnings = new List<string>();
        Assert.Equal(["project", "user"], Discover(warnings, new(Claude: new(Skills: false))).Entries.Select(s => s.Name));
        Assert.Empty(warnings);
    }

    public static TheoryData<string> InvalidMetadata() =>
    [
        "plain body",
        "---\nname: valid\ndescription: missing closure",
        "---\nname: valid\n---",
        Skill("different"),
        Skill("Valid")
    ];

    [Theory]
    [MemberData(nameof(InvalidMetadata))]
    public void InvalidRequiredMetadataIsSkippedWithTheSkillFilePath(string source)
    {
        string path = Write(Native, "valid", source);
        Write(Native, "healthy", Skill("healthy"));
        var warnings = new List<string>();
        Assert.Equal("healthy", Assert.Single(Discover(warnings).Entries).Name);
        Assert.Contains(path, Assert.Single(warnings));
    }

    [Fact]
    public void RecursiveDiscoveryIsDeterministicAndDoesNotFollowDirectorySymlinks()
    {
        Write(Native, "z-group/shared", Skill("shared", "later"));
        Write(Native, "a-group/shared", Skill("shared", "first"));
        Write(Native, "deep/nested/valid", Skill("valid"));
        Write(Path.Combine(_root, "outside"), "hidden", Skill("hidden"));
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(Path.Combine(Native, "cycle"), Native);
            Directory.CreateSymbolicLink(Path.Combine(Native, "outside"), Path.Combine(_root, "outside"));
        }
        var warnings = new List<string>();
        var catalog = Discover(warnings);
        Assert.Equal(["shared", "valid"], catalog.Entries.Select(s => s.Name));
        Assert.Equal("first", catalog.Entries[0].Description);
        Assert.Empty(warnings);
    }
}
