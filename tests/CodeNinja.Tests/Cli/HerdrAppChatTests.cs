using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Cli;
using CodeNinja.Utilities;

namespace CodeNinja.Tests.Cli;

// The window and the pinned Core are separate observers. Neither a real socket nor
// a process, user config or desktop is needed to exercise their disagreement.
public sealed class HerdrAppChatTests
{
    private sealed class Fixture
    {
        public JsonNode Window { get; } = JsonNode.Parse("""
            {"spaces":[
              {"id":"work/sp","machine":"work","tabs":[{"id":"work/tb","terminals":[{"terminal":"work/t7","pane":"work/p7"}]}]},
              {"id":"sp","machine":null,"tabs":[{"id":"tb","terminals":[{"terminal":"t5","pane":"p5"},{"terminal":"t7","pane":"p7"}]},
                                                {"id":"other","terminals":[]}]}]}
            """)!;
        public JsonNode Document { get; } = JsonNode.Parse("""
            {"version":3,"value":{"spaces":[{"id":"sp","tabs":[
              {"id":"tb","root":{"id":"tb","type":"row","children":[
                {"id":"p5","type":"block","content":{"terminal":"t5"}},
                {"id":"column","type":"column","children":[
                  {"id":"p7","type":"block","content":{"terminal":"t7"}},
                  {"id":"mod","type":"block","content":{"mod":"codeninja","props":{"chatFor":"t5"}}}]}]}},
              {"id":"other","root":{"id":"p6","type":"block","content":{"mod":"codeninja"}}}]}]}}
            """)!;
        public JsonNode Space => Document["value"]!["spaces"]![0]!;
        public JsonNode Tab => Space["tabs"]![0]!;
        public JsonArray Column => Tab["root"]!["children"]![1]!["children"]!.AsArray();
        public JsonNode Listed => Window["spaces"]![1]!;
        public JsonArray Terminals => Listed["tabs"]![0]!["terminals"]!.AsArray();
        public JsonNode Before { get; } = JsonNode.Parse("""{"space":"sp","tab":"tb","focused_pane":"p7","overlays":[]}""")!;
        public JsonNode After { get; } = JsonNode.Parse("""{"space":"sp","tab":"tb","focused_pane":"p8","overlays":[]}""")!;
        public string? SplitReply { get; init; } = """{"pane":"p8"}""";
        public Action? OnReadDocument { get; set; }
        public bool RegisterLate { get; init; }
        public int Reads { get; private set; }
        public List<JsonObject> Commands { get; } = [];

        public Task<bool> OpenAsync(CancellationToken token = default) => HerdrAppChat.OpenAsync("t7", Ask, Read, token);

        private Task<JsonElement?> Read(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Reads++;
            OnReadDocument?.Invoke();
            return Task.FromResult<JsonElement?>(RegisterLate && Reads == 1 ? JsonElement.Parse("""{"version":0,"value":null}""") : JsonValues.FromNode(Document));
        }

        private Task<JsonElement> Ask(JsonObject request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (request["ls"]?.GetValue<bool>() == true) return Task.FromResult(JsonValues.FromNode(Window));
            if (request["status"]?.GetValue<bool>() == true) return Task.FromResult(JsonValues.FromNode(Commands.Count == 0 ? Before : After));
            Commands.Add(request);
            return Task.FromResult(request["do"]!.GetValue<string>() switch
            {
                "pane.split" => JsonElement.Parse(SplitReply ?? throw new EndOfStreamException()),
                "pane.focus" => JsonElement.Parse("""{"ok":true}"""),
                _ => throw new Xunit.Sdk.XunitException("Unexpected window mutation")
            });
        }
    }

    [Fact]
    public async Task DoesNotReplaceASiblingTerminalTheUserIsWatching()
    {
        var f = new Fixture();
        f.Before["focused_pane"] = "p5";
        Assert.False(await f.OpenAsync());
        Assert.Empty(f.Commands);
    }

    [Fact]
    public async Task RecognizesLocalAdoptionIds()
    {
        var f = new Fixture();
        f.Listed["tabs"]![0]!["id"] = "adopt:tb:t7";
        f.Tab["id"] = "adopt:tb:t7";
        f.Tab["root"]!["id"] = "adopt:tb:t7";
        f.Terminals[1]!["pane"] = "adopt:p:t7:1";
        f.Column[0]!["id"] = "adopt:p:t7:1";
        Assert.True(await f.OpenAsync());
        Assert.Equal("adopt:p:t7:1", Assert.Single(f.Commands)["args"]!["pane"]!.GetValue<string>());
    }

    [Fact]
    public async Task SplitsOnlyParentDownAndRestoresTheActualPreviousPane()
    {
        var f = new Fixture();
        const string previous = "p7";
        Assert.True(await f.OpenAsync());
        Assert.Collection(f.Commands,
            split => Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"do":"pane.split","args":{"pane":"p7","direction":"down","mod":"codeninja","props":{"chatFor":"t7"}}}"""), split)),
            focus => Assert.True(JsonNode.DeepEquals(new JsonObject { ["do"] = "pane.focus", ["args"] = new JsonObject { ["pane"] = previous } }, focus)));
    }

    [Theory]
    [InlineData("""{"mod":"codeninja"}""")]
    [InlineData("""{"mod":"codeninja","props":{}}""")]
    [InlineData("""{"mod":"codeninja","props":{"chatFor":"t7"}}""")]
    public async Task ReusesMatchingSameTabModWithoutChangingSelection(string content)
    {
        var f = new Fixture();
        f.Column[1]!["content"] = JsonNode.Parse(content);
        Assert.True(await f.OpenAsync());
        Assert.Empty(f.Commands);
    }

    [Fact]
    public async Task WaitsForAsynchronousDocumentRegistrationThenSplitsOnce()
    {
        var f = new Fixture { RegisterLate = true };
        Assert.True(await f.OpenAsync());
        Assert.Equal(2, f.Reads);
        Assert.Single(f.Commands, request => request["do"]!.GetValue<string>() == "pane.split");
    }

    [Theory]
    [InlineData("machine")]
    [InlineData("qualified")]
    [InlineData("duplicate-address")]
    [InlineData("duplicate-pane")]
    public async Task RejectsRemoteOrAmbiguousWindowWithoutConnectingToCore(string conflict)
    {
        var f = new Fixture();
        switch (conflict)
        {
            case "machine": f.Listed["machine"] = "work"; break;
            case "qualified": f.Terminals[1]!["pane"] = "remote/p7"; break;
            case "duplicate-address": f.Terminals[0]!["terminal"] = "t7"; break;
            case "duplicate-pane": f.Terminals[0]!["pane"] = "p7"; break;
        }
        Assert.False(await f.OpenAsync());
        Assert.Equal(0, f.Reads);
        Assert.Empty(f.Commands);
    }

    [Theory]
    [InlineData("space")]
    [InlineData("tab")]
    [InlineData("pane")]
    [InlineData("terminal")]
    [InlineData("duplicate-pane")]
    [InlineData("duplicate-address")]
    [InlineData("missing-tree")]
    public async Task NeverMutatesWhenCoreAndWindowDisagree(string conflict)
    {
        var f = new Fixture();
        switch (conflict)
        {
            case "space": f.Space["id"] = "another"; break;
            case "tab": f.Tab["id"] = "another"; break;
            case "pane": f.Column[0]!["id"] = "another"; break;
            case "terminal": f.Column[0]!["content"]!["terminal"] = "t2"; break;
            case "duplicate-pane": f.Column[1]!["id"] = "p7"; break;
            case "duplicate-address": f.Column[1]!["content"] = JsonNode.Parse("""{"terminal":"t7"}"""); break;
            case "missing-tree": f.Tab["root"] = null; break;
        }
        Assert.False(await f.OpenAsync());
        Assert.Empty(f.Commands);
    }

    [Fact]
    public async Task RechecksWindowAfterDocumentRead()
    {
        var f = new Fixture();
        f.OnReadDocument = () => f.Terminals[1]!["pane"] = "replacement";
        Assert.False(await f.OpenAsync());
        Assert.Empty(f.Commands);
    }

    [Theory]
    [InlineData("background")]
    [InlineData("tab")]
    [InlineData("pane")]
    [InlineData("overlay")]
    public async Task DoesNotPullFocusAcrossTabsOrAfterNavigation(string navigation)
    {
        var f = new Fixture();
        switch (navigation)
        {
            case "background": f.Before["tab"] = "other"; break;
            case "tab": f.After["tab"] = "other"; break;
            case "pane": f.After["focused_pane"] = "p5"; break;
            case "overlay": f.After["overlays"] = new JsonArray("picker"); break;
        }
        Assert.True(await f.OpenAsync());
        Assert.Equal("pane.split", Assert.Single(f.Commands)["do"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"error":"rejected"}""")]
    [InlineData("""{"ok":true}""")]
    [InlineData("""{"pane":"p5"}""")]
    [InlineData("""{"pane":"work/p8"}""")]
    public async Task LostRejectedOrAmbiguousSplitIsNeverRetriedOrClosed(string? response)
    {
        var f = new Fixture { SplitReply = response };
        Assert.False(await f.OpenAsync());
        Assert.Equal("pane.split", Assert.Single(f.Commands)["do"]!.GetValue<string>());
    }

    [Fact]
    public async Task CancellationDuringReadPreventsMutation()
    {
        using var lifetime = new CancellationTokenSource();
        var f = new Fixture { OnReadDocument = lifetime.Cancel };
        Assert.False(await f.OpenAsync(lifetime.Token));
        Assert.Empty(f.Commands);
    }
}
