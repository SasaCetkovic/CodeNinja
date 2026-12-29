using System.Text;
using CodeNinja.CodeIntel;
using TreeSitter;

namespace CodeNinja.Tests.Contracts;

/// <summary>R5: pinned grammar loads, parses, and executes its matching tags query on every target platform.</summary>
public class TreeSitterContractTests
{
    [Fact]
    public void R5_IndexQueriesContainExactlyTheOriginalDefinitionPatternsInOrder()
    {
        foreach (var language in LanguageRegistry.Default.Definitions)
        {
            var grammar = LanguageRegistry.Default.LoadGrammar(language.GrammarName);
            var tags = language.LoadTagsQuery();
            var expected = Patterns(grammar, tags, definitionsOnly: true);
            var actual = Patterns(grammar, language.IndexQuery(tags), definitionsOnly: false);
            Assert.NotEmpty(expected);
            Assert.Equal(expected, actual);
        }

        static List<string> Patterns(Language grammar, string text, bool definitionsOnly)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            var query = new Query(grammar, bytes);
            var definitions = Enumerable.Range(0, (int)query.CaptureCount).Select(i => (uint)i)
                .Where(id => query.CaptureNameForId(id).StartsWith("definition.", StringComparison.Ordinal)).ToArray();
            var patterns = new List<string>();
            for (uint i = 0; i < query.PatternCount; i++)
            {
                if (!definitionsOnly || definitions.Any(id => query.CaptureQuantifierForId(i, id) != Quantifier.Zero))
                {
                    var start = (int)query.StartByteForPattern(i);
                    var end = (int)query.EndByteForPattern(i);
                    patterns.Add(Encoding.UTF8.GetString(bytes.AsSpan(start, end - start)).TrimEnd());
                }
            }

            return patterns;
        }
    }

    [Theory]
    [InlineData(".cs", "namespace A.B { class Outer { record Inner { void M() { Call(); } } } class Next { delegate void D(); } }", "Outer,Inner,M,Next,D")]
    [InlineData(".cs", "namespace A { interface I { void M(); } struct S { enum E { A } } }", "A,I,M,S,E")]
    [InlineData(".cs", "namespace A; static class Ext { extension(string s) { public int Len() => s.Length; } }", "Ext,Len")]
    [InlineData(".cs", "class A {\n# if DEBUG\n void First() {}\n#else\n void Other() {}\n#endif\n}", "A,First,Other")]
    [InlineData(".cs", "class A { void Run() {\n#if DEBUG\nclass Local {}\n#endif\n} }", "A,Run,Local")]
    [InlineData(".json", "{\"a\":{\"hidden\":3},\"b\":[{\"deep\":1}],\"\\u0063\":4} {\"more\":true}", "a,b,more")]
    public void R5_ScopedDefinitionQueriesMatchFullTraversal(string extension, string source, string names)
    {
        var language = LanguageRegistry.Default.FindByPath("file" + extension)!;
        var parser = new CodeParser();
        var full = parser.Parse(language, source);
        Assert.False(full.HasSyntaxErrors);
        var definitions = parser.ParseDefinitions(language, source);
        Assert.Equal(names, string.Join(',', definitions.Select(c => c.Name)));
        Assert.Equal(full.Captures.Where(c => c.CaptureName.StartsWith("definition.", StringComparison.Ordinal)), definitions);
    }

    [Theory]
    [InlineData(".cs", "class Widget { void Run() { this.Run(); } }", "definition.class", "Widget", "reference.send", "Run")]
    [InlineData(".go", "package main\nfunc helper() {}\nfunc main() { helper() }", "definition.function", "helper", "reference.call", "helper")]
    [InlineData(".py", "def helper():\n    pass\nhelper()\n", "definition.function", "helper", "reference.call", "helper")]
    [InlineData(".rs", "fn helper() {} fn main() { helper(); }", "definition.function", "helper", "reference.call", "helper")]
    [InlineData(".ts", "interface Widget { run(): void; } function helper() {} helper();", "definition.interface", "Widget", "reference.call", "helper")]
    [InlineData(".tsx", "interface Widget { run(): void; } function helper() { return <div/>; } helper();", "definition.interface", "Widget", "reference.call", "helper")]
    [InlineData(".js", "/** docs */ function helper() {} helper();", "definition.function", "helper", "reference.call", "helper")]
    [InlineData(".jsx", "function helper() { return <div/>; } helper();", "definition.function", "helper", "reference.call", "helper")]
    [InlineData(".sh", "helper() { return 0; }\nhelper", "definition.function", "helper", "reference.call", "helper")]
    [InlineData(".c", "int helper(void) { return 1; } int main(void) { return helper(); }", "definition.function", "helper", "reference.call", "helper")]
    [InlineData(".cpp", "class Widget { public: void run() {} }; void use(Widget& w) { w.run(); }", "definition.method", "run", "reference.call", "run")]
    [InlineData(".razor", "@code { void Run() { Run(); } }", "definition.method", "Run", "reference.call", "Run")]
    [InlineData(".html", "<main id='app'><h1>Welcome</h1></main>", "definition.id", "app", "definition.heading", "Welcome")]
    [InlineData(".css", ".card { color: red; } @keyframes pulse { from { opacity: 0; } }", "definition.selector", ".card", "definition.keyframes", "pulse")]
    [InlineData(".json", "{\"theme\": {\"color\": \"red\"}, \"items\": []}", "definition.key", "theme", "definition.key", "items")]
    [InlineData(".toml", "[server]\nport = 80\n", "definition.table", "server", "definition.key", "port")]
    [InlineData(".swift", "class Box { func run() {} }\n", "definition.class", "Box", "definition.method", "run")]
    public void R5_AllSupportedGrammars_ParseAndExecuteMeaningfulTags(
        string extension,
        string source,
        string definitionCapture,
        string definitionName,
        string secondCapture,
        string secondName)
    {
        var language = LanguageRegistry.Default.FindByPath("sample" + extension)!;
        var diagnostic = $"{language.Name}:";
        var result = new CodeParser().Parse(language, source);
        Assert.True(!result.HasSyntaxErrors, diagnostic + " Sample has syntax errors.");
        Assert.True(result.Captures.Any(c => c.Name == definitionName && c.CaptureName == definitionCapture),
            diagnostic + $" Missing {definitionCapture} {definitionName}.");
        Assert.True(result.Captures.Any(c => c.Name == secondName && c.CaptureName == secondCapture),
            diagnostic + $" Missing {secondCapture} {secondName}.");
        Assert.True(result.Captures.All(c => source[c.NameRange.Start.Offset..c.NameRange.End.Offset] == c.Name),
            diagnostic + " Name ranges do not identify the symbol text.");

        // The index must return the same definitions and ranges even when error recovery is active.
        var parser = new CodeParser();
        foreach (var input in new[] { source, source + "\r\n<\n" })
        {
            var full = parser.Parse(language, input);
            var definitions = parser.ParseDefinitions(language, input);
            Assert.Equal(full.Captures.Where(c => c.CaptureName.StartsWith("definition.", StringComparison.Ordinal)), definitions);
        }
    }

    [Theory]
    [InlineData(".cs", "public record Item(int Id); public struct Box {} public enum Mode { A } public delegate void Cb();", "definition.record", "Item")]
    [InlineData(".cs", "public readonly record struct Point(int X, int Y);", "definition.record", "Point")]
    [InlineData(".cs", "public struct Box {}", "definition.struct", "Box")]
    [InlineData(".cs", "public enum Mode { A }", "definition.enum", "Mode")]
    [InlineData(".cs", "public delegate void Cb();", "definition.delegate", "Cb")]
    [InlineData(".ts", "export type Id = string; export enum Kind { A }", "definition.type", "Id")]
    [InlineData(".ts", "export enum Kind { A }", "definition.enum", "Kind")]
    [InlineData(".tsx", "export type Props = { x: number }; export enum Theme { Dark }", "definition.type", "Props")]
    [InlineData(".h", "#define LIMIT 32\n", "definition.macro", "LIMIT")]
    [InlineData(".hpp", "namespace ui { using Id = int; }", "definition.namespace", "ui")]
    public void R5_SupplementQueries_CaptureAdditionalDefinitions(string extension, string source, string definitionCapture, string definitionName)
    {
        var language = LanguageRegistry.Default.FindByPath("sample" + extension)!;
        var result = new CodeParser().Parse(language, source);
        Assert.False(result.HasSyntaxErrors);
        Assert.Contains(result.Captures, c => c.Name == definitionName && c.CaptureName == definitionCapture);
    }
}
