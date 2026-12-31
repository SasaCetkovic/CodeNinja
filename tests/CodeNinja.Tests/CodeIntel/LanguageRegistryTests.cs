using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using CodeNinja.CodeIntel;
using CodeNinja.Exceptions;

namespace CodeNinja.Tests.CodeIntel;

/// <summary>
/// The managed tree-sitter contract (R5): grammar registration, the shipped tags queries
/// and their pinned provenance, query directives and predicates, and the contract stages of a broken query.
/// </summary>
public class LanguageRegistryTests
{
    [Fact]
    public void CustomRegistrationNeedsOnlyEntryAndEmbeddedQuery()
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
    public void WildcardReferencesDoNotInterfereWithDefinitionPatternsOrPredicates()
    {
        var language = Fixture("Python", "python", "wildcard.scm");
        const string source = "def skip(): pass\ndef keep(): pass\n";
        var parser = new CodeParser();
        var definition = Assert.Single(parser.ParseDefinitions(language, source));
        Assert.Equal("keep", definition.Name);
        var full = parser.Parse(language, source);
        Assert.Contains(full.Captures, c => c.CaptureName == "reference.any" && c.Name == "skip");
        Assert.Equal(definition, Assert.Single(full.Captures, c => c.CaptureName == "definition.function"));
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
        Assert.StartsWith("TreeSitter.Managed 1.0.0 contract failed for Python (grammar python) on ", error.Message);
        Assert.NotNull(error.InnerException);
    }

    [Fact]
    public void SyntaxParseOfAnUnloadableGrammarNamesTheLanguageAndGrammarInOrder()
    {
        var error = Assert.Throws<CodeParserException>(() =>
            new CodeParser().ParseSyntax(Fixture("Fixture language", "no-such-grammar", "missing.scm"), ""));
        Assert.StartsWith("TreeSitter.Managed 1.0.0 contract failed for Fixture language (grammar no-such-grammar) on ", error.Message);
        Assert.Contains("managed grammar loading", error.Message);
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
        // Results remain readable after the tree is disposed and the parser is returned.
        Assert.Equal("outer", source[outer.NameRange.Start.Offset..outer.NameRange.End.Offset]);
    }

    [Theory]
    [InlineData(2047)]
    [InlineData(8191)]
    [InlineData(1048575)]
    public void SupplementaryCharacterAtStringChunkBoundaryKeepsNameAndPredicateRanges(int offset)
    {
        const string key = "😀café";
        var source = "{\r\n" + new string(' ', offset - 4) + "\"" + key + "\": 1}";
        var parser = new CodeParser();
        var language = LanguageRegistry.Default.FindByPath("sample.json")!;
        var result = parser.Parse(language, source);
        Assert.False(result.HasSyntaxErrors);
        var capture = Assert.Single(result.Captures);
        Assert.Equal(key, capture.Name);
        Assert.Equal(new SourceLocation(offset, 1, offset - 3), capture.NameRange.Start);
        Assert.Equal(new SourceLocation(offset + key.Length, 1, offset + key.Length - 3), capture.NameRange.End);
        Assert.Equal(capture, Assert.Single(parser.ParseDefinitions(language, source)));
        var missing = Assert.Single(parser.ParseSyntax(language, source[..^1]));
        Assert.Equal("MISSING", missing.Kind);
        Assert.Equal(new SourceLocation(source.Length - 1, 1, source.Length - 4), missing.Range.Start);
    }

    [Theory]
    [InlineData("Bash", "bash", ".sh .bash .bashrc .bash_profile .bash_login .bash_logout .bash_aliases")]
    [InlineData("C", "c", ".c .h")]
    [InlineData("C++", "cpp", ".cpp .cc .cxx .c++ .hpp .hh .hxx .h++ .ipp .tpp .inl .ixx .cppm")]
    [InlineData("CSS", "css", ".css")]
    [InlineData("HTML", "html", ".html .htm")]
    [InlineData("JSON", "json", ".json")]
    [InlineData("Python", "python", ".py .pyi")]
    [InlineData("Razor", "razor", ".razor .cshtml")]
    [InlineData("Swift", "swift", ".swift")]
    [InlineData("TOML", "toml", ".toml")]
    [InlineData("TypeScript", "typescript", ".ts .mts .cts")]
    public void ExtensionsRouteCaseInsensitivelyToTheSameGrammar(string name, string grammar, string extensions)
    {
        var definition = Assert.Single(LanguageRegistry.Default.Definitions, d => d.GrammarName == grammar);
        Assert.Equal(name, definition.Name);
        Assert.Equal(extensions.Split(' '), definition.Extensions);
        foreach (var extension in definition.Extensions)
        {
            Assert.Same(definition, LanguageRegistry.Default.FindByPath(extension));
            Assert.Same(definition, LanguageRegistry.Default.FindByPath("src/test" + extension.ToUpperInvariant()));
        }
    }

    [Theory]
    [InlineData("script")]
    [InlineData("source.inc")]
    [InlineData("notes.md")]
    [InlineData("test.jsonl")]
    public async Task UnsupportedPathsNeedNoFileOrParser(string path)
    {
        Assert.Null(LanguageRegistry.Default.FindByPath(path));
        Assert.Empty(await new SyntaxChecker().CheckAsync(path));
        Assert.Empty(await new SymbolIndex().ReadFileAsync(path, CancellationToken.None));
    }

    [Fact]
    public void QueryProvenanceAndCompositionMatchPinnedSources()
    {
        var root = RepositoryRoot();
        var project = XDocument.Load(Path.Combine(root, "src/CodeNinja/CodeNinja.csproj"));
        const string bindingVersion = "1.0.0";
        const string bindingCommit = "d34a61e763ffafa550a699750001f70d1dc9b261";
        var queries = Path.Combine(root, "src/CodeNinja/CodeIntel/Queries");
        // TreeSitter.Managed's UPSTREAM.md, plus the two locally generated grammars (Razor and Swift).
        var expected = new Dictionary<string, string>
        {
            ["bash"] = "a06c2e4415e9bc0346c6b86d401879ffb44058f7",
            ["c"] = "b780e47fc780ddc8da13afa35a3f4ed5c157823d",
            ["c-sharp"] = "e3971fcb53bf5573a7e0d4ff6db46d2a77a4bf71",
            ["cpp"] = "c009222808634c1014f82438d4883753516a2c24",
            ["css"] = "dda5cfc5722c429eaba1c910ca32c2c0c5bb1a3f",
            ["go"] = "2346a3ab1bb3857b48b29d779a1ef9799a248cd7",
            ["html"] = "73a3947324f6efddf9e17c0ea58d454843590cc0",
            ["javascript"] = "58404d8cf191d69f2674a8fd507bd5776f46cb11",
            ["json"] = "254c42a6476413b776221e03982ac8ae159eeb72",
            ["python"] = "26855eabccb19c6abf499fbc5b8dc7cc9ab8bc64",
            ["razor"] = "fe46ce5ea7d844e53d59bc96f2175d33691c61c5",
            ["rust"] = "77a3747266f4d621d0757825e6b11edcbf991ca5",
            ["swift"] = "db675450dcc1478ee128c96ecc61c13272431aab",
            ["toml"] = "64b56832c2cffe41758f28e05c756a3a98d16f41",
            ["typescript"] = "75b3874edb2dc714fb1fd77a32013d0f8699989f"
        };

        // TSX is packaged separately but shares the TypeScript repository and its query.
        var grammars = expected.Keys.Append("tsx");
        Assert.Equal(grammars.Order(), LanguageRegistry.Default.Definitions.Select(d => d.GrammarName).Order());
        var packages = project.Descendants("PackageReference")
            .Where(p => ((string?)p.Attribute("Include"))?.StartsWith("TreeSitter.", StringComparison.OrdinalIgnoreCase) == true)
            .ToDictionary(p => p.Attribute("Include")!.Value.ToLowerInvariant(), p => (string?)p.Attribute("Version"));
        var expectedPackages = grammars.Where(name => name is not ("razor" or "swift"))
            .Select(name => "treesitter.managed.grammars." + name.Replace("-", "")).Append("treesitter.managed");
        Assert.Equal(expectedPackages.Order(), packages.Keys.Order());
        Assert.All(packages.Values, version => Assert.Equal(bindingVersion, version));

        var generated = XDocument.Load(Path.Combine(root, "src/CodeNinja.Grammars/CodeNinja.Grammars.csproj"));
        Assert.Equal(bindingVersion, Assert.Single(generated.Descendants("GeneratorVersion")).Value);
        var generator = Assert.Single(generated.Descendants("PackageDownload"));
        Assert.Equal("TreeSitter.Managed.Generator", (string?)generator.Attribute("Include"));
        Assert.Equal("[$(GeneratorVersion)]", (string?)generator.Attribute("Version"));
        var runtime = Assert.Single(generated.Descendants("PackageReference"));
        Assert.Equal("TreeSitter.Managed", (string?)runtime.Attribute("Include"));
        Assert.Equal(bindingVersion, (string?)runtime.Attribute("Version"));
        var inputs = generated.Descendants("Grammar").ToDictionary(g => g.Attribute("Include")!.Value.ToLowerInvariant());
        Assert.Equal(["razor", "swift"], inputs.Keys.Order());
        foreach (var (name, input) in inputs)
        {
            Assert.EndsWith("/" + expected[name], (string?)input.Attribute("Source"));
            Assert.Matches("^[a-f0-9]{64}$", (string?)input.Attribute("Sha256"));
        }

        var licenses = Path.Combine(root, "src/CodeNinja/CodeIntel/GrammarLicenses");
        using var ledger = JsonDocument.Parse(File.ReadAllText(Path.Combine(licenses, "provenance.json")));
        var notices = ledger.RootElement.EnumerateArray().ToDictionary(n => n.GetProperty("name").GetString()!);
        var pins = expected.ToDictionary(pair => "tree-sitter-" + pair.Key, pair => pair.Value);
        pins.Add("binding", bindingCommit);
        pins.Add("icu", bindingCommit);
        pins.Add("tree-sitter", "3fb7be49145acfb07e33b61ed5689e2b6771b2e9");
        Assert.Equal(pins.Keys.Order(), notices.Keys.Order());
        foreach (var (name, commit) in pins)
        {
            var notice = notices[name];
            Assert.Equal(commit, notice.GetProperty("commit").GetString());
            Assert.Contains($"/{commit}/", notice.GetProperty("url").GetString()!);
            Assert.Equal(name + "-LICENSE.txt", notice.GetProperty("licenseFile").GetString());
            Assert.Contains("Permission is hereby granted", File.ReadAllText(Path.Combine(licenses, name + "-LICENSE.txt")));
        }

        Assert.Equal(expected.Keys.Order(), Directory.EnumerateDirectories(queries).Select(Path.GetFileName).Order());
        foreach (var (name, commit) in expected)
        {
            using var provenance = JsonDocument.Parse(File.ReadAllText(Path.Combine(queries, name, "provenance.json")));
            Assert.Equal(bindingVersion, provenance.RootElement.GetProperty("bindingVersion").GetString());
            Assert.Equal(bindingCommit, provenance.RootElement.GetProperty("bindingCommit").GetString());
            var sources = provenance.RootElement.GetProperty("sources").EnumerateArray().ToList();
            Assert.Equal(name == "typescript" ? 2 : 1, sources.Count);
            Assert.Equal(commit, sources.Last().GetProperty("grammarCommit").GetString());
            var bytes = File.ReadAllBytes(Path.Combine(queries, name, "tags.scm"));
            var offset = 0;
            foreach (var item in sources)
            {
                Assert.Equal("MIT", item.GetProperty("license").GetString());
                if (name is "bash" or "css" or "html" or "json" or "razor" or "swift" or "toml")
                {
                    Assert.Equal("CodeNinja", item.GetProperty("origin").GetString());
                    Assert.StartsWith("; CodeNinja-authored", Encoding.UTF8.GetString(bytes));
                }
                else
                {
                    Assert.Contains(item.GetProperty("grammarCommit").GetString()!, item.GetProperty("url").GetString()!);
                    Assert.Contains("Permission is hereby granted", File.ReadAllText(Path.Combine(queries, name, item.GetProperty("licenseFile").GetString()!)));
                }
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
        foreach (var language in LanguageRegistry.Default.Definitions)
        {
            var family = language.GrammarName == "tsx" ? "typescript" : language.GrammarName;
            var tags = File.ReadAllBytes(Path.Combine(queries, family, "tags.scm"));
            if (family is "c-sharp" or "typescript" or "c" or "cpp")
                tags = [.. tags, (byte)'\n', .. File.ReadAllBytes(Path.Combine(queries, family, "supplement.scm"))];
            Assert.Equal(tags, Encoding.UTF8.GetBytes(language.LoadTagsQuery()));
        }
        using var tsProvenance = JsonDocument.Parse(File.ReadAllText(Path.Combine(queries, "typescript/provenance.json")));
        var jsComponent = tsProvenance.RootElement.GetProperty("sources")[0];
        Assert.Equal(js.Length, jsComponent.GetProperty("byteLength").GetInt32());
        Assert.Equal(expected["javascript"], jsComponent.GetProperty("grammarCommit").GetString());
        Assert.Equal(js, ts[..js.Length]);
        Assert.Equal((byte)'\n', ts[js.Length]);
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
