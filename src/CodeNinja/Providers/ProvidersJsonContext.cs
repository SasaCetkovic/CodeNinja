using System.Text.Json;
using System.Text.Json.Serialization;
using CodeNinja.Config;

namespace CodeNinja.Providers;

/// <summary>
///     Source-generated metadata for the Providers records that are serialized: the <c>provider</c> and <c>retry</c>
///     diagnostics records. Request bodies are built as JSON nodes and need none.
/// </summary>
[JsonSerializable(typeof(ProviderCallRecord))]
[JsonSerializable(typeof(DiscardedAttempt))]
internal sealed partial class ProvidersJsonContext : JsonSerializerContext
{
    /// <summary>The diagnostics field settings with this context's metadata.</summary>
    public static JsonSerializerOptions Diagnostics => field ??= DiagnosticFields.OptionsWith(Default);
}
