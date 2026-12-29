using System.Runtime.InteropServices;
using CodeNinja.CodeIntel;
using CodeNinja.Exceptions;

namespace CodeNinja.Tests.CodeIntel;

// The failure test temporarily changes the process working directory.
[Collection("SequentialCli")]
public sealed class OptionalLanguageRegistryTests
{
    // Use a shipped grammar to exercise the optional loader even on machines without Swift or TOML.
    private static string BundledC()
    {
        var filename = Path.GetFileName(LanguageRegistry.OptionalGrammarPath("c"));
        var root = AppContext.BaseDirectory;
        var flat = Path.Combine(root, filename);

        return File.Exists(flat) ? flat : Path.Combine(root, "runtimes", RuntimeInformation.RuntimeIdentifier, "native", filename);
    }

    private static LanguageDefinition ExplicitC(string path) => new("C", "c", [".c"], "CodeNinja.CodeIntel.Queries.c.tags.scm") { NativeLibraryPath = path };

    [Fact]
    public async Task AbsolutePathSuppliesSymbolsAndSyntaxForConcurrentParsers()
    {
        var language = ExplicitC(BundledC());
        await Parallel.ForEachAsync(Enumerable.Range(0, 16), (i, _) =>
        {
            var parser = new CodeParser();
            var result = parser.Parse(language, $"void run{i}(void) {{}}");
            Assert.Equal($"run{i}", Assert.Single(result.Captures).Name);
            Assert.NotEmpty(parser.ParseSyntax(language, "int f(void) { return 1 }"));

            return ValueTask.CompletedTask;
        });
    }

    [Fact]
    public void InvalidExplicitFileNeverFallsBackToAWorkingDirectoryGrammarWithTheSameName()
    {
        var bundled = BundledC();
        Assert.True(File.Exists(bundled));
        var cwd = Environment.CurrentDirectory;
        var temp = Directory.CreateTempSubdirectory("cn-grammar-");
        try
        {
            var filename = Path.GetFileName(bundled);
            var invalid = Path.Combine(temp.FullName, filename);
            File.WriteAllText(invalid, "not a library");
            Environment.CurrentDirectory = Path.GetDirectoryName(bundled)!;
            foreach (var path in new[] { invalid, filename })
            {
                var error = Assert.Throws<CodeParserException>(() => new CodeParser().Parse(ExplicitC(path), "void f(void) {}"));
                Assert.Contains("native grammar loading", error.Message);
            }
        }
        finally
        {
            Environment.CurrentDirectory = cwd;
            temp.Delete(recursive: true);
        }
    }
}
