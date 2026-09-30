using CodeNinja.CodeIntel;

namespace CodeNinja.Tests.CodeIntel;

public sealed class SyntaxCheckerTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("cn-syntax-").FullName;

    public static TheoryData<string, string> CleanSources => new()
    {
        { ".cs", "class Widget { void Run() {} }" },
        { ".go", "package main\nfunc main() {}" },
        { ".py", "def helper():\n    pass\n" },
        { ".rs", "fn main() {}" },
        { ".ts", "interface Widget { run(): void; }" },
        { ".tsx", "const widget = <div/>;" },
        { ".js", "function helper() {}" },
        { ".jsx", "const widget = <div/>;" }
    };

    public static TheoryData<string, string> MissingSources => new()
    {
        { ".cs", "class C { void F() { return } }" },
        { ".go", "package main\nfunc main() { println(1 }" },
        { ".py", "def helper(:\n    pass\n" },
        { ".rs", "fn main() { let x = 1 }" },
        { ".ts", "function f() {" },
        { ".tsx", "function f() { return <div/>;" },
        { ".js", "function f() {" },
        { ".jsx", "function f() { return <div/>;" }
    };

    [Theory]
    [MemberData(nameof(CleanSources))]
    public async Task CleanFilesHaveNoDiagnostics(string extension, string source)
    {
        var path = Path.Combine(_folder, "clean" + extension);
        await File.WriteAllTextAsync(path, source);
        var checker = new SyntaxChecker();
        Assert.True(checker.SupportsPath(path));
        Assert.Empty(await checker.CheckAsync(path));
    }

    [Theory]
    [MemberData(nameof(CleanSources))]
    public async Task EveryGrammarReportsErrorNodes(string extension, string source)
    {
        var path = Path.Combine(_folder, "error" + extension);
        var malformed = source + "\n@@@\n";
        await File.WriteAllTextAsync(path, malformed);
        var diagnostics = await new SyntaxChecker().CheckAsync(path);
        Assert.Contains(diagnostics, d => d.Kind == "ERROR");
        Assert.All(diagnostics, d => Assert.InRange(d.Range.Start.Offset, 0, malformed.Length));
    }

    [Theory]
    [MemberData(nameof(MissingSources))]
    public void EveryGrammarReportsZeroWidthMissingNodes(string extension, string source)
    {
        var diagnostics = new CodeParser().ParseSyntax(LanguageRegistry.Default.FindByExtension(extension)!, source);
        var missing = diagnostics.Where(d => d.Kind == "MISSING").ToArray();
        Assert.NotEmpty(missing);
        Assert.All(missing, d => Assert.Equal(d.Range.Start, d.Range.End));
    }

    [Fact]
    public void ReportsAllNestedErrorsAndMissingNodesUnderErrors()
    {
        // Native recovery creates an ERROR containing both a MISSING identifier and another ERROR.
        var source = "function outer() { @@@ function inner() { ??? }";
        var diagnostics = new CodeParser().ParseSyntax(LanguageRegistry.Default.FindByExtension(".js")!, source);
        Assert.Equal(new[]
        {
            ("ERROR", "ERROR", 19, 22),
            ("ERROR", "ERROR", 41, 45),
            ("MISSING", "identifier", 41, 41),
            ("ERROR", "ERROR", 44, 45),
            ("MISSING", "}", 47, 47)
        }, diagnostics.Select(d => (d.Kind, d.NodeType, d.Range.Start.Offset, d.Range.End.Offset)));
    }

    [Fact]
    public void CrLfAndUnicodeLocationsUseUtf16CodeUnits()
    {
        const string source = "// 🙂\r\nconst x = 'é🙂'; @@@;\r\nfunction f() { return 1;";
        var diagnostics = new CodeParser().ParseSyntax(LanguageRegistry.Default.FindByExtension(".js")!, source);
        var error = Assert.Single(diagnostics, d => d.Kind == "ERROR");
        Assert.Equal(new SourceLocation(24, 1, 17), error.Range.Start);
        Assert.Equal(new SourceLocation(27, 1, 20), error.Range.End);
        var missing = Assert.Single(diagnostics, d => d.Kind == "MISSING");
        Assert.Equal(new SourceLocation(54, 2, 24), missing.Range.Start);
        Assert.Equal(missing.Range.Start, missing.Range.End);
    }

    [Fact]
    public void SyntaxParsingDoesNotLoadOrCompileTagsQueries()
    {
        var language = new LanguageDefinition("JavaScript", "javascript", [".js"], "missing-query-resource");
        Assert.Empty(new CodeParser().ParseSyntax(language, "const x = 1;"));
        Assert.NotEmpty(new CodeParser().ParseSyntax(language, "@@@"));
    }

    [Fact]
    public void ExistingParseResultAlsoExposesSyntaxDiagnostics()
    {
        var result = new CodeParser().Parse(LanguageRegistry.Default.FindByExtension(".js")!, "function f() {");
        Assert.True(result.HasSyntaxErrors);
        Assert.Contains(result.SyntaxDiagnostics, d => d.Kind == "MISSING");
    }

    [Fact]
    public async Task UnsupportedPathDoesNotReadEvenWhenFileDoesNotExist()
    {
        var checker = new SyntaxChecker();
        var path = Path.Combine(_folder, "missing.txt");
        Assert.False(checker.SupportsPath(path));
        Assert.Empty(await checker.CheckAsync(path));
    }

    [Fact]
    public async Task SupportedReadFailureIsAvailableToTheCaller()
    {
        await Assert.ThrowsAsync<FileNotFoundException>(() => new SyntaxChecker().CheckAsync(Path.Combine(_folder, "missing.cs")));
    }

    [Fact]
    public async Task NativeFaultIsAvailableToTheCallerWithoutLoadingQueries()
    {
        var language = new LanguageDefinition("Broken", "does-not-exist", [".broken"], "missing-query-resource");
        var checker = new SyntaxChecker(new LanguageRegistry([language]));
        var path = Path.Combine(_folder, "file.broken");
        await File.WriteAllTextAsync(path, "source");
        var fault = await Assert.ThrowsAsync<CodeParserException>(() => checker.CheckAsync(path));
        Assert.Contains("native grammar loading", fault.Message);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
