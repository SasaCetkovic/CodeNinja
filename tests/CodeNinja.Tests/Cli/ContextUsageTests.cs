using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Mcp;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// FR26: what <c>/context</c> measures (each part, the tool and history rules, MCP rows per server) and how it formats
/// the listing with and without a window, for provider-reported and estimated totals.
/// </summary>
public sealed class ContextUsageTests
{
    private const string Schema = """{"type":"object","properties":{"file_path":{"type":"string"}},"required":["file_path"]}""";

    private static ToolFunction Tool(string name, string description = "Does a thing <safely> é", string schema = Schema) =>
        new(name, description, schema, "read", (_, _) => Task.FromResult("ok"));

    private static McpToolDescriptor Mcp(string server, string name) =>
        new(server, name, name, "d", JsonDocument.Parse("{}").RootElement.Clone(), "read", (_, _) => Task.FromResult(""));

    private static long Estimate(string text) => TokenEstimator.Estimate(text);

    private static readonly PrefixParts EmptyPrefix = new("", "");

    /// <summary>Captures the request body ChatCompletionsClient sends for <paramref name="messages"/> and <paramref name="tools"/>.</summary>
    private static async Task<JsonElement> WireRequestAsync(IEnumerable<ChatMessage> messages, IList<AITool>? tools = null)
    {
        var handler = new CapturingHandler();
        using var client = new ChatCompletionsClient(new HttpClient(handler),
            new Profile(ModelId: "m", Provider: new ProviderSettings("https://p.example.com", "k")));
        await foreach (var _ in client.GetStreamingResponseAsync(messages, new ChatOptions { Tools = tools }))
        {
        }
        return JsonDocument.Parse(Assert.Single(handler.Bodies)).RootElement.Clone();
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }

    [Fact]
    public void PrefixParts_AreEstimatedOneByOne_WithoutTheJoiners()
    {
        var prefix = new PrefixParts(
            Variant: "abcd",
            Instructions: "12345",
            RepoMap: new string('m', 9),
            Catalog: "é",
            TypePrompt: "",
            ProjectRoot: "abcd");

        var parts = ContextUsage.MeasureParts(prefix, [], [], []);

        // "abcd" + "abcd" is 1 + 1; the joined "abcd\n\nabcd" would be 3.
        Assert.Equal(new ContextPart(ContextUsage.SystemPromptLabel, 2), parts[0]);
        Assert.Equal(new ContextPart(ContextUsage.InstructionsLabel, 2), parts[1]);
        Assert.Equal(new ContextPart(ContextUsage.CatalogLabel, 1), parts[2]);
        Assert.Equal(new ContextPart(ContextUsage.RepoMapLabel, 3), parts[3]);
        Assert.Equal(new ContextPart(ContextUsage.BuiltInToolsLabel, 0), parts[4]);
        Assert.Equal(new ContextPart(ContextUsage.HistoryLabel, 0), parts[5]);
        Assert.Equal(6, parts.Count);
    }

    [Fact]
    public void SystemPrompt_IncludesTheAgentTypePrompt()
    {
        var parts = ContextUsage.MeasureParts(new PrefixParts("abcd", "", TypePrompt: "abcdefgh", ProjectRoot: "a"), [], [], []);
        Assert.Equal(1 + 2 + 1, parts[0].Tokens);
    }

    [Fact]
    public async Task ToolEstimate_IsTheFunctionObjectTheClientSends()
    {
        var tool = Tool("Read");
        var request = await WireRequestAsync([new ChatMessage(ChatRole.User, "hi")], [tool]);

        string function = Assert.Single(request.GetProperty("tools").EnumerateArray()).GetProperty("function").GetRawText();
        Assert.StartsWith("{\"name\":\"Read\",\"description\":", function, StringComparison.Ordinal);
        Assert.Equal(Estimate(function), ContextUsage.EstimateTool(tool));
    }

    [Fact]
    public void ToolThatIsNotAFunction_IsNotSent_AndCountsZero()
    {
        Assert.Equal(0, ContextUsage.EstimateTool(new HostedWebSearchTool()));
    }

    [Fact]
    public async Task HistoryEstimate_MirrorsTheWireMessages()
    {
        var arguments = new Dictionary<string, object?> { ["file_path"] = "/p/é.txt", ["n"] = 3 };
        var history = new List<ChatMessage>
        {
            new(ChatRole.User, "<cn-context kind=\"mode\">ask</cn-context>\nread the file"),
            new(ChatRole.Assistant,
            [
                new TextReasoningContent("I should read it first."),
                new TextContent("Reading."),
                new FunctionCallContent("c1", "Read", arguments),
                new FunctionCallContent("c2", "Grep") { RawRepresentation = "{\"pattern\":\"x+\"}" },
                new FunctionCallContent("c3", "Glob")
            ]),
            new(ChatRole.Tool,
            [
                new FunctionResultContent("c1", "line one\nline two"),
                new FunctionResultContent("c2", JsonDocument.Parse("\"restored \\u00e9 result\"").RootElement.Clone()),
                new FunctionResultContent("c3", new { matches = new[] { "a.txt", "b.txt" } })
            ]),
            new(ChatRole.Assistant, "Done.")
        };

        var request = await WireRequestAsync(history);
        long expected = 0;
        foreach (var message in request.GetProperty("messages").EnumerateArray())
        {
            foreach (string field in new[] { "content", "reasoning_content" })
            {
                if (message.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String)
                {
                    expected += Estimate(value.GetString()!);
                }
            }
            if (message.TryGetProperty("tool_calls", out var calls))
            {
                foreach (var call in calls.EnumerateArray())
                {
                    var function = call.GetProperty("function");
                    expected += Estimate(function.GetProperty("name").GetString()!) +
                        Estimate(function.GetProperty("arguments").GetString()!);
                }
            }
        }

        Assert.Equal(expected, history.Sum(ContextUsage.EstimateMessage));
        Assert.Equal(expected, ContextUsage.MeasureParts(EmptyPrefix, [], [], history)[^1].Tokens);
    }

    [Fact]
    public void HistoryRules_CountEachPiece()
    {
        // A JSON string result counts its value, not its quoted JSON.
        var jsonString = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c", JsonDocument.Parse("\"abcdefgh\"").RootElement.Clone())]);
        Assert.Equal(2, ContextUsage.EstimateMessage(jsonString));

        var text = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c", "abcd")]);
        Assert.Equal(1, ContextUsage.EstimateMessage(text));

        var empty = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c", null)]);
        Assert.Equal(0, ContextUsage.EstimateMessage(empty));

        // Any other result is compact JSON: {"a":1} is 7 bytes.
        var other = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c", new Dictionary<string, int> { ["a"] = 1 })]);
        Assert.Equal(2, ContextUsage.EstimateMessage(other));

        // A call is its name plus its compact arguments: "Read" (1) + {"k":"v"} (9 bytes, 3); no arguments are {} (1).
        var call = new ChatMessage(ChatRole.Assistant,
            [new FunctionCallContent("c", "Read", new Dictionary<string, object?> { ["k"] = "v" }), new FunctionCallContent("d", "Glob")]);
        Assert.Equal(1 + 3 + 1 + 1, ContextUsage.EstimateMessage(call));

        // Reasoning counts with the text.
        var reasoning = new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("abcdefgh"), new TextContent("abcd")]);
        Assert.Equal(3, ContextUsage.EstimateMessage(reasoning));
    }

    [Fact]
    public void McpRows_OnePerServerByOrdinalName_AndBuiltInToolsExcludeThem()
    {
        var read = Tool("Read");
        var write = Tool("Write", "Writes");
        var zetaA = Tool("mcp__zeta__a", "A tool of zeta");
        var alphaB = Tool("mcp__alpha__b", "B");
        var alphaC = Tool("mcp__alpha__c", "C, longer description");
        var upper = Tool("mcp__Zed__d", "D");
        var odd = Tool("mcp__odd__e", "E");
        AITool[] tools = [alphaB, alphaC, odd, read, upper, write, zetaA];
        McpToolDescriptor[] descriptors =
        [
            Mcp("zeta", "mcp__zeta__a"), Mcp("alpha", "mcp__alpha__b"), Mcp("Zed", "mcp__Zed__d"),
            Mcp("alpha", "mcp__alpha__c"), Mcp("o\u001bdd", "mcp__odd__e")
        ];

        var parts = ContextUsage.MeasureParts(EmptyPrefix, tools, descriptors, []);

        Assert.Equal(
        [
            "system prompt", "project instructions", "skill catalog", "repo map", "built-in tools",
            "MCP server 'Zed'", "MCP server 'alpha'", "MCP server 'o_dd'", "MCP server 'zeta'", "history"
        ], parts.Select(p => p.Label));
        Assert.Equal(ContextUsage.EstimateTool(read) + ContextUsage.EstimateTool(write), parts[4].Tokens);
        Assert.Equal(ContextUsage.EstimateTool(upper), parts[5].Tokens);
        Assert.Equal(ContextUsage.EstimateTool(alphaB) + ContextUsage.EstimateTool(alphaC), parts[6].Tokens);
        Assert.Equal(ContextUsage.EstimateTool(odd), parts[7].Tokens);
        Assert.Equal(ContextUsage.EstimateTool(zetaA), parts[8].Tokens);
        Assert.Equal(tools.Sum(ContextUsage.EstimateTool), ContextUsage.Total(parts));
    }

    [Fact]
    public void NoMcpServers_NoMcpRows()
    {
        var parts = ContextUsage.MeasureParts(EmptyPrefix, [Tool("Read")], [], []);
        Assert.DoesNotContain(parts, p => p.Label.StartsWith("MCP", StringComparison.Ordinal));
        Assert.Equal(6, parts.Count);
    }

    private static readonly ContextPart[] SampleParts =
    [
        new("system prompt", 1234), new("project instructions", 0), new("skill catalog", 56), new("repo map", 4096),
        new("built-in tools", 5000), new("MCP server 'x'", 300), new("history", 12000)
    ];

    [Fact]
    public void FormatLines_WithAWindowAndAProviderTotal()
    {
        var lines = ContextUsage.FormatLines("p", SampleParts, new ContextFill(54_321, Estimated: false, 128_000));

        Assert.Equal(
        [
            "Context window of profile 'p': 128,000 tokens",
            "system prompt          ~1,234   0.9%",
            "project instructions       ~0   0.0%",
            "skill catalog             ~56   0.0%",
            "repo map               ~4,096   3.2%",
            "built-in tools         ~5,000   3.9%",
            "MCP server 'x'           ~300   0.2%",
            "history               ~12,000   9.3%",
            "total                  54,321  42.4%  (provider-reported prompt tokens of the last request)",
            "~ marks CodeNinja's estimate: one token per four UTF-8 bytes, not the model's tokenizer."
        ], lines);
    }

    // DW-198: columns are measured and padded by display width, so a wide (CJK) or combining-mark label lines up.
    [Fact]
    public void FormatLines_PadsByDisplayWidth()
    {
        // "MCP server '数据库'" is 16 code units but 19 columns; "MCP server 'e\u0301'" is 15 code units but 14 columns.
        ContextPart[] parts =
        [
            new("system prompt", 1234), new(ContextUsage.McpServerLabel("数据库"), 300),
            new(ContextUsage.McpServerLabel("e\u0301"), 50), new("history", 12000)
        ];
        var lines = ContextUsage.FormatLines("p", parts, new ContextFill(54_321, Estimated: false, 128_000));

        Assert.Equal(
        [
            "Context window of profile 'p': 128,000 tokens",
            "system prompt         ~1,234   0.9%",
            "MCP server '数据库'     ~300   0.2%",
            "MCP server 'e\u0301'           ~50   0.0%",
            "history              ~12,000   9.3%",
            "total                 54,321  42.4%  (provider-reported prompt tokens of the last request)",
            "~ marks CodeNinja's estimate: one token per four UTF-8 bytes, not the model's tokenizer."
        ], lines);
    }

    [Fact]
    public void FormatLines_EstimatedTotal_IsMarked()
    {
        long sum = ContextUsage.Total(SampleParts);
        var lines = ContextUsage.FormatLines("p", SampleParts, new ContextFill(sum, Estimated: true, 1_000_000));

        Assert.Equal("Context window of profile 'p': 1,000,000 tokens", lines[0]);
        // Every share is below 10%, so the share column is four wide.
        Assert.Equal("total                 ~22,686  2.2%  (estimate: no request has reported prompt tokens yet)", lines[^2]);
        Assert.Equal("history               ~12,000  1.2%", lines[^3]);
    }

    [Fact]
    public void FormatLines_WithoutAWindow_ShowsNoShares()
    {
        long sum = ContextUsage.Total(SampleParts);
        var lines = ContextUsage.FormatLines("p", SampleParts, new ContextFill(sum, Estimated: true, null));

        Assert.Equal(
        [
            "Profile 'p' has no contextWindow, so shares are not shown.",
            "system prompt          ~1,234",
            "project instructions       ~0",
            "skill catalog             ~56",
            "repo map               ~4,096",
            "built-in tools         ~5,000",
            "MCP server 'x'           ~300",
            "history               ~12,000",
            "total                 ~22,686  (estimate: no request has reported prompt tokens yet)",
            "~ marks CodeNinja's estimate: one token per four UTF-8 bytes, not the model's tokenizer."
        ], lines);
        Assert.DoesNotContain(lines, line => line.Contains('%'));
    }

    [Fact]
    public void FormatLines_SharesAreInvariant_AndMayExceed100()
    {
        var culture = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            var lines = ContextUsage.FormatLines("p", [new("history", 140_000)], new ContextFill(140_000, false, 128_000));
            Assert.Equal("Context window of profile 'p': 128,000 tokens", lines[0]);
            Assert.Equal("history  ~140,000  109.3%", lines[1]);
            Assert.Equal("total     140,000  109.3%  (provider-reported prompt tokens of the last request)", lines[2]);
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = culture;
        }
    }

    [Fact]
    public void FormatLines_LabelsTheProfileName()
    {
        var lines = ContextUsage.FormatLines("x\u001b]0;y\u0007", [], new ContextFill(0, true, null));
        Assert.Equal("Profile 'x_]0;y_' has no contextWindow, so shares are not shown.", lines[0]);
    }
}
