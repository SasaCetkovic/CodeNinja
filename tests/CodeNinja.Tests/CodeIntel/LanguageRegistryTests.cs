using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using CodeNinja.CodeIntel;
using CodeNinja.Exceptions;

namespace CodeNinja.Tests.CodeIntel;

/// <summary>
/// The native tree-sitter contract per runtime identifier (R5): data-only language registration, the shipped tags queries
/// and their pinned provenance, query directives and predicates, and the contract stages of a broken query.
/// </summary>
public class LanguageRegistryTests
{
    [Fact]
    public void SeventhLanguageNeedsOnlyEntryAndEmbeddedQuery()
    {
        var c = Fixture("C", "c", "c-tags.scm", ".c");
        var result = new CodeParser().Parse(c, "int helper() { return 1; } int main() { return helper(); }");
        Assert.False(result.HasSyntaxErrors);
        Assert.Contains(result.Captures, c => c.Name == "helper" && c.CaptureName == "definition.function");
        Assert.Contains(result.Captures, c => c.Name == "helper" && c.CaptureName == "reference.call");
    }

    [Theory]
    [InlineData(".ts")]
    [InlineData(".tsx")]
    public void TypeScriptConstructorsHaveOneIdenticalReferenceAndKeepDifferentCaptureKinds(string extension)
    {
        const string source = "class Widget {} const value = new Widget();";
        var result = new CodeParser().Parse(LanguageRegistry.Default.FindByPath("sample" + extension)!, source);
        Assert.False(result.HasSyntaxErrors);
        Assert.Single(result.Captures, c => c.Name == "Widget" && c.CaptureName == "reference.class");
        Assert.Single(result.Captures, c => c.Name == "Widget" && c.CaptureName == "definition.class");
        Assert.Equal(result.Captures.Count, result.Captures.Distinct().Count());
    }

    [Theory]
    [InlineData(".js")]
    [InlineData(".ts")]
    [InlineData(".tsx")]
    public void MemberCallPairsSiblingNameWithArgumentsCapture(string extension)
    {
        const string source = "service.run(value);";
        var result = new CodeParser().Parse(LanguageRegistry.Default.FindByPath("sample" + extension)!, source);
        Assert.False(result.HasSyntaxErrors);
        var capture = Assert.Single(result.Captures, c => c.CaptureName == "reference.call");
        Assert.Equal("run", capture.Name);
        Assert.Equal("run", source[capture.NameRange.Start.Offset..capture.NameRange.End.Offset]);
        Assert.Equal("(value)", source[capture.NodeRange.Start.Offset..capture.NodeRange.End.Offset]);
        Assert.Equal(8, capture.NameRange.Start.Offset);
        Assert.Equal(11, capture.NameRange.End.Offset);
        Assert.Equal(11, capture.NodeRange.Start.Offset);
        Assert.Equal(18, capture.NodeRange.End.Offset);
    }

    [Fact]
    public void UnknownDirectivesPreserveCapturesAndBuiltInPredicatesStillFilter()
    {
        var result = new CodeParser().Parse(Fixture("Python directives", "python", "directives.scm"), "def helper():\n    pass\n");
        Assert.Contains(result.Captures, c => c.Name == "helper" && c.CaptureName == "definition.function");
        var js = new CodeParser().Parse(LanguageRegistry.Default.FindByPath("sample.js")!,
            "class Widget { constructor() {} run() {} } require('x'); helper();");
        Assert.DoesNotContain(js.Captures, c => c.CaptureName == "definition.method" && c.Name == "constructor");
        Assert.DoesNotContain(js.Captures, c => c.CaptureName == "reference.call" && c.Name == "require");
        Assert.Contains(js.Captures, c => c.CaptureName == "reference.call" && c.Name == "helper");
    }

    [Fact]
    public void MalformedSourceReportsSyntaxErrorsWithoutContractFault()
    {
        var result = new CodeParser().Parse(LanguageRegistry.Default.FindByPath("sample.py")!, "def broken(:\n");
        Assert.True(result.HasSyntaxErrors);
    }

    [Theory]
    [InlineData("missing.scm", "embedded query loading")]
    [InlineData("invalid.scm", "tags query compilation")]
    public void InvalidResourcesAndQueriesHaveDistinctContractStages(string resource, string stage)
    {
        var error = Assert.Throws<CodeParserException>(() => new CodeParser().Parse(Fixture("Python", "python", resource), ""));
        Assert.Contains(stage, error.Message);
        Assert.StartsWith("TreeSitter.DotNet 1.3.0 contract failed for Python (grammar python) on ", error.Message);
        Assert.NotNull(error.InnerException);
    }

    [Fact]
    public void SyntaxParseOfAnUnloadableGrammarNamesTheLanguageAndGrammarInOrder()
    {
        var error = Assert.Throws<CodeParserException>(() =>
            new CodeParser().ParseSyntax(Fixture("Fixture language", "no-such-grammar", "missing.scm"), ""));
        Assert.StartsWith("TreeSitter.DotNet 1.3.0 contract failed for Fixture language (grammar no-such-grammar) on ", error.Message);
        Assert.Contains("native grammar loading", error.Message);
    }

    [Fact]
    public void MatchesKeepNamesPairedAndLocationsUseUtf16Units()
    {
        const string source = "# 😀\r\ndef outer():\r\n    def inner():\r\n        pass\r\n    inner()\r\nouter()\r\n";
        var result = new CodeParser().Parse(LanguageRegistry.Default.FindByPath("sample.py")!, source);
        var inner = Assert.Single(result.Captures, c => c.Name == "inner" && c.CaptureName == "definition.function");
        Assert.Equal(source.IndexOf("inner", StringComparison.Ordinal), inner.NameRange.Start.Offset);
        Assert.Equal(2, inner.NameRange.Start.Line);
        Assert.Equal(8, inner.NameRange.Start.Column);
        Assert.StartsWith("def inner", source[inner.NodeRange.Start.Offset..inner.NodeRange.End.Offset]);
        var outer = Assert.Single(result.Captures, c => c.Name == "outer" && c.CaptureName == "definition.function");
        Assert.Equal(1, outer.NameRange.Start.Line);
        Assert.Equal(4, outer.NameRange.Start.Column);
        // Results remain readable after all native resources have been disposed.
        Assert.Equal("outer", source[outer.NameRange.Start.Offset..outer.NameRange.End.Offset]);
    }

    [Fact]
    public void VendoredProvenanceAndTypeScriptCompositionMatchPinnedSources()
    {
        var root = RepositoryRoot();
        var project = XDocument.Load(Path.Combine(root, "src/CodeNinja/CodeNinja.csproj"));
        var binding = Assert.Single(project.Descendants("PackageReference"),
            p => (string?)p.Attribute("Include") == "TreeSitter.DotNet");
        var bindingVersion = (string?)binding.Attribute("Version");
        Assert.False(string.IsNullOrWhiteSpace(bindingVersion));
        var queries = Path.Combine(root, "src/CodeNinja/CodeIntel/Queries");
        var expected = new Dictionary<string, string>
        {
            ["c-sharp"] = "f05a2ca99d329de2e6c32f26a21c6169b2bfcbb7",
            ["go"] = "2346a3ab1bb3857b48b29d779a1ef9799a248cd7",
            ["python"] = "26855eabccb19c6abf499fbc5b8dc7cc9ab8bc64",
            ["rust"] = "261b20226c04ef601adbdf185a800512a5f66291",
            ["typescript"] = "75b3874edb2dc714fb1fd77a32013d0f8699989f",
            ["javascript"] = "58404d8cf191d69f2674a8fd507bd5776f46cb11"
        };
        foreach (var (name, commit) in expected)
        {
            using var provenance = JsonDocument.Parse(File.ReadAllText(Path.Combine(queries, name, "provenance.json")));
            Assert.Equal("1.3.0", provenance.RootElement.GetProperty("bindingVersion").GetString());
            Assert.Equal(bindingVersion, provenance.RootElement.GetProperty("bindingVersion").GetString());
            Assert.Equal("8cae484bc033dac6e492ed15166877f3d784850f", provenance.RootElement.GetProperty("bindingCommit").GetString());
            var sources = provenance.RootElement.GetProperty("sources").EnumerateArray().ToList();
            Assert.Equal(name == "typescript" ? 2 : 1, sources.Count);
            Assert.Equal(commit, sources.Last().GetProperty("grammarCommit").GetString());
            var bytes = File.ReadAllBytes(Path.Combine(queries, name, "tags.scm"));
            var offset = 0;
            foreach (var item in sources)
            {
                Assert.Equal("MIT", item.GetProperty("license").GetString());
                Assert.Contains(item.GetProperty("grammarCommit").GetString()!, item.GetProperty("url").GetString()!);
                Assert.Contains("Permission is hereby granted", File.ReadAllText(Path.Combine(queries, name, item.GetProperty("licenseFile").GetString()!)));
                var length = item.GetProperty("byteLength").GetInt32();
                Assert.Equal(item.GetProperty("sha256").GetString(),
                    Convert.ToHexStringLower(SHA256.HashData(bytes.AsSpan(offset, length))));
                offset += length;
                if (offset < bytes.Length && item.Equals(sources[0]) && sources.Count > 1)
                {
                    Assert.Equal((byte)'\n', bytes[offset]);
                    offset++;
                }
            }
            Assert.Equal(bytes.Length, offset);
        }
        var js = File.ReadAllBytes(Path.Combine(queries, "javascript/tags.scm"));
        var ts = File.ReadAllBytes(Path.Combine(queries, "typescript/tags.scm"));
        var tsSupplement = File.ReadAllBytes(Path.Combine(queries, "typescript/supplement.scm"));
        var cs = File.ReadAllBytes(Path.Combine(queries, "c-sharp/tags.scm"));
        var csSupplement = File.ReadAllBytes(Path.Combine(queries, "c-sharp/supplement.scm"));
        using var tsProvenance = JsonDocument.Parse(File.ReadAllText(Path.Combine(queries, "typescript/provenance.json")));
        var jsComponent = tsProvenance.RootElement.GetProperty("sources")[0];
        Assert.Equal(js.Length, jsComponent.GetProperty("byteLength").GetInt32());
        Assert.Equal(expected["javascript"], jsComponent.GetProperty("grammarCommit").GetString());
        Assert.Equal(js, ts[..js.Length]);
        Assert.Equal((byte)'\n', ts[js.Length]);
        byte[] expectedTs = [.. ts, (byte)'\n', .. tsSupplement];
        byte[] expectedCs = [.. cs, (byte)'\n', .. csSupplement];
        Assert.Equal(expectedTs, Encoding.UTF8.GetBytes(LanguageRegistry.Default.FindByPath("sample.ts")!.LoadTagsQuery()));
        Assert.Equal(expectedTs, Encoding.UTF8.GetBytes(LanguageRegistry.Default.FindByPath("sample.tsx")!.LoadTagsQuery()));
        Assert.Equal(expectedCs, Encoding.UTF8.GetBytes(LanguageRegistry.Default.FindByPath("sample.cs")!.LoadTagsQuery()));
    }

    private static LanguageDefinition Fixture(string name, string grammar, string resource, string extension = ".fixture") =>
        new(name, grammar, [extension], "CodeNinja.Tests.CodeIntel.Fixtures." + resource, typeof(LanguageRegistryTests).Assembly);

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "CodeNinja.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
