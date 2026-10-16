using System.Text.Json.Serialization;

namespace CodeNinja.Config;

/// <summary>
///     Settings of <c>/handoff</c> (<c>handoff.*</c>). <c>TestCommands</c> (<c>handoff.testCommands</c>) are the
///     commands whose latest <c>Bash</c> or <c>PowerShell</c> run the handoff file shows as its test output: an array of
///     non-empty strings, <see cref="DefaultTestCommands" /> when unset. A command matches an entry that appears in it with a
///     word boundary on both sides. A higher layer's list replaces the lower one.
/// </summary>
public record HandoffSettings([property: JsonPropertyName("testCommands")] IReadOnlyList<string>? TestCommands = null)
{
    /// <summary>
    ///     The test commands a handoff looks for when <c>handoff.testCommands</c> is unset.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultTestCommands =
        ["dotnet test", "npm test", "pytest", "go test", "cargo test"];
}
