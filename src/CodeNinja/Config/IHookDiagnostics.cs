using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using CodeNinja.Utilities;

namespace CodeNinja.Config;

/// <summary>
///     Sink for hook diagnostic events (e.g. hook execution and configuration loading).
///     Owned by Config as a shared interface; Session's <c>DiagnosticsLog</c> implements it.
/// </summary>
public interface IHookDiagnostics
{
    /// <summary>
    ///     Records a diagnostic event of the given kind with the given fields, written in their order after <c>ts</c>,
    ///     <c>session</c> and <c>kind</c>. Field names are camelCase (Conventions, Logging).
    /// </summary>
    void Write(string kind, JsonObject fields);

    /// <summary>
    ///     Records a typed event, such as a Jev decision or a provider call, with the fields it writes itself. No default
    ///     body: a sink that routes on the record's type (MCP stderr de-duplication does) must see it, so every implementer
    ///     chooses, usually forwarding <see cref="IDiagnosticFields.ToJsonObject" />.
    /// </summary>
    void Write(string kind, IDiagnosticFields fields);
}

/// <summary>
///     A typed diagnostics record that writes its own fields. Reflection-based serialization is off
///     (<c>docs/native-aot.md</c>), so each record serializes itself through its component's metadata with
///     <see cref="DiagnosticFields.OptionsWith" />, which names the fields as every diagnostics line does.
/// </summary>
public interface IDiagnosticFields
{
    /// <summary>The record's fields, camelCase, in declaration order.</summary>
    JsonObject ToJsonObject();
}

/// <summary>The serializer settings of diagnostics fields.</summary>
public static class DiagnosticFields
{
    /// <summary>The serializer's web defaults (camelCase names, nulls written) with only the BCL types' metadata.</summary>
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web) { TypeInfoResolver = CommonJsonContext.Default };

    /// <summary><see cref="Options" /> with <paramref name="resolver" />'s metadata ahead of the BCL types.</summary>
    public static JsonSerializerOptions OptionsWith(IJsonTypeInfoResolver resolver)
    {
        return new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = JsonTypeInfoResolver.Combine(resolver, CommonJsonContext.Default) };
    }

    /// <summary><paramref name="value" />'s properties as diagnostics fields, through <paramref name="typeInfo" />.</summary>
    public static JsonObject From<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        return JsonSerializer.SerializeToNode(value, typeInfo) as JsonObject ?? new JsonObject();
    }
}
