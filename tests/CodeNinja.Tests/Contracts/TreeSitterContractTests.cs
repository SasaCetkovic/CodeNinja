using CodeNinja.CodeIntel;

namespace CodeNinja.Tests.Contracts;

/// <summary>R5: pinned grammar loads, parses, and executes its matching tags query on every target platform.</summary>
public class TreeSitterContractTests
{
    [Theory]
    [InlineData(".cs", "class Widget { void Run() { this.Run(); } }", "definition.class", "Widget", "reference.send", "Run")]
    [InlineData(".go", "package main\nfunc helper() {}\nfunc main() { helper() }", "definition.function", "helper", "reference.call", "helper")]
    [InlineData(".py", "def helper():\n    pass\nhelper()\n", "definition.function", "helper", "reference.call", "helper")]
    [InlineData(".rs", "fn helper() {} fn main() { helper(); }", "definition.function", "helper", "reference.call", "helper")]
    [InlineData(".ts", "interface Widget { run(): void; } function helper() {} helper();", "definition.interface", "Widget", "reference.call", "helper")]
    [InlineData(".tsx", "interface Widget { run(): void; } function helper() { return <div/>; } helper();", "definition.interface", "Widget", "reference.call", "helper")]
    [InlineData(".js", "/** docs */ function helper() {} helper();", "definition.function", "helper", "reference.call", "helper")]
    [InlineData(".jsx", "function helper() { return <div/>; } helper();", "definition.function", "helper", "reference.call", "helper")]
    public void R5_AllSupportedGrammars_ParseAndExecuteMeaningfulTags(string extension, string source,
        string definitionCapture, string definitionName, string referenceCapture, string referenceName)
    {
        var language = LanguageRegistry.Default.FindByExtension(extension)!;
        var diagnostic = CodeParserException.DescribeFailure(language, "contract verification", "grammar/query assumption failed");
        var result = new CodeParser().Parse(language, source);
        Assert.True(!result.HasSyntaxErrors, diagnostic + " Sample has syntax errors.");
        Assert.True(result.Captures.Any(c => c.Name == definitionName && c.CaptureName == definitionCapture),
            diagnostic + $" Missing {definitionCapture} {definitionName}.");
        Assert.True(result.Captures.Any(c => c.Name == referenceName && c.CaptureName == referenceCapture),
            diagnostic + $" Missing {referenceCapture} {referenceName}.");
        Assert.True(result.Captures.All(c => source[c.NameRange.Start.Offset..c.NameRange.End.Offset] == c.Name),
            diagnostic + " Name ranges do not identify the symbol text.");
    }

    [Fact]
    public void R5_FailureDiagnosticNamesLanguagePlatformAssumptionAndFallback()
    {
        var language = new LanguageDefinition("Broken", "does-not-exist", [".broken"],
            "CodeNinja.Tests.CodeIntel.Fixtures.c-tags.scm", typeof(TreeSitterContractTests).Assembly);
        var error = Assert.Throws<CodeParserException>(() => new CodeParser().Parse(language, ""));
        Assert.Contains("R5", error.Message);
        Assert.Contains("Broken", error.Message);
        Assert.Contains(System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier, error.Message);
        Assert.Contains("native grammar loading", error.Message);
        Assert.Contains("build natives from the binding repository", error.Message);
        Assert.Contains("or fork it", error.Message);
    }
}
