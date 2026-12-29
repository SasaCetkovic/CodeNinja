using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Lsp;

namespace CodeNinja.Tests.Lsp;

/// <summary>The built-in server table, settings ids and overrides.</summary>
public sealed class LspServersTests
{
    [Fact]
    public void TreeSitterRegistrationDoesNotImplyServerSupport()
    {
        foreach (var language in LanguageRegistry.Default.Definitions)
        {
            var hasServer = language.GrammarName is "c-sharp" or "go" or "python" or "rust" or "typescript" or "tsx" or "javascript";
            foreach (var extension in language.Extensions)
            {
                Assert.Equal(hasServer, LspServers.FindByPath("/r/file" + extension) is not null);
            }
        }
        Assert.Null(LspServers.FindByPath("/r/notes.md"));
    }

    [Fact]
    public void TheTableUsesTheSettingsIds_InOrder()
    {
        Assert.Equal(LspSettings.BuiltInServerIds, LspServers.BuiltIn.Select(s => s.Id));
    }

    [Theory]
    [InlineData("a.cs", "csharp", "csharp", "csharp-ls", "")]
    [InlineData("a.go", "go", "go", "gopls", "")]
    [InlineData("a.py", "python", "python", "pyright-langserver", "--stdio")]
    [InlineData("a.pyi", "python", "python", "pyright-langserver", "--stdio")]
    [InlineData("a.rs", "rust", "rust", "rust-analyzer", "")]
    [InlineData("a.ts", "typescript", "typescript", "tsc", "--lsp --stdio")]
    [InlineData("a.mts", "typescript", "typescript", "tsc", "--lsp --stdio")]
    [InlineData("a.cts", "typescript", "typescript", "tsc", "--lsp --stdio")]
    [InlineData("a.TSX", "typescript", "typescriptreact", "tsc", "--lsp --stdio")]
    [InlineData("a.mjs", "typescript", "javascript", "tsc", "--lsp --stdio")]
    [InlineData("a.cjs", "typescript", "javascript", "tsc", "--lsp --stdio")]
    [InlineData("a.jsx", "typescript", "javascriptreact", "tsc", "--lsp --stdio")]
    public void AFile_RoutesToItsServerAndLanguageId(string file, string id, string languageId, string command, string args)
    {
        var server = LspServers.FindByPath("/r/" + file)!;

        Assert.Equal(id, server.Id);
        Assert.Equal(languageId, server.LanguageIdOf(file));
        Assert.Equal(command, server.Command);
        Assert.Equal(args, string.Join(' ', server.Args));
    }

    [Theory]
    [InlineData("/r/go.mod", "a.go", true)]
    [InlineData("/r/sub/go.work", "a.go", true)]
    [InlineData("/r/app.csproj", "a.cs", true)]
    [InlineData("/r/Directory.Build.props", "a.cs", true)]
    [InlineData("/r/tsconfig.json", "a.ts", true)]
    [InlineData("/r/Cargo.lock", "a.rs", true)]
    [InlineData("/r/pyrightconfig.json", "a.py", true)]
    [InlineData("/r/go.mod", "a.rs", false)]
    [InlineData("/r/README.md", "a.go", false)]
    public void ProjectFiles_BelongToTheirServer(string path, string source, bool expected)
    {
        Assert.Equal(expected, LspServers.FindByPath("/r/" + source)!.IsProjectFile(path));
    }

    [Fact]
    public void ASettingsEntry_ReplacesCommandAndArgs_IdMatchedIgnoringCase()
    {
        var settings = new LspSettings(new Dictionary<string, LspServerSettings>
        {
            ["TypeScript"] = new("typescript-language-server", ["--stdio"]),
            ["go"] = new("/opt/gopls")
        });

        var typescript = LspServers.FindByPath("/r/a.ts", settings)!;
        Assert.Equal("typescript-language-server", typescript.Command);
        Assert.Equal(["--stdio"], typescript.Args);
        Assert.Equal("TypeScript", typescript.Language);
        Assert.Empty(LspServers.FindByPath("/r/a.go", settings)!.Args);
        Assert.Equal("rust-analyzer", LspServers.FindByPath("/r/a.rs", settings)!.Command);
    }

    [Fact]
    public void ExplicitMappings_OverrideDefaultsAndExtendBuiltInsWithoutChangingOtherSessions()
    {
        var settings = new LspSettings(new Dictionary<string, LspServerSettings>
        {
            ["js-ls"] = new("custom", LanguageIds: new() { [".JS"] = "customJS" }),
            ["TypeScript"] = new("ts-ls", LanguageIds: new() { [".extra"] = "typescript", [".tsx"] = "special" }, RootMarkers: ["tsconfig.json"])
        });

        var custom = LspServers.FindByPath("a.js", settings)!;
        Assert.Equal("js-ls", custom.Id);
        Assert.Equal("customJS", custom.LanguageIdOf("a.Js"));
        Assert.Empty(custom.Args);

        var ts = LspServers.FindByPath("a.EXTRA", settings)!;
        Assert.Equal("typescript", ts.Id);
        Assert.Equal("ts-ls", ts.Command);
        Assert.Empty(ts.Args);
        Assert.Equal("special", ts.LanguageIdOf("a.tsx"));
        Assert.Equal("typescript", ts.LanguageIdOf("a.ts"));
        Assert.False(ts.Serves("a.js"));
        Assert.True(ts.IsProjectFile("package.json"));
        Assert.True(ts.IsRootMarker("tsconfig.json"));
        Assert.False(ts.IsRootMarker("package.json"));
        Assert.Equal("typescript", LspServers.FindByPath("a.js")!.Id);
        Assert.Null(LspServers.FindByPath("a.extra"));
    }

    [Theory]
    [InlineData("go", "file:///tmp/ü x.cs")]
    [InlineData("csharp", "file:///tmp/%C3%BC%20x.cs")]
    [InlineData("csharp", "file:///tmp/ü y.cs")]
    [InlineData("csharp", "csharp:/tmp/ü x.cs")]
    public void CallHierarchyItem_LeavesOtherServersDocumentsAndEscapedUrisAlone(string serverId, string uri)
    {
        var item = TestJson.ToElement(new { uri });
        Assert.Equal(item, LspUri.CallHierarchyItem(serverId, item, "file:///tmp/%C3%BC%20x.cs"));
    }

    [Theory]
    [InlineData("/tmp/a b/c#d.go", "/tmp/a%20b/c%23d.go")]
    [InlineData("/tmp/ünï.go", "/tmp/%C3%BCn%C3%AF.go")]
    [InlineData("/tmp/%20.go", "/tmp/%2520.go")]
    public void Uris_RoundTripPathsWithReservedCharacters(string suffix, string escaped)
    {
        string path = OperatingSystem.IsWindows() ? "C:" + suffix.Replace('/', '\\') : suffix;
        string uri = (OperatingSystem.IsWindows() ? "file:///C:" : "file://") + escaped;
        Assert.Equal(uri, LspUri.FromPath(path));
        Assert.Equal(path, LspUri.ToPath(uri));
        Assert.Null(LspUri.ToPath("jdt://contents/x.class"));
    }
}
