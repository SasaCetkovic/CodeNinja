using System.Diagnostics;
using CodeNinja.Config;
using CodeNinja.Session;
using CodeNinja.Skills;

namespace CodeNinja.Tests.Skills;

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

    private SkillCatalog Discover(List<string>? warnings = null, Settings? settings = null, string? xdg = null) =>
        SkillCatalog.Discover(Project, settings, Home, xdg, warnings is null ? null : warnings.Add);

    [Fact]
    public void FilterRetainsSortedMetadataPathsAndNullVersusEmpty()
    {
        string path = Write(Native, "one", Skill("one", "First"));
        Write(Native, "two", Skill("two", "Second"));
        var catalog = Discover();
        Assert.Same(catalog, catalog.Filter(null));
        Assert.Same(SkillCatalog.Empty, catalog.Filter([]));
        var filtered = catalog.Filter(["one", "missing"]);
        Assert.Equal(path, Assert.Single(filtered.Entries).FilePath);
        Assert.Contains("First", filtered.Text);
        Assert.DoesNotContain("Second", filtered.Text);
        Assert.Equal("one", filtered.Entries[0].Name);
        Assert.Equal(2, catalog.Entries.Count);
    }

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

    public static IEnumerable<object[]> InvalidMetadata()
    {
        foreach (string source in new[]
        {
            "", "plain body", "---\nname: valid\ndescription: missing closure",
            "---\n[not, a, mapping]\n---", "---\nname: valid\n---",
            "---\ndescription: text\n---", "---\nname: [valid]\ndescription: text\n---",
            "---\nname: valid\ndescription: {nested: text}\n---",
            "---\nname: valid\ndescription: [text]\n---",
            "---\nname: valid\ndescription: \"   \"\n---",
            "---\nname: valid\ndescription: null\n---",
            "---\nname: valid\ndescription: [unterminated\n---",
            "---\nname: valid\nname: valid\ndescription: text\n---",
            Skill("different"), Skill("valid", new string('x', 1025)),
            Skill("Valid"), Skill("-valid"), Skill("valid-"), Skill("valid--name"), Skill("valid_name"),
            Skill(new string('a', 65)), "---\nname: \"\"\ndescription: text\n---"
        }) yield return [source];
    }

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

    [Theory]
    [InlineData("\"colon: and # quote\"", "colon: and # quote", "Available skills\n- valid: \"colon: and # quote\"")]
    [InlineData("'literal: scalar'", "literal: scalar", "Available skills\n- valid: \"literal: scalar\"")]
    [InlineData(">-\n  folded line\n  continues", "folded line continues", "Available skills\n- valid: \"folded line continues\"")]
    [InlineData("|-\n  first\n  second", "first\nsecond", "Available skills\n- valid: \"first\\nsecond\"")]
    public void YamlScalarFormsAndOptionalNestedMetadataAreSupported(string yamlDescription, string expected, string expectedCatalog)
    {
        Write(Native, "valid", $"---\r\nname: valid\r\ndescription: {yamlDescription}\nmetadata:\n  author: somebody\n  tags: [one, two]\nlicense: MIT\n---\nbody");
        var warnings = new List<string>();
        var catalog = Discover(warnings);
        Assert.Equal(expected, Assert.Single(catalog.Entries).Description);
        Assert.Equal(expectedCatalog, catalog.Text);
        Assert.Empty(warnings);
    }

    [Fact]
    public void ModelFacingCatalogKeepsNonAsciiAndMarkupReadableButEscapesStructure()
    {
        Write(Native, "readable", Skill("readable", "\"Šaša's <b> & +\""));
        Write(Native, "structured", Skill("structured", "|-\n  say \"hi\"\n  - injected: \"x\""));
        var warnings = new List<string>();
        var catalog = Discover(warnings);
        Assert.Equal("Available skills\n- readable: \"Šaša's <b> & +\"\n- structured: \"say \\\"hi\\\"\\n- injected: \\\"x\\\"\"", catalog.Text);
        Assert.DoesNotContain("\\u", catalog.Text);
        Assert.Equal(3, catalog.Text.Split('\n').Length);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("Null")]
    [InlineData("NULL")]
    [InlineData("~")]
    public void ExplicitYamlStringTagsPreserveNullLikeDescriptions(string value)
    {
        Write(Native, "valid", Skill("valid", "!!str " + value));
        var warnings = new List<string>();
        Assert.Equal(value, Assert.Single(Discover(warnings).Entries).Description);
        Assert.Empty(warnings);
    }

    [Fact]
    public async Task ZeroLengthNamedPipeIsSkippedWithoutOpeningAndHealthyDiscoveryContinues()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS() && !OperatingSystem.IsFreeBSD()) return;
        string folder = Directory.CreateDirectory(Path.Combine(Native, "pipe")).FullName;
        string pipe = Path.Combine(folder, "SKILL.md");
        using var mkfifo = Process.Start(new ProcessStartInfo("mkfifo") { ArgumentList = { pipe } })!;
        await mkfifo.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, mkfifo.ExitCode);
        Write(UserNative, "healthy", Skill("healthy"));
        var warnings = new List<string>();
        var catalog = await Task.Run(() => Discover(warnings)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("healthy", Assert.Single(catalog.Entries).Name);
        Assert.Contains(pipe, Assert.Single(warnings));
    }

    [Fact]
    public void NamingAndDescriptionLimitsIncludeTheirBoundaries()
    {
        Write(Native, "a", Skill("a", new string('x', 1024)));
        string longest = new('z', 64);
        Write(Native, longest, Skill(longest));
        Assert.Equal(["a", longest], Discover().Entries.Select(s => s.Name));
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

    [Fact]
    public void EnumerationOrderAndBodyEditsDoNotChangeCatalogBytesOrHashes()
    {
        string second = Write(Native, "second", Skill("second"));
        Write(Native, "first", Skill("first"));
        var original = Discover();
        Directory.Delete(Native, true);
        Write(Native, "first", Skill("first", body: "new body"));
        Write(Native, "second", Skill("second", body: "new body"));
        var changed = Discover();
        Assert.Equal(original.Text, changed.Text);
        Assert.Equal(PrefixHashes.Hash(original.Text), PrefixHashes.Hash(changed.Text));
        // Invalid UTF-8 beyond the closing delimiter must never be decoded during discovery.
        using (var stream = new FileStream(second, FileMode.Append)) stream.Write([0xff, 0xfe]);
        Assert.Equal(original.Text, Discover().Text);
    }

    [Fact]
    public void MissingRootsAreSilentAndAccessErrorsPermitOtherRoots()
    {
        var warnings = new List<string>();
        Assert.Same(SkillCatalog.Empty, Discover(warnings));
        Assert.Empty(warnings);
        Directory.CreateDirectory(Path.GetDirectoryName(Native)!);
        File.WriteAllText(Native, "a file where a directory is expected");
        Write(UserNative, "healthy", Skill("healthy"));
        Assert.Equal("healthy", Assert.Single(Discover(warnings).Entries).Name);
        Assert.Contains(Native, Assert.Single(warnings));
    }

    [Fact]
    public void UnreadableSkillWarnsAndContinues()
    {
        string path = Write(Native, "locked", Skill("locked"));
        Write(UserNative, "healthy", Skill("healthy"));
        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var warnings = new List<string>();
        Assert.Equal("healthy", Assert.Single(Discover(warnings).Entries).Name);
        Assert.Contains(path, Assert.Single(warnings));
    }

    [Fact]
    public void XdgOverrideIsUsedAndHomeOverrideKeepsFallbackHermetic()
    {
        string xdg = Path.Combine(_root, "xdg");
        Write(Path.Combine(xdg, "codeninja", "skills"), "xdg", Skill("xdg"));
        Write(UserNative, "fallback", Skill("fallback"));
        Assert.Equal("xdg", Assert.Single(Discover(xdg: xdg).Entries).Name);
        Assert.Equal("fallback", Assert.Single(Discover().Entries).Name);
    }
}
