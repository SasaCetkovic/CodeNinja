using System.Text.Json;
using System.Text.Json.Serialization;
using CodeNinja.Decisions;

namespace CodeNinja.Skills;

/// <summary>Source-generated metadata for the Skills records that are serialized: the <c>skill.hint</c> state.</summary>
[JsonSerializable(typeof(SkillHintPoint.State))]
internal sealed partial class SkillsJsonContext : JsonSerializerContext
{
    /// <summary>The decision request options with this context's metadata.</summary>
    public static JsonSerializerOptions Wire => field ??= DecisionJson.OptionsWith(Default);
}
