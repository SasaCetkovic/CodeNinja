using System.Text.Json.Serialization;

namespace CodeNinja.Config;

public record HandoffSettings([property: JsonPropertyName("testCommands")] IReadOnlyList<string>? TestCommands = null)
{
    public static readonly IReadOnlyList<string> DefaultTestCommands =
        ["dotnet test", "npm test", "pytest", "go test", "cargo test"];
}
