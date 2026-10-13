using CodeNinja.CodeIntel;

namespace CodeNinja.Tests.CodeIntel;

/// <summary>
/// The syntax checker over every registered grammar. <see cref="CleanSources" /> and <see cref="MissingSources" /> also
/// drive the tools' syntax feedback tests.
/// </summary>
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

    [Fact]
    public async Task CrLfAndUnicodeLocationsUseUtf16CodeUnits()
    {
        const string source = "// 🙂\r\nconst x = 'é🙂'; @@@;\r\nfunction f() { return 1;";
        var path = Path.Combine(_folder, "unicode.js");
        await File.WriteAllTextAsync(path, source);
        var diagnostics = await new SyntaxChecker().CheckAsync(path);
        var error = Assert.Single(diagnostics, d => d.Kind == "ERROR");
        Assert.Equal(new SourceLocation(24, 1, 17), error.Range.Start);
        Assert.Equal(new SourceLocation(27, 1, 20), error.Range.End);
        var missing = Assert.Single(diagnostics, d => d.Kind == "MISSING");
        Assert.Equal(new SourceLocation(54, 2, 24), missing.Range.Start);
        Assert.Equal(missing.Range.Start, missing.Range.End);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
