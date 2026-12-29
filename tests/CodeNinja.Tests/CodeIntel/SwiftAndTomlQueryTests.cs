using CodeNinja.CodeIntel;

namespace CodeNinja.Tests.CodeIntel;

public class SwiftAndTomlQueryTests
{
    [RegisteredLanguageFact(".swift")]
    public void SwiftCapturesTypesAndMembersButNotImportsLocalsOrParameterNames()
    {
        const string source = """
            import Foundation
            // class Ignored {}
            typealias Size = Int
            protocol Named {
                associatedtype Item
                var label: String { get }
                func read(_ item: Item) -> Item
            }
            public struct Box {
                let title = "func fake() {}"
                var count: Size = 0
                func read(_ input: Size) -> Size {
                    let local = input
                    return local
                }
            }
            extension Box { func reset() {} }
            enum State { case ready }
            func helper() {}

            """;
        var result = new CodeParser().Parse(LanguageRegistry.Default.FindByPath("main.swift")!, source);
        Assert.False(result.HasSyntaxErrors);
        Assert.Equal(new[]
        {
            ("definition.type", "Size"),
            ("definition.protocol", "Named"),
            ("definition.type", "Item"),
            ("definition.property", "label"),
            ("definition.method", "read"),
            ("definition.struct", "Box"),
            ("definition.property", "title"),
            ("definition.property", "count"),
            ("definition.method", "read"),
            ("definition.method", "reset"),
            ("definition.enum", "State"),
            ("definition.case", "ready"),
            ("definition.function", "helper")
        }, result.Captures.OrderBy(c => c.NameRange.Start.Offset).Select(c => (c.CaptureName, c.Name)));
    }

    [RegisteredLanguageFact(".swift")]
    public void SwiftClassAndMethodRangesIncludeBodiesAndUseUtf16Offsets()
    {
        const string source = "// 😀\r\nclass Box {\r\n    func Target() {\r\n    }\r\n}\r\n";
        var result = new CodeParser().Parse(LanguageRegistry.Default.FindByPath("main.swift")!, source);
        Assert.False(result.HasSyntaxErrors);
        var type = Assert.Single(result.Captures, c => c.CaptureName == "definition.class");
        Assert.Equal(new SourceRange(new(13, 1, 6), new(16, 1, 9)), type.NameRange);
        Assert.Equal("class Box {\r\n    func Target() {\r\n    }\r\n}", source[type.NodeRange.Start.Offset..type.NodeRange.End.Offset]);
        var method = Assert.Single(result.Captures, c => c.CaptureName == "definition.method");
        Assert.Equal(new SourceRange(new(29, 2, 9), new(35, 2, 15)), method.NameRange);
        Assert.Equal("func Target() {\r\n    }", source[method.NodeRange.Start.Offset..method.NodeRange.End.Offset]);
    }

    [RegisteredLanguageFact(".swift")]
    public void SwiftErrorRecoveryDoesNotTagConformanceOrMissingNameAsDefinitions()
    {
        // This grammar treats the class name and colon as an ERROR in a conformance clause.
        const string source = "class Box: Runnable { func run() {} }\nfunc () {}\n";
        var result = new CodeParser().Parse(LanguageRegistry.Default.FindByPath("main.swift")!, source);
        Assert.True(result.HasSyntaxErrors);
        Assert.Equal(new[] { ("definition.class", "Box"), ("definition.method", "run") },
            result.Captures.OrderBy(c => c.NameRange.Start.Offset).Select(c => (c.CaptureName, c.Name)));
    }

    [RegisteredLanguageFact(".toml")]
    public void TomlCapturesWholeKeysAndRepeatedTablesButNotCommentsOrValues()
    {
        const string source = """
            # [ignored]
            title = "fake = 1"
            [servers."us.east"]
            'bind address' = "localhost"
            ports.tcp = [80, 443]
            [[clients]]
            name = "[not.a.table]"
            [[clients]]
            options = { secure = true }
            """;
        var result = new CodeParser().Parse(LanguageRegistry.Default.FindByPath("config.toml")!, source);
        Assert.False(result.HasSyntaxErrors);
        Assert.Equal(new[]
        {
            ("definition.key", "title"),
            ("definition.table", "servers.\"us.east\""),
            ("definition.key", "'bind address'"),
            ("definition.key", "ports.tcp"),
            ("definition.table", "clients"),
            ("definition.key", "name"),
            ("definition.table", "clients"),
            ("definition.key", "options"),
            ("definition.key", "secure")
        }, result.Captures.OrderBy(c => c.NameRange.Start.Offset).Select(c => (c.CaptureName, c.Name)));
    }

    [RegisteredLanguageFact(".toml")]
    public void TomlTableSpansItsBodyAndPairHasUtf16NameRange()
    {
        const string source = "# 😀\r\n[server]\r\n\"😀\".port = 8080";
        var result = new CodeParser().Parse(LanguageRegistry.Default.FindByPath("config.toml")!, source);
        Assert.False(result.HasSyntaxErrors);
        var table = Assert.Single(result.Captures, c => c.CaptureName == "definition.table");
        Assert.Equal(new SourceRange(new(7, 1, 1), new(13, 1, 7)), table.NameRange);
        Assert.Equal("[server]\r\n\"😀\".port = 8080", source[table.NodeRange.Start.Offset..table.NodeRange.End.Offset]);
        var key = Assert.Single(result.Captures, c => c.CaptureName == "definition.key");
        Assert.Equal("\"😀\".port", key.Name);
        Assert.Equal(new SourceRange(new(16, 2, 0), new(25, 2, 9)), key.NameRange);
        Assert.Equal("\"😀\".port = 8080", source[key.NodeRange.Start.Offset..key.NodeRange.End.Offset]);
    }
}

public sealed class RegisteredLanguageFactAttribute : FactAttribute
{
    public RegisteredLanguageFactAttribute(string extension)
    {
        if (LanguageRegistry.Default.FindByPath("sample" + extension) is null)
        {
            Skip = $"No grammar registered for {extension}.";
        }
    }
}
