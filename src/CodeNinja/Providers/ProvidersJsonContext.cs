using System.Text.Json.Serialization;

namespace CodeNinja.Providers;

/// <summary>
///     Source-generated metadata for Providers: the three protocol wire requests (Chat Completions, Anthropic Messages
///     and Responses), Anthropic replay entries, and the <c>provider</c> and <c>retry</c> diagnostics records.
/// </summary>
[JsonSerializable(typeof(ChatCompletionsRequest))]
[JsonSerializable(typeof(AnthropicRequest))]
[JsonSerializable(typeof(List<AnthropicRecordedEntry>))]
[JsonSerializable(typeof(ResponsesRequest))]
[JsonSerializable(typeof(ProviderCallRecord))]
[JsonSerializable(typeof(DiscardedAttempt))]
internal sealed partial class ProvidersJsonContext : JsonSerializerContext
{
    /// <summary>The diagnostics field settings (camelCase) with this context's metadata.</summary>
    public static ProvidersJsonContext Diagnostics { get; } = new(DiagnosticFields.CreateOptions());
}
