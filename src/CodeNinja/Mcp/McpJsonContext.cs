using System.Text.Json.Serialization;

namespace CodeNinja.Mcp;

[JsonSerializable(typeof(McpStderrDiagnostic))]
internal sealed partial class McpJsonContext : JsonSerializerContext
{
    public static McpJsonContext Diagnostics { get; } = new(DiagnosticFields.CreateOptions());
}
