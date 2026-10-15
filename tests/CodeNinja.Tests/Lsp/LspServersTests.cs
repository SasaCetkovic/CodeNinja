using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Lsp;

namespace CodeNinja.Tests.Lsp;

/// <summary>The built-in server table: parity with the tree-sitter languages and the settings ids, and overrides.</summary>
public sealed class LspServersTests
{
    [Fact]
    public void EveryTreeSitterExtension_MapsToAServer()
    {
        foreach (string extension in LanguageRegistry.Default.Definitions.SelectMany(d => d.Extensions))
        {
            Assert.True(LspServers.FindByPath("/r/file" + extension) is not null, $"no language server serves {extension}");
        }
        Assert.Null(LspServers.FindByPath("/r/notes.md"));
    }

    [Fact]
    public void TheTableUsesTheSettingsIds_InOrder()
    {
        Assert.Equal(LspSettings.ServerIds, LspServers.BuiltIn.Select(s => s.Id));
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

    [Theory]
    [InlineData("/tmp/a b/c#d.go", "file:///tmp/a%20b/c%23d.go")]
    [InlineData("/tmp/ünï.go", "file:///tmp/%C3%BCn%C3%AF.go")]
    public void Uris_RoundTripPathsWithReservedCharacters(string path, string uri)
    {
        Assert.Equal(uri, LspUri.FromPath(path));
        Assert.Equal(path, LspUri.ToPath(uri));
        Assert.Null(LspUri.ToPath("jdt://contents/x.class"));
    }
}
