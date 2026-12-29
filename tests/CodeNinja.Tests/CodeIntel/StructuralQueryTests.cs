using CodeNinja.CodeIntel;

namespace CodeNinja.Tests.CodeIntel;

public sealed class StructuralQueryTests
{
    [Fact]
    public void HtmlUsesIdsAndPlainHeadingsWithWholeElementRanges()
    {
        const string heading = "<H2 title=\"😀\" ID='intro'>Getting started</H2>";
        const string image = "<img id=logo />";
        const string source = "<main>\r\n  " + heading + "\r\n  " + image + "\r\n  <p data-id='fake' class='body'>Text</p>\r\n</main>";

        var tags = AssertDefinitions("page.html", source,
            ("definition.id", "intro", heading),
            ("definition.heading", "Getting started", heading),
            ("definition.id", "logo", image));

        Assert.Equal(new SourceLocation(29, 1, 21), tags[0].NameRange.Start);
        Assert.Equal(new SourceLocation(51, 1, 43), tags[1].NameRange.End);
    }

    [Fact]
    public void HtmlVoidIdsEndAtTheTagBeforeIndentationOrText()
    {
        const string source = """
            <form id="signup">
              <img id="pic" src="a.png">
              <input id="email" type="email">
              <BR ID=break>
              More text
            </form>
            """;
        var tags = AssertDefinitions("form.html", source,
            ("definition.id", "signup", source),
            ("definition.id", "pic", "<img id=\"pic\" src=\"a.png\">"),
            ("definition.id", "email", "<input id=\"email\" type=\"email\">"),
            ("definition.id", "break", "<BR ID=break>"));

        var symbols = SymbolIndex.ProjectDefinitions("form.html", tags);
        Assert.Equal([("signup", 1, 6), ("pic", 2, 2), ("email", 3, 3), ("break", 4, 4)], symbols.Select(s => (s.Name, s.StartLine, s.EndLine)));
    }

    [Fact]
    public void HtmlKeepsBodiesOfScriptStyleAndImplicitlyClosedListItems()
    {
        const string script = "<script id=logic>\n  init();\n</script>";
        const string style = "<style id=theme>\n  li { color: red; }\n</style>";
        const string item = "<li id=first>First <b>item</b>";
        const string source = script + "\n" + style + "\n<ul>" + item + "<li>Second</ul>";

        AssertDefinitions("page.html", source,
            ("definition.id", "logic", script),
            ("definition.id", "theme", style),
            ("definition.id", "first", item));
    }

    [Fact]
    public void CssKeepsEachSelectorIntactAndNamesAnimationsNotDeclarationsOrSteps()
    {
        const string rule = ".card, /* alternate */\n    #menu > .item:hover { --tone: red; color: var(--tone); }";
        const string animation = "@keyframes pulse { from { opacity: 0; } to { opacity: 1; } }";
        const string source = "@media screen {\n  " + rule + "\n}\n" + animation;

        var tags = AssertDefinitions("theme.css", source,
            ("definition.selector", ".card", rule),
            ("definition.selector", "#menu > .item:hover", rule),
            ("definition.keyframes", "pulse", animation));

        Assert.Equal(1, tags[1].NodeRange.Start.Line);
        Assert.Equal(2, tags[1].NameRange.Start.Line);
    }

    [Fact]
    public void JsonNamesOnlyRootKeysAndSpansEachEntirePair()
    {
        const string scripts = "\"scripts\": {\n    \"start\": \"node main.js\"\n  }";
        const string items = "\"items\": [{\"id\": 1}, {\"id\": 2}]";
        const string source = "{\n  " + scripts + ",\n  " + items + "\n}";

        var tags = AssertDefinitions("package.json", source,
            ("definition.key", "scripts", scripts),
            ("definition.key", "items", items));

        Assert.Equal(3, tags[0].NodeRange.End.Line);
    }

    [Theory]
    [InlineData("page.html", "<h2>Before <em>bold</em> after</h2><h3>One &amp; two</h3><div id=' '></div>")]
    [InlineData("page.html", "<h1>Two\nlines</h1><p id='two words'>Text</p>")]
    [InlineData("theme.css", ".card\n  .detail { color: red; }")]
    [InlineData("items.json", "[{\"id\": 1}, {\"id\": 2}]")]
    [InlineData("keys.json", "{\"\": 1, \" \": 2, \"part\\\"two\": 3}")]
    public void OmitsFragmentsAndNonNavigableNames(string path, string source)
    {
        AssertDefinitions(path, source);
    }

    private static TagCapture[] AssertDefinitions(string path, string source, params (string Kind, string Name, string Node)[] expected)
    {
        var result = new CodeParser().Parse(LanguageRegistry.Default.FindByPath(path)!, source);
        Assert.False(result.HasSyntaxErrors);
        var tags = result.Captures.OrderBy(c => c.NameRange.Start.Offset).ToArray();
        Assert.Equal(expected, tags.Select(c => (c.CaptureName, c.Name, source[c.NodeRange.Start.Offset..c.NodeRange.End.Offset])));
        Assert.All(tags, c => Assert.Equal(c.Name, source[c.NameRange.Start.Offset..c.NameRange.End.Offset]));
        return tags;
    }
}
