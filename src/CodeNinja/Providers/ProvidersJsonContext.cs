using System.Text.Json.Serialization;

namespace CodeNinja.Providers;

[JsonSerializable(typeof(ChatCompletionsRequest))]
[JsonSerializable(typeof(AnthropicRequest))]
[JsonSerializable(typeof(List<AnthropicRecordedEntry>))]
[JsonSerializable(typeof(ResponsesRequest))]
[JsonSerializable(typeof(ProviderCallRecord))]
[JsonSerializable(typeof(DiscardedAttempt))]
internal sealed partial class ProvidersJsonContext : JsonSerializerContext
{
    public static ProvidersJsonContext Diagnostics { get; } = new(DiagnosticFields.CreateOptions());
}
