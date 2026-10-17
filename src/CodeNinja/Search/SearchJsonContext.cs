using System.Text.Json;
using System.Text.Json.Serialization;
using CodeNinja.Config;
using CodeNinja.Jev;

namespace CodeNinja.Search;

/// <summary>Source-generated metadata for the Search records that are serialized: the <c>search.rerank</c> state and choice.</summary>
[JsonSerializable(typeof(SearchRerankPoint.State))]
[JsonSerializable(typeof(SearchRerankChoice))]
internal sealed partial class SearchJsonContext : JsonSerializerContext
{
    /// <summary>The Jev wire options with this context's metadata.</summary>
    public static JsonSerializerOptions Wire => field ??= JevWire.OptionsWith(Default);

    /// <summary>The diagnostics field settings with this context's metadata.</summary>
    public static JsonSerializerOptions Diagnostics => field ??= DiagnosticFields.OptionsWith(Default);
}
