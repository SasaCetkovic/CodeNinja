using CodeNinja.CodeIntel;

namespace CodeNinja.Tests.CodeIntel;

public class BashAndRazorQueryTests
{
    [Fact]
    public void BashCapturesBothFunctionFormsAndTheirFullBodies()
    {
        const string body = "run() {\r\n  local x=1\r\n  deploy-app \"$x\"\r\n}";
        const string source = "#!/usr/bin/env bash\r\n# 😀\r\n" + body + "\r\n  function deploy-app { :; }\r\n";
        var captures = Parse("build.bash", source);
        var functions = captures.Where(c => c.CaptureName == "definition.function").ToArray();
        Assert.Equal(["run", "deploy-app"], functions.Select(c => c.Name));
        Assert.Equal(body, source[functions[0].NodeRange.Start.Offset..functions[0].NodeRange.End.Offset]);
        Assert.Equal("function deploy-app { :; }", source[functions[1].NodeRange.Start.Offset..functions[1].NodeRange.End.Offset]);
        Assert.Equal(new SourceLocation(source.LastIndexOf("deploy-app", StringComparison.Ordinal), 6, 11), functions[1].NameRange.Start);
        var call = Assert.Single(captures, c => c.CaptureName == "reference.call" && c.Name == "deploy-app");
        Assert.Equal("deploy-app \"$x\"", source[call.NodeRange.Start.Offset..call.NodeRange.End.Offset]);
    }

    [Fact]
    public void BashIgnoresAssignmentsDynamicCommandsAndFunctionLikeText()
    {
        const string source = """
            # ignored() { :; }
            export runner=build
            cat <<'END'
            not_a_function() { :; }
            END
            "$runner" argument
            """;
        var command = Assert.Single(Parse("script.sh", source));
        Assert.Equal(("reference.call", "cat"), (command.CaptureName, command.Name));
    }

    [Fact]
    public void RazorComponentIncludesMembersEvenWhenParsedAsLocalsButNotMarkupOrMethodLocals()
    {
        const string source = """
            @page "/items/{Id:int}"
            @inject App.IService Service
            <button @onclick="Load">Save</button>
            @code {
                [Parameter] public int Id { get; set; }
                private int count = 0;
                private void Load() { var value = Service.Get(Id); }
                record Item(int Value);
            }
            """;
        var captures = Parse("Items.razor", source);
        Assert.Equal([
            ("definition.page", "/items/{Id:int}"),
            ("definition.property", "Service"),
            ("definition.property", "Id"),
            ("definition.field", "count"),
            ("definition.method", "Load"),
            ("reference.send", "Get"),
            ("definition.record", "Item")
        ], captures.Select(c => (c.CaptureName, c.Name)));
        var method = Assert.Single(captures, c => c.CaptureName == "definition.method");
        Assert.Equal("private void Load() { var value = Service.Get(Id); }", source[method.NodeRange.Start.Offset..method.NodeRange.End.Offset]);
    }

    [Fact]
    public void RazorViewCapturesNamedSectionsAndFunctionsButNotModelOrStatementBlockLocals()
    {
        const string section = "@section Scripts { <p>@Format()</p> }";
        const string source = "@model IndexModel\r\n@{ var title = \"Title\"; }\r\n@* 😀 *@ " + section + "\r\n@functions { public string Format() => Model.Title; }";
        var captures = Parse("Index.cshtml", source);
        Assert.Equal([("definition.section", "Scripts"), ("reference.call", "Format"), ("definition.method", "Format")],
            captures.Select(c => (c.CaptureName, c.Name)));
        var scripts = Assert.Single(captures, c => c.CaptureName == "definition.section");
        Assert.Equal(new SourceLocation(source.IndexOf("Scripts", StringComparison.Ordinal), 2, 18), scripts.NameRange.Start);
        Assert.Equal(section, source[scripts.NodeRange.Start.Offset..scripts.NodeRange.End.Offset]);
    }

    [Theory]
    [InlineData("$\"Hi {Call()}\"")]
    [InlineData("$@\"Hi {Call()}\"")]
    [InlineData("$$\"\"\"Hi {{Call() }}\"\"\"")]
    public void RazorScannerPreservesCallsInsideInterpolatedStrings(string literal)
    {
        var captures = Parse("Greeting.razor", "@code { string Format() => " + literal + "; }");
        Assert.Equal([("definition.method", "Format"), ("reference.call", "Call")], captures.Select(c => (c.CaptureName, c.Name)));
    }

    [Fact]
    public void RazorSkipsBlankRoutesAndMissingNamesDuringErrorRecovery()
    {
        const string source = "@page \"   \"\n@section { <p>Hi</p> }\n@code { public int { get; set; } void Run() {} }";
        var result = new CodeParser().Parse(LanguageRegistry.Default.FindByPath("Page.razor")!, source);
        Assert.True(result.HasSyntaxErrors);
        Assert.Equal("Run", Assert.Single(result.Captures).Name);
    }

    private static IReadOnlyList<TagCapture> Parse(string path, string source)
    {
        var result = new CodeParser().Parse(LanguageRegistry.Default.FindByPath(path)!, source);
        Assert.False(result.HasSyntaxErrors);
        Assert.All(result.Captures, c => Assert.Equal(c.Name, source[c.NameRange.Start.Offset..c.NameRange.End.Offset]));
        return result.Captures.OrderBy(c => c.NameRange.Start.Offset).ToArray();
    }
}
