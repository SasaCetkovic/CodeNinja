using System.Collections.Concurrent;
using CodeNinja.CodeIntel;

namespace CodeNinja.Tests.CodeIntel;

/// <summary>A1: the parser shares immutable queries and rents a separate parser for each concurrent call.</summary>
public sealed class CodeParserPoolTests
{
    private static string Source(int n) =>
        $"namespace N{n} {{ class C{n} {{ void M{n}() {{ Helper{n}(); }} void Helper{n}() {{}} }} }}";

    private static string Render(ParseResult result) =>
        string.Join('\n', result.Captures.Select(c => $"{c.CaptureName} {c.Name} {c.NameRange} {c.NodeRange}")) +
        $"|{result.HasSyntaxErrors}|{result.SyntaxDiagnostics.Count}";

    [Fact]
    public async Task ConcurrentIndexingDoesNotDisableFullQueryReferences()
    {
        const string source = "// 😀\r\nclass Box { constructor() {} run() { this.call(); require('x'); } }";
        var language = LanguageRegistry.Default.FindByPath("box.ts")!;
        var parser = new CodeParser();
        var expected = parser.Parse(language, source);
        var definitions = expected.Captures.Where(c => c.CaptureName.StartsWith("definition.", StringComparison.Ordinal)).ToArray();
        Assert.DoesNotContain(definitions, d => d.Name == "constructor");
        Assert.Contains(expected.Captures, c => c.Name == "call" && c.CaptureName == "reference.call");

        await Parallel.ForAsync(0, 100, new ParallelOptions { MaxDegreeOfParallelism = 8 }, (i, _) =>
        {
            if (i % 2 == 0)
                Assert.Equal(definitions, parser.ParseDefinitions(language, source));
            else
                Assert.Equal(expected.Captures, parser.Parse(language, source).Captures);

            return ValueTask.CompletedTask;
        });
    }

    [Fact]
    public async Task ConcurrentParses_MatchSequentialParses()
    {
        var csharp = LanguageRegistry.Default.FindByPath("source.cs")!;
        var python = LanguageRegistry.Default.FindByPath("source.py")!;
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
}
