using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Cli;
using CodeNinja.Tools;
using CodeNinja.Utilities;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Utilities;

/// <summary>
///     Free-form values (tool arguments and results, hook payload members, profile extras) are converted without
///     reflection-based serialization, which is off in the product (docs/native-aot.md): the shapes they take give the
///     JSON the serializer gives, and a type with no metadata throws or, when asked, becomes its text.
/// </summary>
public sealed class JsonFreeFormTests
{
    public enum Level : byte
    {
        Low = 1,
        High = 200
    }

    private sealed class Opaque
    {
        public string Name => "opaque";

        public override string ToString() => "opaque value";
    }

    public static TheoryData<object?> Shapes() => new()
    {
        null,
        "text <é> & 'q' \"\n",
        42,
        -7_000_000_000L,
        3.25,
        0.7f,
        12.50m,
        true,
        false,
        'x',
        DayOfWeek.Friday,
        Level.High,
        new byte[] { 1, 2, 255 },
        new[] { 1, 2, 3 },
        new List<string> { "a", "b" },
        new Dictionary<int, string> { [1] = "one", [2] = "two" },
        new Dictionary<string, object?>
        {
            ["a"] = 1,
            ["b"] = new List<object?> { "x", 2.5, null, new Dictionary<string, object?> { ["c"] = false } },
            ["n"] = null,
            ["s"] = new[] { "y", "z" }
        },
        JsonDocument.Parse("""{"k":[1,"two",{"t":true}],"u":"é"}""").RootElement.Clone(),
        new JsonObject { ["k"] = new JsonArray(1, "two"), ["e"] = "é" }
    };

    [Theory]
    [MemberData(nameof(Shapes))]
    public void Shapes_GiveTheJsonReflectionGives(object? value)
    {
        Assert.Equal(JsonSerializer.Serialize(value, TestJson.Options), JsonFreeForm.ToJsonString(value));
    }

    [Fact]
    public void TypeWithoutMetadata_Throws_UnlessItBecomesItsText()
    {
        Assert.Throws<NotSupportedException>(() => JsonFreeForm.ToNode(new Opaque()));
        Assert.Throws<NotSupportedException>(() => JsonFreeForm.ToNode(new { a = 1 }));
        Assert.Throws<NotSupportedException>(() => JsonFreeForm.ToNode(new Dictionary<string, object?> { ["k"] = new Opaque() }));

        Assert.Equal("\"opaque value\"", JsonFreeForm.ToJsonString(new Opaque(), unknownAsText: true));
        Assert.Equal("\"{ a = 1 }\"", JsonFreeForm.ToJsonString(new { a = 1 }, unknownAsText: true));
        Assert.Equal("""{"k":"opaque value","n":2}""",
            JsonFreeForm.ToJsonString(new Dictionary<string, object?> { ["k"] = new Opaque(), ["n"] = 2 }, unknownAsText: true));
    }

    [Fact]
    public void JsonLinesToolCall_WritesAnArgumentWithoutMetadataAsItsText()
    {
        var stdout = new StringWriter();
        var output = new JsonLinesOutput(stdout);
        output.Start("s", "p", AgentMode.Ask);
        var arguments = new AIFunctionArguments(new Dictionary<string, object?> { ["file_path"] = "/a.txt", ["custom"] = new Opaque() });
        var context = new FunctionInvocationContext
        {
            CallContent = new FunctionCallContent("call_1", "Read", arguments),
            Function = AIFunctionFactory.Create(() => "ok", "Read"),
            Arguments = arguments
        };

        output.ToolCallStarted(new ToolCallStarted(context, context.Function, arguments));

        var toolCall = stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .Single(line => line.GetProperty("type").GetString() == "toolCall");
        Assert.Equal("""{"file_path":"/a.txt","custom":"opaque value"}""", toolCall.GetProperty("input").GetRawText());
    }
}
