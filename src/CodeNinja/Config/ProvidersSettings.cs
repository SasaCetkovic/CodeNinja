using System.Text.Json.Serialization;

namespace CodeNinja.Config;

/// <summary>
///     Settings of the providers component (<c>providers.*</c>).
/// </summary>
public record ProvidersSettings([property: JsonPropertyName("maxRepairs")] int? MaxRepairs = null)
{
    /// <summary>
    ///     Re-requests of a malformed tool-call attempt when <c>providers.maxRepairs</c> is unset.
    /// </summary>
    public const int DefaultMaxRepairs = 2;
}
