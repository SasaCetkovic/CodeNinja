using System.Text.Json;
using System.Text.Json.Serialization;
using CodeNinja.Decisions;

namespace CodeNinja.Search;

/// <summary>Source-generated metadata for the Search records that are serialized: the <c>search.rerank</c> state and choice.</summary>
[JsonSerializable(typeof(SearchRerankPoint.State))]
[JsonSerializable(typeof(SearchRerankChoice))]
internal sealed partial class SearchJsonContext : JsonSerializerContext
{
    /// <summary>The decision request options with this context's metadata.</summary>
    public static JsonSerializerOptions Wire => field ??= DecisionJson.OptionsWith(Default);

    /// <summary>The diagnostics field settings with this context's metadata.</summary>
    public static JsonSerializerOptions Diagnostics => field ??= DiagnosticFields.OptionsWith(Default);
}
