using System.Text.Json;
using System.Text.Json.Serialization;
using CodeNinja.Jev;

namespace CodeNinja.Skills;

/// <summary>Source-generated metadata for the Skills records that are serialized: the <c>skill.hint</c> state.</summary>
[JsonSerializable(typeof(SkillHintPoint.State))]
internal sealed partial class SkillsJsonContext : JsonSerializerContext
{
    /// <summary>The Jev wire options with this context's metadata.</summary>
    public static JsonSerializerOptions Wire => field ??= JevWire.OptionsWith(Default);
}
