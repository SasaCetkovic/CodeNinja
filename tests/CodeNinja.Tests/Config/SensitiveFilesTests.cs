using CodeNinja.Config;

namespace CodeNinja.Tests.Config;

/// <summary>
/// The sensitive-file matcher (Story 9.2): default name patterns, template exceptions, root-relative slash patterns with
/// wildcards, and paths outside the root.
/// </summary>
public sealed class SensitiveFilesTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "cn-sensitive-root");

    private static string P(string relative) => Path.Combine(Root, relative);

    private static SensitiveFiles Matcher(params string[] extra) => new(Root, extra);

    [Theory]
    [InlineData(".env")]
    [InlineData(".env.local")]
    [InlineData(".env.production")]
    [InlineData(".envrc")]
    [InlineData(".env.example.local")]
    [InlineData("server.pem")]
    [InlineData("tls.key")]
    [InlineData("cert.pfx")]
    [InlineData("cert.p12")]
    [InlineData(".git")]
    [InlineData(".git-credentials")]
    [InlineData(".netrc")]
    [InlineData(".pypirc")]
    [InlineData(".mcp.json")]
    [InlineData("credentials.json")]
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

    [Theory]
    [InlineData(".git")]
    [InlineData(".claude")]
    [InlineData(".codeninja")]
    [InlineData(".ssh")]
    [InlineData(".aws")]
    public void DefaultDirectories_HideContentsAtAnyDepth_WithoutMatchingSimilarNames(string directory)
    {
        var matcher = Matcher();
        Assert.True(matcher.IsSensitive($"{directory}/config"));
        Assert.True(matcher.IsSensitive($"src/app/{directory}/sub/file.json"));
        Assert.False(matcher.IsSensitive($"{directory}-example/config"));
        Assert.False(matcher.IsSensitive($"src/example{directory}/config"));
    }

    [Fact]
    public void ExplicitEnvWildcard_AlsoHidesTemplates() => Assert.True(Matcher(".env*").IsSensitive(".env.example"));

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

        // Wildcards are * and ?; every other character, after a backslash too, is literal.
        var wildcards = Matcher("key?.txt", "[ab].txt", "{a,b}.cfg", @"star\*.txt");
        Assert.True(wildcards.IsSensitive(P("key1.txt")));
        Assert.False(wildcards.IsSensitive(P("key12.txt")));
        Assert.True(wildcards.IsSensitive(P("[ab].txt")));
        Assert.False(wildcards.IsSensitive(P("a.txt")));
        Assert.True(wildcards.IsSensitive(P("{a,b}.cfg")));
        Assert.False(wildcards.IsSensitive(P("a.cfg")));
        Assert.True(wildcards.IsSensitive(P("star*.txt")));
        Assert.False(wildcards.IsSensitive(P("starry.txt")));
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
}
