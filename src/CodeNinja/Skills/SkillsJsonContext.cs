using System.Text.Json.Serialization;

namespace CodeNinja.Skills;

[JsonSerializable(typeof(SkillHintPoint.State))]
internal sealed partial class SkillsJsonContext : JsonSerializerContext
{
    public static SkillsJsonContext Wire { get; } = new(JsonText.CreateRelaxedOptions());
}
