using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeNinja.Cli;

// ACP protocolVersion 1. Accept only the implemented methods and fields. In particular,
// never turn an unrecognized session option (e.g. isolation) into a successful local run.
internal static class AcpProtocol
{
    internal const int Version = 1;

    internal static AcpResult Initialize(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("protocolVersion", out var version) ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetUInt16(out var requested) || requested < 1)
        {
            throw AcpFault.Parameters("Expected a protocolVersion between 1 and 65535.");
        }

        // Newer clients send their own initialization fields (e.g. v2 info and capabilities).
        // Ignore those offers and reply in v1 so the client can fall back before opening a session.
        if (requested == Version) ValidateV1Initialize(parameters);
        return new AcpResult(ProtocolVersion: Version, AgentCapabilities: new(true, new(false, false, false)),
            AgentInfo: new("codeninja", BuildInfo.Version), AuthMethods: []);
    }

    private static void ValidateV1Initialize(JsonElement parameters)
    {
        Fields(parameters, "protocolVersion", "clientCapabilities", "clientInfo", "_meta");
        if (parameters.TryGetProperty("clientCapabilities", out var capabilities)) ValidateCapabilities(capabilities);
        if (Optional(parameters, "clientInfo", JsonValueKind.Object, out var info))
        {
            Fields(info, "name", "version", "title", "_meta");
            RequiredString(info, "name");
            RequiredString(info, "version");
            Optional(info, "title", JsonValueKind.String, out _);
        }
    }

    // Offers do not request session settings or grant us client access. In particular,
    // ACP SDKs serialize auth.terminal by default and Zed advertises extensions in _meta.
    private static void ValidateCapabilities(JsonElement capabilities)
    {
        Fields(capabilities, "fs", "terminal", "auth", "session", "subagents", "plan", "elicitation", "_meta");
        Boolean(capabilities, "terminal");
        if (capabilities.TryGetProperty("fs", out var fs))
        {
            Fields(fs, "readTextFile", "writeTextFile", "_meta");
            Boolean(fs, "readTextFile");
            Boolean(fs, "writeTextFile");
        }
        if (capabilities.TryGetProperty("auth", out var auth))
        {
            Fields(auth, "terminal", "_meta");
            Boolean(auth, "terminal");
        }
        // Only these offers are nullable in v1.39.1. fs, auth and the booleans have
        // defaults when absent, not a null type. Never interpret the contents of _meta.
        if (Offer(capabilities, "session", out var session))
        {
            Offer(session, "compaction", out _);
            Offer(session, "notices", out _);
            if (Offer(session, "configOptions", out var config)) Offer(config, "boolean", out _);
        }
        Offer(capabilities, "subagents", out _);
        Offer(capabilities, "plan", out _);
        if (Offer(capabilities, "elicitation", out var elicitation))
        {
            Offer(elicitation, "form", out _);
            Offer(elicitation, "url", out _);
        }
    }

    private static bool Offer(JsonElement parent, string name, out JsonElement offer)
    {
        if (!Optional(parent, name, JsonValueKind.Object, out offer)) return false;
        Optional(offer, "_meta", JsonValueKind.Object, out _);
        return true;
    }

    internal static (string Cwd, string? SessionId) Open(JsonElement parameters, bool load)
    {
        Fields(parameters, "cwd", "mcpServers", "additionalDirectories", "configOptions", "systemPrompt", "sessionId");
        if (!load && parameters.TryGetProperty("sessionId", out _) ||
            parameters.TryGetProperty("systemPrompt", out var system) && system.ValueKind != JsonValueKind.Null ||
            !EmptyOrAbsent(parameters, "additionalDirectories") || !EmptyOrAbsent(parameters, "configOptions"))
        {
            throw AcpFault.Parameters("Client session configuration and additional directories are not supported.");
        }
        if (!parameters.TryGetProperty("mcpServers", out var servers) || servers.ValueKind != JsonValueKind.Array || servers.GetArrayLength() != 0)
        {
            throw AcpFault.Parameters("Send mcpServers: []; client-supplied servers are not supported.");
        }
        var cwd = RequiredString(parameters, "cwd");
        if (!Path.IsPathFullyQualified(cwd) || cwd.Contains('\0')) throw AcpFault.Parameters("Expected an absolute workspace cwd.");
        return (cwd, load ? SessionId(parameters) : null);
    }

    internal static (string SessionId, string Text) Prompt(JsonElement parameters)
    {
        Fields(parameters, "sessionId", "prompt");
        var sessionId = SessionId(parameters);
        if (!parameters.TryGetProperty("prompt", out var prompt) || prompt.ValueKind != JsonValueKind.Array)
        {
            throw AcpFault.Parameters();
        }
        var text = new StringBuilder();
        foreach (var block in prompt.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object) throw AcpFault.Parameters();
            if (Optional(block, "annotations", JsonValueKind.Object, out var annotations))
            {
                Fields(annotations, "audience", "lastModified", "priority");
                Optional(annotations, "lastModified", JsonValueKind.String, out _);
                Optional(annotations, "priority", JsonValueKind.Number, out _);
                if (Optional(annotations, "audience", JsonValueKind.Array, out var audience) &&
                    audience.EnumerateArray().Any(role => role.ValueKind != JsonValueKind.String || role.GetString() is not ("user" or "assistant")))
                {
                    throw AcpFault.Parameters();
                }
            }
            switch (RequiredString(block, "type"))
            {
                case "text":
                    Fields(block, "type", "text", "annotations");
                    if (!Optional(block, "text", JsonValueKind.String, out var part)) throw AcpFault.Parameters();
                    text.Append(part.GetString());
                    break;
                case "resource_link":
                    Fields(block, "type", "name", "uri", "description", "mimeType", "title", "size", "annotations");
                    Optional(block, "description", JsonValueKind.String, out _);
                    Optional(block, "mimeType", JsonValueKind.String, out _);
                    Optional(block, "title", JsonValueKind.String, out _);
                    if (Optional(block, "size", JsonValueKind.Number, out var size) && (!size.TryGetInt64(out var bytes) || bytes < 0))
                    {
                        throw AcpFault.Parameters("Expected a nonnegative resource size in bytes.");
                    }
                    // A link is a reference in the user's prompt, not permission to read/download
                    // anything. Actual access must go through the ordinary agent tools and gates.
                    var link = new AcpResourceReference(RequiredString(block, "name"), RequiredString(block, "uri"));
                    text.Append(JsonSerializer.Serialize(link, AcpJsonContext.Default.AcpResourceReference));
                    break;
                default:
                    throw AcpFault.Parameters("Only text and resource_link prompt blocks are supported.");
            }
        }
        var input = text.ToString();
        if (string.IsNullOrWhiteSpace(input)) throw AcpFault.Parameters("Prompt cannot be empty.");
        return (sessionId, input);
    }

    internal static string Cancel(JsonElement parameters)
    {
        // Extension metadata on a stop must never make cancellation a silent no-op.
        Fields(parameters, "sessionId", "_meta");
        return SessionId(parameters);
    }

    private static string SessionId(JsonElement parameters)
    {
        var id = RequiredString(parameters, "sessionId");
        if (!Guid.TryParse(id, out var guid) || guid.ToString() != id) throw AcpFault.Parameters("Invalid sessionId.");
        return id;
    }

    private static bool Optional(JsonElement value, string name, JsonValueKind kind, out JsonElement item)
    {
        if (!value.TryGetProperty(name, out item) || item.ValueKind == JsonValueKind.Null) return false;
        if (item.ValueKind != kind) throw AcpFault.Parameters();
        return true;
    }

    private static bool EmptyOrAbsent(JsonElement value, string name) =>
        !value.TryGetProperty(name, out var item) || item.ValueKind == JsonValueKind.Array && item.GetArrayLength() == 0;

    private static void Fields(JsonElement value, params ReadOnlySpan<string> allowed)
    {
        if (value.ValueKind != JsonValueKind.Object) throw AcpFault.Parameters();
        foreach (var property in value.EnumerateObject())
        {
            if (property.NameEquals("_meta"))
            {
                if (property.Value.ValueKind == JsonValueKind.Null) continue;
                if (property.Value.ValueKind != JsonValueKind.Object) throw AcpFault.Parameters();
                if (!property.Value.EnumerateObject().Any()) continue;
            }
            if (!allowed.Contains(property.Name)) throw AcpFault.Parameters("Unsupported ACP field or extension.");
        }
    }

    private static string RequiredString(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var item) || item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
        {
            throw AcpFault.Parameters();
        }
        return item.GetString()!;
    }

    private static void Boolean(JsonElement value, string name)
    {
        if (value.TryGetProperty(name, out var item) && item.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw AcpFault.Parameters();
        }
    }
}

// Messages here are fixed operator guidance, never exception or provider text.
internal sealed class AcpFault(int code, string message) : Exception(message)
{
    internal AcpError Error { get; } = new(code, message);
    internal static AcpFault Parameters(string message = "Invalid parameters.") => new(-32602, message);
    internal static AcpFault Busy() => new(-32001, "Session busy or already open. Finish the turn or close the other writer.");
    internal static AcpFault Unknown() => new(-32002, "Session not found in this workspace and trust context.");
    internal static AcpFault Credentials() => new(-32000,
        "Check the operator's provider credentials. Set the required environment variables or run codeninja login for ChatGPT, then restart ACP.");
    internal static AcpFault Configuration() => new(-32010,
        "Check operator settings, main profile, effort, prompt variant and harness. Restart ACP after correcting the configuration.");
}

internal sealed record AcpError(int Code, string Message);
internal sealed record AcpResponse([property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] JsonElement? Id,
    AcpResult? Result = null, AcpError? Error = null, string Jsonrpc = "2.0");
internal sealed record AcpResult(int? ProtocolVersion = null, AcpCapabilities? AgentCapabilities = null,
    AcpImplementation? AgentInfo = null, string[]? AuthMethods = null, string? SessionId = null, string? StopReason = null);
internal sealed record AcpCapabilities(bool LoadSession, AcpPromptCapabilities PromptCapabilities);
internal sealed record AcpPromptCapabilities(bool Image, bool Audio, bool EmbeddedContext);
internal sealed record AcpImplementation(string Name, string Version);
internal sealed record AcpNotification(AcpSessionUpdate Params, string Method = "session/update", string Jsonrpc = "2.0");
internal sealed record AcpSessionUpdate(string SessionId, AcpUpdate Update);
[JsonPolymorphic(TypeDiscriminatorPropertyName = "sessionUpdate")]
[JsonDerivedType(typeof(AcpAgentMessage), "agent_message_chunk")]
[JsonDerivedType(typeof(AcpUserMessage), "user_message_chunk")]
[JsonDerivedType(typeof(AcpToolCall), "tool_call")]
[JsonDerivedType(typeof(AcpToolUpdate), "tool_call_update")]
internal abstract record AcpUpdate;
internal sealed record AcpAgentMessage(AcpText Content) : AcpUpdate;
internal sealed record AcpUserMessage(AcpText Content) : AcpUpdate;
internal sealed record AcpText(string Text, string Type = "text");
internal sealed record AcpToolCall(string ToolCallId, string Title, string Kind, string Status = "in_progress") : AcpUpdate;
internal sealed record AcpToolUpdate(string ToolCallId, string Status, AcpToolContent[] Content) : AcpUpdate;
internal sealed record AcpToolContent(AcpText Content, string Type = "content");
internal sealed record AcpResourceReference(string Name, string Uri, string Type = "resource_link");

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AcpResourceReference))]
[JsonSerializable(typeof(AcpResponse))]
[JsonSerializable(typeof(AcpNotification))]
internal sealed partial class AcpJsonContext : JsonSerializerContext;
