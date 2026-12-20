using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Tools;

namespace CodeNinja.Tests.Tools;

/// <summary>
///     <see cref="ToolArgs.TryGetStringArray" /> accepts JSON arrays (<see cref="JsonElement" />, <see cref="JsonArray" />,
///     <see cref="JsonDocument" />) and CLR sequences of strings/JSON strings, matching JSON Schema acceptance, and rejects
///     scalars, objects, byte arrays and mixed-type arrays.
/// </summary>
public sealed class ToolArgsTests
{
    [Fact]
    public void TryGetStringArray_AcceptsJsonArrayJsonElementJsonDocumentAndClrSequences()
    {
        Assert.True(ToolArgs.TryGetStringArray(new JsonArray("src/**", "tests/**"), out var constructedJsonArray));
        Assert.Equal(["src/**", "tests/**"], constructedJsonArray);

        Assert.True(ToolArgs.TryGetStringArray(JsonNode.Parse("""["alpha","beta"]""")!.AsArray(), out var parsedJsonArray));
        Assert.Equal(["alpha", "beta"], parsedJsonArray);

        Assert.True(ToolArgs.TryGetStringArray(new JsonArray(JsonValue.Create(JsonElement.Parse("\"wrapped\""))), out var wrappedElementArray));
        Assert.Equal(["wrapped"], wrappedElementArray);

        Assert.True(ToolArgs.TryGetStringArray(new JsonArray(), out var emptyJsonArray));
        Assert.Empty(emptyJsonArray);

        Assert.True(ToolArgs.TryGetStringArray(JsonElement.Parse("""["a","b"]"""), out var jsonElementArray));
        Assert.Equal(["a", "b"], jsonElementArray);

        using var doc = JsonDocument.Parse("""["doc1","doc2"]""");
        Assert.True(ToolArgs.TryGetStringArray(doc, out var jsonDocumentArray));
        Assert.Equal(["doc1", "doc2"], jsonDocumentArray);

        Assert.True(ToolArgs.TryGetStringArray(new[] { "x", "y" }, out var clrArray));
        Assert.Equal(["x", "y"], clrArray);

        Assert.True(ToolArgs.TryGetStringArray(new List<string> { "p", "q" }, out var clrList));
        Assert.Equal(["p", "q"], clrList);

        var mixedValid = new List<object?>
        {
            "plain",
            JsonElement.Parse("\"elem\""),
            JsonValue.Create("val"),
            JsonNode.Parse("\"parsed\"")!
        };
        Assert.True(ToolArgs.TryGetStringArray(mixedValid, out var mixedItems));
        Assert.Equal(["plain", "elem", "val", "parsed"], mixedItems);
    }

    [Fact]
    public void TryGetStringArray_RejectsNonStringElementsObjectsAndScalars()
    {
        Assert.False(ToolArgs.TryGetStringArray(null, out _));
        Assert.False(ToolArgs.TryGetStringArray("not-an-array", out _));
        Assert.False(ToolArgs.TryGetStringArray(Array.Empty<byte>(), out _));
        Assert.False(ToolArgs.TryGetStringArray(new JsonObject(), out _));
        Assert.False(ToolArgs.TryGetStringArray(new JsonObject { ["a"] = "b" }, out _));
        Assert.False(ToolArgs.TryGetStringArray(JsonValue.Create("scalar"), out _));
        Assert.False(ToolArgs.TryGetStringArray(new Dictionary<string, object?>(), out _));
        Assert.False(ToolArgs.TryGetStringArray(new JsonArray("ok", 42), out _));
        Assert.False(ToolArgs.TryGetStringArray(new JsonArray("ok", null), out _));
        Assert.False(ToolArgs.TryGetStringArray(new JsonArray("ok", true), out _));
        Assert.False(ToolArgs.TryGetStringArray(new JsonArray("ok", new JsonObject()), out _));
        Assert.False(ToolArgs.TryGetStringArray(JsonElement.Parse("""["ok",1]"""), out _));
        Assert.False(ToolArgs.TryGetStringArray(JsonElement.Parse("""{"a":"b"}"""), out _));
        Assert.False(ToolArgs.TryGetStringArray(new string?[] { "ok", null }, out _));
        Assert.False(ToolArgs.TryGetStringArray(new object?[] { "ok", new TestJson.Opaque() }, out _));
    }
}
