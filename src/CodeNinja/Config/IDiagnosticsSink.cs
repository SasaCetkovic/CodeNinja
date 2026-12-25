using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace CodeNinja.Config;

// Producers must use ILogger so the log scope selects the right session.
public interface IDiagnosticsSink
{
    void Write(string kind, JsonObject fields);

    // A default conversion to JSON would hide the record type needed for MCP stderr deduplication.
    void Write(string kind, IDiagnosticFields fields);
}

// Reflection-based serialization is disabled for Native AOT, so each component supplies its own metadata.
public interface IDiagnosticFields
{
    JsonObject ToJsonObject();
}

public interface IOncePerLogFields : IDiagnosticFields
{
    string OncePerLogKey { get; }
}

public static class DiagnosticFields
{
    public static JsonSerializerOptions CreateOptions()
    {
        return new JsonSerializerOptions(JsonSerializerDefaults.Web);
    }

    public static JsonObject From<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        return JsonSerializer.SerializeToNode(value, typeInfo) as JsonObject ?? new JsonObject();
    }
}
