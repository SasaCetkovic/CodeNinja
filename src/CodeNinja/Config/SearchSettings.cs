using System.Text.Json.Serialization;

namespace CodeNinja.Config;

// Merge sensitive file patterns by union so project settings cannot weaken the user's denylist.
public record SearchSettings([property: JsonPropertyName("respectIgnore")] bool? RespectIgnore = false, [property: JsonPropertyName("sensitiveFiles")] IReadOnlyList<string>? SensitiveFiles = null);
