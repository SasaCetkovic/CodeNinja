using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace CodeNinja.Config;

/// <summary>
///     Source-generated serialization metadata for the settings records, so reading settings at every start needs no
///     reflection over them. <see cref="Resolver" /> falls back to reflection only for the types outside it: the runtime
///     types of free-form values such as a profile's <c>extras</c>.
/// </summary>
[JsonSerializable(typeof(Settings))]
[JsonSerializable(typeof(HookSettings))]
[JsonSerializable(typeof(McpServerSettings))]
internal partial class SettingsJsonContext : JsonSerializerContext
{
    /// <summary>This context, then reflection.</summary>
    public static IJsonTypeInfoResolver Resolver { get; } = JsonTypeInfoResolver.Combine(Default, new DefaultJsonTypeInfoResolver());
}
