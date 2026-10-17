using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using CodeNinja.Utilities;

namespace CodeNinja.Config;

/// <summary>
///     Source-generated serialization metadata for the settings records, so reading and writing settings needs no
///     reflection over them. <see cref="Resolver" /> adds the BCL types' metadata for the runtime types of free-form
///     values, such as a profile's <c>extras</c>: JSON elements when read from a file, primitives and strings when built in.
/// </summary>
[JsonSerializable(typeof(Settings))]
[JsonSerializable(typeof(HookSettings))]
[JsonSerializable(typeof(McpServerSettings))]
internal partial class SettingsJsonContext : JsonSerializerContext
{
    /// <summary>This context, then the BCL types.</summary>
    public static IJsonTypeInfoResolver Resolver => field ??= JsonTypeInfoResolver.Combine(Default, CommonJsonContext.Default);
}
