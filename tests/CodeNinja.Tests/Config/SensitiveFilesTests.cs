using CodeNinja.Config;

namespace CodeNinja.Tests.Config;

/// <summary>Proves the sensitive-file matcher (Story 9.2): defaults, template exceptions, added patterns and the notice.</summary>
public sealed class SensitiveFilesTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "cn-sensitive-root");

    private static string P(string relative) => Path.Combine(Root, relative);

    private static SensitiveFiles Matcher(params string[] extra) => new(Root, extra);

    [Fact]
    public void DefaultsAndExceptions_AreTheDocumentedLists()
    {
        Assert.Equal([".env*", "*.pem", "*.key", "*.pfx", "id_*", ".npmrc", "secrets.*", "auth.json"], SensitiveFiles.DefaultPatterns);
        Assert.Equal([".env.example", ".env.sample", ".env.template"], SensitiveFiles.TemplateExceptions);
    }

    [Theory]
    [InlineData(".env")]
    [InlineData(".env.local")]
    [InlineData(".env.production")]
    [InlineData(".envrc")]
    [InlineData(".env.example.local")]
    [InlineData("server.pem")]
    [InlineData("tls.key")]
    [InlineData("cert.pfx")]
    [InlineData("id_rsa")]
    [InlineData("id_ed25519.pub")]
    [InlineData(".npmrc")]
    [InlineData("secrets.json")]
    [InlineData("secrets.yaml")]
    [InlineData("auth.json")]
    public void DefaultPattern_MatchesFileName_AtRootAndNested(string name)
    {
        var matcher = Matcher();
        Assert.True(matcher.IsSensitive(P(name)));
        Assert.True(matcher.IsSensitive(P(Path.Combine("config", "deep", name))));
        Assert.True(matcher.IsSensitive(name));
    }

    [Theory]
    [InlineData("a.txt")]
    [InlineData("env")]
    [InlineData("my.env")]
    [InlineData("x.pem.bak")]
    [InlineData("keys.txt")]
    [InlineData("secrets")]
    [InlineData("my-secrets.json")]
    [InlineData("ids.txt")]
    [InlineData("npmrc")]
    [InlineData("oauth.json")]
    [InlineData("auth.json.lock")]
    [InlineData(".env.example")]
    [InlineData(".env.sample")]
    [InlineData(".env.template")]
    public void OrdinaryFilesAndTemplates_AreNotSensitive(string name)
    {
        var matcher = Matcher();
        Assert.False(matcher.IsSensitive(P(name)));
        Assert.False(matcher.IsSensitive(P(Path.Combine("nested", name))));
    }

    [Fact]
    public void TemplateException_IsExactName_CaseSensitiveExceptOnWindows()
    {
        var matcher = Matcher();
        Assert.Equal(!OperatingSystem.IsWindows(), matcher.IsSensitive(P(".env.EXAMPLE")));
        Assert.Equal(OperatingSystem.IsWindows(), matcher.IsSensitive(P(".ENV")));
        Assert.Equal(OperatingSystem.IsWindows(), matcher.IsSensitive(P("SERVER.PEM")));
    }

    [Theory]
    [InlineData(".env.example")]
    [InlineData("*.example")]
    [InlineData(".env*")]
    public void AddedPattern_StillAppliesToTemplates(string pattern)
    {
        var matcher = Matcher(pattern);
        Assert.True(matcher.IsSensitive(P(".env.example")));
        Assert.Equal(pattern == ".env*", matcher.IsSensitive(P(".env.sample")));
    }

    [Fact]
    public void SlashPattern_MatchesPathRelativeToRoot_WithOptionalLeadingSlash()
    {
        foreach (string pattern in new[] { "notes/*", "/notes/*", "notes/**" })
        {
            var matcher = Matcher(pattern);
            Assert.True(matcher.IsSensitive(P(Path.Combine("notes", "local.md"))), pattern);
            Assert.True(matcher.IsSensitive(P(Path.Combine("notes", "sub", "deep.md"))), pattern);
            Assert.True(matcher.IsSensitive(Path.Combine("notes", "local.md")), pattern);
            Assert.True(matcher.IsSensitive("./notes/local.md"), pattern);
            Assert.False(matcher.IsSensitive(P(Path.Combine("other", "notes", "local.md"))), pattern);
            Assert.False(matcher.IsSensitive(P("notes.md")), pattern);
        }

        var exact = Matcher("config/app.json");
        Assert.True(exact.IsSensitive(P(Path.Combine("config", "app.json"))));
        Assert.False(exact.IsSensitive(P(Path.Combine("sub", "config", "app.json"))));
    }

    [Fact]
    public void NamePattern_MatchesOnlyFiles_SoADirectoryNeedsASlashPattern()
    {
        var matcher = Matcher("notes");
        Assert.False(matcher.IsSensitive(P(Path.Combine("notes", "local.md"))));
        Assert.True(matcher.IsSensitive(P(Path.Combine("dir", "notes"))));
        Assert.False(matcher.IsSensitive(P("notes") + Path.DirectorySeparatorChar));
    }

    [Fact]
    public void OutsideRoot_IsCheckedOnlyAgainstNamePatterns()
    {
        string outside = Path.Combine(Path.GetTempPath(), "cn-sensitive-elsewhere");
        var matcher = Matcher("*.secret", "notes/*");
        Assert.True(matcher.IsSensitive(Path.Combine(outside, ".env")));
        Assert.True(matcher.IsSensitive(Path.Combine(outside, "a.secret")));
        Assert.False(matcher.IsSensitive(Path.Combine(outside, "notes", "local.md")));
        Assert.False(matcher.IsSensitive(Path.Combine("..", "elsewhere", "notes", "local.md")));
        Assert.True(matcher.IsSensitive(Path.Combine("..", "elsewhere", ".env")));
        // A sibling directory whose name starts with the root's name is outside the root.
        Assert.False(matcher.IsSensitive(Root + "-sibling" + Path.DirectorySeparatorChar + Path.Combine("notes", "x.md")));
    }

    [Fact]
    public void Wildcards_StarAndQuestionMark_OtherCharactersLiteral()
    {
        var matcher = Matcher("key?.txt", "[ab].txt", "{a,b}.cfg");
        Assert.True(matcher.IsSensitive(P("key1.txt")));
        Assert.False(matcher.IsSensitive(P("key12.txt")));
        Assert.False(matcher.IsSensitive(P("key.txt")));
        Assert.True(matcher.IsSensitive(P("[ab].txt")));
        Assert.False(matcher.IsSensitive(P("a.txt")));
        Assert.True(matcher.IsSensitive(P("{a,b}.cfg")));
        Assert.False(matcher.IsSensitive(P("a.cfg")));

        // A backslash makes the next character literal.
        var escaped = Matcher(@"star\*.txt");
        Assert.True(escaped.IsSensitive(P("star*.txt")));
        Assert.False(escaped.IsSensitive(P("starry.txt")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("a\0b")]
    [InlineData(null)]
    public void InvalidPath_ReturnsFalse_NeverThrows(string? path)
    {
        Assert.False(Matcher("*").IsSensitive(path!));
    }

    [Fact]
    public void ExtraPatterns_SkipBlanks_AndDropDuplicates_InOrder()
    {
        var matcher = new SensitiveFiles(Root, ["b", " ", "a", "b", ""]);
        Assert.Equal(["b", "a"], matcher.ExtraPatterns);
        Assert.Empty(new SensitiveFiles(Root).ExtraPatterns);
    }

    [Fact]
    public void FromSettings_UsesSearchSensitiveFiles()
    {
        var matcher = SensitiveFiles.FromSettings(Root, new Settings(Search: new SearchSettings(SensitiveFiles: ["*.secret"])));
        Assert.True(matcher.IsSensitive(P("x.secret")));
        Assert.True(matcher.IsSensitive(P(".env")));
        Assert.False(SensitiveFiles.FromSettings(Root, new Settings()).IsSensitive(P("x.secret")));
    }

    [Fact]
    public void WithheldNotice_SingularAndPlural()
    {
        Assert.Equal("[1 match in sensitive files withheld]", SensitiveFiles.WithheldNotice(1));
        Assert.Equal("[2 matches in sensitive files withheld]", SensitiveFiles.WithheldNotice(2));
        Assert.Equal("[1000 matches in sensitive files withheld]", SensitiveFiles.WithheldNotice(1000));
    }
}
