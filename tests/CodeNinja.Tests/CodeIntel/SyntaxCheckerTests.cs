using CodeNinja.CodeIntel;

namespace CodeNinja.Tests.CodeIntel;

/// <summary>
/// The syntax checker over every registered grammar. The clean and malformed <see cref="Samples" /> also
/// drive the tools' syntax feedback tests.
/// </summary>
public sealed class SyntaxCheckerTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("cn-syntax-").FullName;

    public static IEnumerable<(string Extension, string Clean, string Missing)> Samples
    {
        get
        {
            yield return (".cs", "class Widget { void Run() {} }", "class C { void F() { return } }");
            yield return (".go", "package main\nfunc main() {}", "package main\nfunc main() { println(1 }");
            yield return (".py", "def helper():\n    pass\n", "def helper(:\n    pass\n");
            yield return (".rs", "fn main() {}", "fn main() { let x = 1 }");
            yield return (".ts", "interface Widget { run(): void; }", "function f() {");
            yield return (".tsx", "const widget = <div/>;", "function f() { return <div/>;");
            yield return (".js", "function helper() {}", "function f() {");
            yield return (".jsx", "const widget = <div/>;", "function f() { return <div/>;");
            yield return (".sh", "helper() { return 0; }\nhelper", "(echo ok");
            yield return (".c", "int main(void) { return 0; }", "int main(void) { return 0 }");
            yield return (".cpp", "class Box {};", "int main(void) { return 0 }");
            yield return (".css", ".card { color: red; }", ".card { color: red;");
            yield return (".html", "<h1>Title</h1>", "<h1>Title</h1");
            yield return (".json", "{\"theme\": 1}", "{\"theme\": 1");
            yield return (".razor", "@code { void Run() { Run(); } }", "@code { void Run() { return } }");
            if (LanguageRegistry.Default.FindByPath("sample.swift") != null)
                yield return (".swift", "func helper() {}\n", "func helper( {}\n");
            if (LanguageRegistry.Default.FindByPath("sample.toml") != null)
                yield return (".toml", "[server]\nport = 80\n", "a. = true\n");
        }
    }

    public static IEnumerable<object[]> CleanSources => Samples.Select(s => new object[] { s.Extension, s.Clean });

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
        // @@@ is valid as a Bash command or HTML text.
        var malformed = source + "\n<\n";
        var result = new CodeParser().Parse(LanguageRegistry.Default.FindByPath(path)!, malformed);
        Assert.True(result.HasSyntaxErrors);
        await File.WriteAllTextAsync(path, malformed);
        var diagnostics = await new SyntaxChecker().CheckAsync(path);
        Assert.Equal(result.SyntaxDiagnostics, diagnostics);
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
