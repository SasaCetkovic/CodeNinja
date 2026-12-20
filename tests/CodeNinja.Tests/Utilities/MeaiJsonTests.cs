using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Utilities;
using static CodeNinja.Tests.TestJson;

namespace CodeNinja.Tests.Utilities;

/// <summary>
///     Strict JSON boundary for <c>Microsoft.Extensions.AI</c> slots typed as <see cref="object" />: accepts JSON shapes
///     without reflection and rejects opaque CLR objects with <see cref="NotSupportedException" />.
/// </summary>
public sealed class MeaiJsonTests
{
    public enum Level : byte
    {
        Low = 1,
        High = 200
    }

    public static TheoryData<object?> SupportedShapes() => new()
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
        JsonElement.Parse("""{"k":[1,"two",{"t":true}],"u":"é"}"""),
        new JsonObject { ["k"] = new JsonArray(1, "two"), ["e"] = "é" },
        JsonDocument.Parse("""[{"d":"é <b>"},2.50,null]"""),
        Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e"),
        new DateTime(2026, 10, 17, 9, 30, 15, 250, DateTimeKind.Utc)
    };

    [Theory]
    [MemberData(nameof(SupportedShapes))]
    public void SupportedShapes_MatchSystemTextJson(object? value)
    {
        Assert.Equal(JsonSerializer.Serialize(value, TestJson.Options), MeaiJson.ToJsonString(value));
    }

    private sealed class ThrowingOpaque
    {
        public override string ToString() => throw new InvalidOperationException("ToString must not be called");
    }

    [Fact]
    public void UnsupportedClrTypes_ThrowNotSupportedException()
    {
        Assert.Throws<NotSupportedException>(() => MeaiJson.ToElement(new Opaque()));
        Assert.Throws<NotSupportedException>(() => MeaiJson.ToElement(new { a = 1 }));
        Assert.Throws<NotSupportedException>(() => MeaiJson.ToElement(double.NaN));
        Assert.Throws<NotSupportedException>(() => MeaiJson.ToElement(float.PositiveInfinity));
        Assert.Throws<NotSupportedException>(() => MeaiJson.ArgumentsToElement(new Dictionary<string, object?> { ["k"] = new Opaque() }));
        Assert.Throws<NotSupportedException>(() => MeaiJson.ResultToString(new Opaque()));
        Assert.Throws<NotSupportedException>(() => MeaiJson.NormalizeArguments(new Dictionary<string, object?> { ["k"] = new Opaque() }));
    }

    [Fact]
    public void RecordedAndNormalizedHelpers_PreserveValidSiblings_AndSubstituteUnsupportedWithoutToString()
    {
        var guid = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");
        var args = new Dictionary<string, object?>
        {
            ["valid"] = "keep",
            ["id"] = guid,
            ["bad"] = new ThrowingOpaque(),
            ["nested"] = new Dictionary<string, object?> { ["ok"] = 7, ["bad"] = new ThrowingOpaque() },
            ["items"] = new object?[] { "a", new ThrowingOpaque(), null },
            ["none"] = null
        };

        var recorded = MeaiJson.ArgumentsToRecordedElement(args);
        Assert.Equal("keep", recorded.GetProperty("valid").GetString());
        Assert.Equal(guid.ToString(), recorded.GetProperty("id").GetString());
        Assert.Equal(typeof(ThrowingOpaque).FullName, recorded.GetProperty("bad").GetProperty(MeaiJson.UnsupportedTypeProperty).GetString());
        Assert.Equal(7, recorded.GetProperty("nested").GetProperty("ok").GetInt32());
        Assert.Equal(typeof(ThrowingOpaque).FullName, recorded.GetProperty("nested").GetProperty("bad").GetProperty(MeaiJson.UnsupportedTypeProperty).GetString());
        Assert.Equal("a", recorded.GetProperty("items")[0].GetString());
        Assert.Equal(typeof(ThrowingOpaque).FullName, recorded.GetProperty("items")[1].GetProperty(MeaiJson.UnsupportedTypeProperty).GetString());
        Assert.Equal(JsonValueKind.Null, recorded.GetProperty("items")[2].ValueKind);
        Assert.Equal(JsonValueKind.Null, recorded.GetProperty("none").ValueKind);

        var normalized = MeaiJson.NormalizeArguments(args, allowUnsupportedPlaceholder: true)!;
        Assert.Equal("keep", Assert.IsType<JsonElement>(normalized["valid"]).GetString());
        Assert.Equal(guid.ToString(), Assert.IsType<JsonElement>(normalized["id"]).GetString());
        Assert.Equal(typeof(ThrowingOpaque).FullName,
            Assert.IsType<JsonElement>(normalized["bad"]).GetProperty(MeaiJson.UnsupportedTypeProperty).GetString());
        Assert.Null(normalized["none"]);
        Assert.Equal($$"""{"$unsupportedType":"{{typeof(ThrowingOpaque).FullName}}"}""", MeaiJson.ToRecordedJsonString(new ThrowingOpaque(), relaxed: true));
        using var strictRecorded = JsonDocument.Parse(MeaiJson.ToRecordedJsonString(new ThrowingOpaque()));
        Assert.Equal(typeof(ThrowingOpaque).FullName, strictRecorded.RootElement.GetProperty(MeaiJson.UnsupportedTypeProperty).GetString());
    }

    [Fact]
    public void ToCanonicalJson_SortsKeysRecursively()
    {
        var element = JsonElement.Parse("""{"b":1,"a":{"d":true,"c":[3,2,1]}}""");

        Assert.Equal("""{"a":{"c":[3,2,1],"d":true},"b":1}""", JsonValues.ToCanonicalJson(element));
    }
}
