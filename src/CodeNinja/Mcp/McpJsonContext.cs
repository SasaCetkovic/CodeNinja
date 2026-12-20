using System.Text.Json.Serialization;

namespace CodeNinja.Mcp;

/// <summary>Source-generated metadata for MCP diagnostics records.</summary>
[JsonSerializable(typeof(McpStderrDiagnostic))]
internal sealed partial class McpJsonContext : JsonSerializerContext
{
    /// <summary>CamelCase diagnostics context.</summary>
    public static McpJsonContext Diagnostics { get; } = new(DiagnosticFields.CreateOptions());
}
