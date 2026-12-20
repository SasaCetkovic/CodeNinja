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
        var language = LanguageRegistry.Default.FindByPath("sample" + extension)!;
        var diagnostic = $"{language.Name}:";
        var result = new CodeParser().Parse(language, source);
        Assert.True(!result.HasSyntaxErrors, diagnostic + " Sample has syntax errors.");
        Assert.True(result.Captures.Any(c => c.Name == definitionName && c.CaptureName == definitionCapture),
            diagnostic + $" Missing {definitionCapture} {definitionName}.");
        Assert.True(result.Captures.Any(c => c.Name == referenceName && c.CaptureName == referenceCapture),
            diagnostic + $" Missing {referenceCapture} {referenceName}.");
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
    public void R5_SupplementQueries_CaptureAdditionalTypeDefinitions(string extension, string source,
        string definitionCapture, string definitionName)
    {
        var language = LanguageRegistry.Default.FindByPath("sample" + extension)!;
        var result = new CodeParser().Parse(language, source);
        Assert.False(result.HasSyntaxErrors);
        Assert.Contains(result.Captures, c => c.Name == definitionName && c.CaptureName == definitionCapture);
    }
}
