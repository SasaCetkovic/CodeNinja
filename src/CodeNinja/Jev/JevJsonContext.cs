using System.Text.Json.Serialization;
using CodeNinja.Decisions;

namespace CodeNinja.Jev;

internal sealed record JevRequest(
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("state")] DecisionState State,
    [property: JsonPropertyName("questions")] Dictionary<string, DecisionQuestionWire> Questions);

[JsonSerializable(typeof(JevRequest))]
internal sealed partial class JevJsonContext : JsonSerializerContext
{
    public static JevJsonContext Wire { get; } = new(JsonText.CreateRelaxedOptions());
}
