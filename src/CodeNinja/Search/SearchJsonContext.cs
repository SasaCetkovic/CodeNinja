using System.Text.Json.Serialization;

namespace CodeNinja.Search;

[JsonSerializable(typeof(SearchRerankPoint.State))]
[JsonSerializable(typeof(SearchRerankChoice))]
internal sealed partial class SearchJsonContext : JsonSerializerContext
{
    public static SearchJsonContext Wire { get; } = new(JsonText.CreateRelaxedOptions());

    public static SearchJsonContext Diagnostics { get; } = new(DiagnosticFields.CreateOptions());
}
