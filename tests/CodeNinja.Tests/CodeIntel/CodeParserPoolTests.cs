using System.Collections.Concurrent;
using System.Text;
using CodeNinja.CodeIntel;

namespace CodeNinja.Tests.CodeIntel;

/// <summary>A1: the parser rents native grammars and compiled queries from a per-language pool.</summary>
public sealed class CodeParserPoolTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-parser-pool-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static LanguageDefinition Fixture(string name, string grammar, string resource) =>
        new(name, grammar, [".fixture"], "CodeNinja.Tests.CodeIntel.Fixtures." + resource, typeof(CodeParserPoolTests).Assembly);

    private static string Source(int n) =>
        $"namespace N{n} {{ class C{n} {{ void M{n}() {{ Helper{n}(); }} void Helper{n}() {{}} }} }}";

    private static string Render(ParseResult result) =>
        string.Join('\n', result.Captures.Select(c => $"{c.CaptureName} {c.Name} {c.NameRange} {c.NodeRange}")) +
        $"|{result.HasSyntaxErrors}|{result.SyntaxDiagnostics.Count}";

    [Fact]
    public async Task ConcurrentParses_MatchSequentialParses()
    {
        var csharp = LanguageRegistry.Default.FindByExtension(".cs")!;
        var python = LanguageRegistry.Default.FindByExtension(".py")!;
        var parser = new CodeParser();
        var expected = Enumerable.Range(0, 48).Select(n => n % 2 == 0
            ? Render(parser.Parse(csharp, Source(n)))
            : Render(parser.Parse(python, $"def f{n}():\n    g{n}()\n"))).ToArray();

        var actual = new ConcurrentDictionary<int, string>();
        await Parallel.ForEachAsync(Enumerable.Range(0, 48 * 8), new ParallelOptions { MaxDegreeOfParallelism = 8 },
            (i, _) =>
            {
                var n = i % 48;
                var result = n % 2 == 0
                    ? new CodeParser().Parse(csharp, Source(n))
                    : parser.Parse(python, $"def f{n}():\n    g{n}()\n");
                Assert.Equal(expected[n], Render(result));
                actual[i] = Render(result);

                return ValueTask.CompletedTask;
            });

        Assert.Equal(48 * 8, actual.Count);
    }

    [Fact]
    public void QueryCompilationFailure_IsReportedEveryTime_AndLeavesTheLanguageUsableForSyntax()
    {
        var invalid = Fixture("Python", "python", "invalid.scm");
        var parser = new CodeParser();

        for (var i = 0; i < 2; i++)
            Assert.Contains("tags query compilation", Assert.Throws<CodeParserException>(() => parser.Parse(invalid, "x = 1\n")).Message);

        Assert.Empty(parser.ParseSyntax(invalid, "x = 1\n"));
        Assert.NotEmpty(parser.ParseSyntax(invalid, "def broken(:\n"));
    }

    [Fact]
    public void ParseSyntax_AndParse_ShareAGrammar_AndAgree()
    {
        var python = LanguageRegistry.Default.FindByExtension(".py")!;
        var parser = new CodeParser();
        const string source = "def broken(:\n    pass\n";

        var syntax = parser.ParseSyntax(python, source);
        var parsed = parser.Parse(python, source);

        Assert.Equal(syntax, parsed.SyntaxDiagnostics);
        Assert.Equal(syntax, parser.ParseSyntax(python, source));
    }

    [Fact]
    public void LoadTagsQuery_ReadsTheResourceOnce_AndAMissingOneFailsEveryTime()
    {
        var csharp = new LanguageDefinition("C#", "c-sharp", [".cs"], "CodeNinja.CodeIntel.Queries.c-sharp.tags.scm");
        Assert.Same(csharp.LoadTagsQuery(), csharp.LoadTagsQuery());

        var missing = Fixture("Python", "python", "missing.scm");
        for (var i = 0; i < 2; i++)
            Assert.Contains("embedded query loading",
                Assert.Throws<CodeParserException>(() => new CodeParser().Parse(missing, "")).Message);
    }

    [Fact]
    public async Task RepoMap_ParallelBuilds_AreIdentical_AndKeepPathOrder()
    {
        var files = new List<string>();
        for (var i = 0; i < 40; i++)
        {
            var path = Path.Combine(_root, $"dir{i % 4}", $"File{i:D2}.cs");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var calls = new StringBuilder();
            for (var j = 0; j < 5; j++) calls.Append($"Shared{(i + j) % 7}(); ");
            File.WriteAllText(path, $"class File{i:D2} {{ void Shared{i % 7}() {{ {calls} }} void Own{i}() {{ Shared{i % 3}(); }} }}");
            files.Add(path);
        }

        var first = await new RepoMapBuilder().BuildAsync(_root, files, 4096);
        Assert.NotEqual(RepoMapSnapshot.Empty, first);
        for (var run = 0; run < 3; run++)
        {
            files.Reverse();
            var again = await new RepoMapBuilder().BuildAsync(_root, files, 4096);
            Assert.Equal(first.Text, again.Text);
        }
    }
}
