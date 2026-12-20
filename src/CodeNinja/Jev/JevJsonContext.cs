using System.Text.Json.Serialization;
using CodeNinja.Decisions;

namespace CodeNinja.Jev;

/// <summary>One batched <c>POST /v1/systemone</c> request body.</summary>
internal sealed record JevRequest(
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("state")] DecisionState State,
    [property: JsonPropertyName("questions")] Dictionary<string, DecisionQuestionWire> Questions);

/// <summary>Source-generated metadata for Jev wire requests.</summary>
[JsonSerializable(typeof(JevRequest))]
internal sealed partial class JevJsonContext : JsonSerializerContext
{
    /// <summary>Relaxed-escaping options matching <c>DecisionJson</c>.</summary>
    public static JevJsonContext Wire { get; } = new(JsonText.CreateRelaxedOptions());
}
