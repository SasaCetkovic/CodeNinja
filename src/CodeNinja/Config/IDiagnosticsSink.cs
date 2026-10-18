using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using CodeNinja.Utilities;

namespace CodeNinja.Config;

/// <summary>
///     Where diagnostics events end up: Session's <c>DiagnosticsLog</c>, one session's <c>.log.jsonl</c>, and the
///     <c>SessionLogContext</c> that owns it. Producers never write to a sink: they log <see cref="DiagnosticEvents" />
///     through an <c>ILogger</c>, and Session's <c>SessionLogProvider</c> hands each event to the context of the log scope
///     it was logged in (<see cref="DiagnosticState.WriteTo{TState}" />).
/// </summary>
public interface IDiagnosticsSink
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

/// <summary>
///     A record a session log keeps once per <see cref="OncePerLogKey" />, however often it is logged, such as MCP stderr
///     (once per server): the first of a key in a log file is written, the others are dropped.
/// </summary>
public interface IOncePerLogFields : IDiagnosticFields
{
    /// <summary>What makes two records the same, within the record's kind.</summary>
    string OncePerLogKey { get; }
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
