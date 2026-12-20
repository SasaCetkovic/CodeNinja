using System.Text.Json.Serialization;

namespace CodeNinja.Search;

/// <summary>Source-generated metadata for the Search records that are serialized: the <c>search.rerank</c> state and choice.</summary>
[JsonSerializable(typeof(SearchRerankPoint.State))]
[JsonSerializable(typeof(SearchRerankChoice))]
internal sealed partial class SearchJsonContext : JsonSerializerContext
{
    /// <summary>The decision request context (relaxed escaping).</summary>
    public static SearchJsonContext Wire { get; } = new(JsonText.CreateRelaxedOptions());

    /// <summary>The diagnostics context (camelCase).</summary>
    public static SearchJsonContext Diagnostics { get; } = new(DiagnosticFields.CreateOptions());
}
