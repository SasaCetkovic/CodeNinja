using CodeNinja.CodeIntel;

namespace CodeNinja.Tests.Contracts;

/// <summary>R5: pinned grammar loads, parses, and executes its matching tags query on every target platform.</summary>
public class TreeSitterContractTests
{
    public static IEnumerable<object[]> DataAndPlatformSamples()
    {
        yield return [".json", "{\"theme\": {\"color\": \"red\"}, \"items\": []}", "definition.key", "theme", "definition.key", "items"];
        if (OperatingSystem.IsWindows() || LanguageRegistry.Default.FindByPath("sample.toml") != null)
            yield return [".toml", "[server]\nport = 80\n", "definition.table", "server", "definition.key", "port"];
        if (LanguageRegistry.Default.FindByPath("sample.swift") != null)
            yield return [".swift", "class Box { func run() {} }\n", "definition.class", "Box", "definition.method", "run"];
    }

    [Theory]
    [InlineData("swift")]
    [InlineData("toml")]
    public void R5_RegistersOnlyAvailableGrammars(string grammar)
    {
        var definition = LanguageRegistry.Default.FindByPath("sample." + grammar);
        if (grammar == "toml" && OperatingSystem.IsWindows())
        {
            Assert.NotNull(definition);
            Assert.Equal(grammar, definition.GrammarName);
            Assert.Null(definition.NativeLibraryPath);
            return;
        }

        var path = LanguageRegistry.OptionalGrammarPath(grammar);
        if (definition == null)
        {
            // A present file is not proof of compatibility (notably the ABI 10 Swift parser).
            if (File.Exists(path))
            {
                var candidate = new LanguageDefinition(grammar, grammar, ["." + grammar], $"CodeNinja.CodeIntel.Queries.{grammar}.tags.scm") { NativeLibraryPath = path };
                Assert.Throws<CodeNinja.Exceptions.CodeParserException>(() => new CodeParser().Parse(candidate, string.Empty));
            }
            return;
        }

        Assert.Equal(grammar, definition.GrammarName);
        Assert.Equal(path, definition.NativeLibraryPath);
        Assert.True(File.Exists(path));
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
    [MemberData(nameof(DataAndPlatformSamples))]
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
