using System.Text.Json.Serialization;

namespace CodeNinja.Skills;

/// <summary>Source-generated metadata for the Skills records that are serialized: the <c>skill.hint</c> state.</summary>
[JsonSerializable(typeof(SkillHintPoint.State))]
internal sealed partial class SkillsJsonContext : JsonSerializerContext
{
    /// <summary>The decision request context (relaxed escaping).</summary>
    public static SkillsJsonContext Wire { get; } = new(JsonText.CreateRelaxedOptions());
}
