using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Cli;
using CodeNinja.Tools;
using CodeNinja.Utilities;
using Microsoft.Extensions.AI;
using static CodeNinja.Tests.TestJson;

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

    public static TheoryData<object?> Shapes() => new()
    {
        null,
        "text <é> & 'q' \"\n",
        42,
        (sbyte)-8,
        (short)-300,
        (ushort)65_000,
        4_000_000_000U,
        18_000_000_000_000_000_000UL,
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
        new JsonObject { ["k"] = new JsonArray(1, "two"), ["e"] = "é" },
        JsonDocument.Parse("""[{"d":"é <b>"},2.50,null]"""),
        new KeyValuePair<string, object?>("k", new Dictionary<string, object?> { ["n"] = 1 }),
        new List<KeyValuePair<string, object?>> { new("a", 1), new("b", new List<object?> { "x", null }) },
        Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e"),
        new DateTime(2026, 10, 17, 9, 30, 15, 250, DateTimeKind.Utc)
    };

    [Theory]
    [MemberData(nameof(Shapes))]
    public void Shapes_GiveTheJsonReflectionGives(object? value)
    {
        Assert.Equal(JsonSerializer.Serialize(value, TestJson.Options), JsonFreeForm.ToJsonString(value));
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public void WriteTo_WritesWhatToJsonStringReturns(object? value)
    {
        Assert.Equal(JsonFreeForm.ToJsonString(value), Written(value));
    }

    [Fact]
    public void TypeWithoutMetadata_Throws_UnlessItBecomesItsText()
    {
        Assert.Throws<NotSupportedException>(() => JsonFreeForm.ToNode(new Opaque()));
        Assert.Throws<NotSupportedException>(() => JsonFreeForm.ToNode(new { a = 1 }));
        Assert.Throws<NotSupportedException>(() => JsonFreeForm.ToNode(new Dictionary<string, object?> { ["k"] = new Opaque() }));

        using var fallback = TestJson.ExpectTextFallback();
        Assert.Equal("\"opaque value\"", JsonFreeForm.ToJsonString(new Opaque(), unknownAsText: true));
        Assert.Equal("\"{ a = 1 }\"", JsonFreeForm.ToJsonString(new { a = 1 }, unknownAsText: true));
        Assert.Equal("""{"k":"opaque value","n":2}""",
            JsonFreeForm.ToJsonString(new Dictionary<string, object?> { ["k"] = new Opaque(), ["n"] = 2 }, unknownAsText: true));
    }

    [Fact]
    public void JsonLinesToolCall_WritesAnArgumentWithoutMetadataAsItsText()
    {
        using var fallback = TestJson.ExpectTextFallback();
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

    [Fact]
    public void WriteTo_TypeWithoutMetadata_Throws_UnlessItBecomesItsText()
    {
        var value = new Dictionary<string, object?> { ["k"] = new Opaque(), ["n"] = new[] { 2 } };

        Assert.Throws<NotSupportedException>(() => Written(value));

        using var fallback = TestJson.ExpectTextFallback();
        Assert.Equal("""{"k":"opaque value","n":[2]}""", Written(value, unknownAsText: true));
    }

    [Fact]
    public void PairList_IsAnArrayOfKeyValueObjects_NamedByTheNamingPolicy()
    {
        var pairs = new List<KeyValuePair<string, object?>> { new("a", 1) };

        Assert.Equal("""[{"Key":"a","Value":1}]""", JsonFreeForm.ToJsonString(pairs));
        Assert.Equal("""[{"key":"a","value":1}]""", JsonFreeForm.ToJsonString(pairs, new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = JsonFreeForm.DefaultOptions.TypeInfoResolver }));
        Assert.Equal(JsonSerializer.Serialize(pairs, new JsonSerializerOptions(TestJson.Options) { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
            JsonFreeForm.ToJsonString(pairs, new JsonSerializerOptions(JsonFreeForm.DefaultOptions) { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    }

    /// <summary>A dictionary that is only an <see cref="IReadOnlyDictionary{TKey,TValue}" />, not an <see cref="System.Collections.IDictionary" />.</summary>
    private sealed class ReadOnlyPairs(Dictionary<string, object?> inner) : IReadOnlyDictionary<string, object?>
    {
        public object? this[string key] => inner[key];
        public IEnumerable<string> Keys => inner.Keys;
        public IEnumerable<object?> Values => inner.Values;
        public int Count => inner.Count;
        public bool ContainsKey(string key) => inner.ContainsKey(key);
        public bool TryGetValue(string key, out object? value) => inner.TryGetValue(key, out value);
        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => inner.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void ReadOnlyDictionary_IsAnObject_WithItsKeysAsTheyAre()
    {
        var value = new ReadOnlyPairs(new Dictionary<string, object?> { ["a"] = 1, ["Upper"] = new[] { "x" } });
        var camel = new JsonSerializerOptions(JsonFreeForm.DefaultOptions) { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        Assert.Equal("""{"a":1,"Upper":["x"]}""", JsonFreeForm.ToJsonString(value, camel));
        Assert.Equal("""{"a":1,"Upper":["x"]}""", Written(value));
    }

    [Fact]
    public void TextFallback_TellsEveryOpenScopeOfTheFlow_InnermostFirst_AndNoClosedOne()
    {
        using var fallback = TestJson.ExpectTextFallback();
        var seen = new List<string>();

        using (JsonFreeForm.ObserveTextFallbacks(type => seen.Add("outer " + type.Name)))
        {
            using (JsonFreeForm.ObserveTextFallbacks(type => seen.Add("inner " + type.Name)))
            {
                JsonFreeForm.ToNode(new Opaque(), unknownAsText: true);
            }

            Written(new Opaque(), unknownAsText: true);
        }

        JsonFreeForm.ToNode(new Opaque(), unknownAsText: true);

        Assert.Equal(["inner Opaque", "outer Opaque", "outer Opaque"], seen);
    }

    [Fact]
    public void TextFallback_ObservesNothingWithoutTheTextFallback()
    {
        var seen = new List<Type>();
        using var scope = JsonFreeForm.ObserveTextFallbacks(seen.Add);

        Assert.Throws<NotSupportedException>(() => JsonFreeForm.ToNode(new Opaque()));
        JsonFreeForm.ToNode(new Dictionary<string, object?> { ["d"] = DateTime.UnixEpoch, ["g"] = Guid.Empty }, unknownAsText: true);

        Assert.Empty(seen);
    }

    [Fact]
    public void TestHost_TextFallbackOutsideTheExpectScope_Throws_NamingTheTypeAndTheScope()
    {
        var error = Assert.Throws<UnexpectedTextFallbackException>(() => JsonFreeForm.ToJsonString(new Opaque(), unknownAsText: true));

        Assert.Contains(typeof(Opaque).ToString(), error.Message);
        Assert.Contains("TestJson.ExpectTextFallback()", error.Message);

        using (TestJson.ExpectTextFallback())
        {
            Assert.Equal("\"opaque value\"", JsonFreeForm.ToJsonString(new Opaque(), unknownAsText: true));
        }

        Assert.Throws<UnexpectedTextFallbackException>(() => Written(new Opaque(), unknownAsText: true));
    }

    private static string Written(object? value, bool unknownAsText = false)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            JsonFreeForm.WriteTo(writer, value, unknownAsText: unknownAsText);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
