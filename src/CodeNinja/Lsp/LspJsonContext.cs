using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeNinja.Lsp;

internal sealed record JsonRpcRequestEnvelope(
    [property: JsonPropertyName("jsonrpc")] string JsonRpc,
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("method")] string Method,
    [property: JsonPropertyName("params"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Params);

internal sealed record JsonRpcNotificationEnvelope(
    [property: JsonPropertyName("jsonrpc")] string JsonRpc,
    [property: JsonPropertyName("method")] string Method,
    [property: JsonPropertyName("params"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Params);

internal sealed record JsonRpcErrorBody(
    [property: JsonPropertyName("code")] int Code,
    [property: JsonPropertyName("message")] string Message);

[JsonPolymorphic]
[JsonDerivedType(typeof(JsonRpcSuccessResponse))]
[JsonDerivedType(typeof(JsonRpcErrorResponse))]
internal closed record JsonRpcResponseEnvelope(
    [property: JsonPropertyName("jsonrpc")] string JsonRpc,
    [property: JsonPropertyName("id")] JsonElement Id);

internal sealed record JsonRpcSuccessResponse(
    string JsonRpc,
    JsonElement Id,
    [property: JsonPropertyName("result")] JsonElement? Result) : JsonRpcResponseEnvelope(JsonRpc, Id);

internal sealed record JsonRpcErrorResponse(
    string JsonRpc,
    JsonElement Id,
    [property: JsonPropertyName("error")] JsonRpcErrorBody Error) : JsonRpcResponseEnvelope(JsonRpc, Id);

// ---- Typed LSP request / notification parameters and replies ----

public sealed record LspEmptyObject;

public sealed record LspCancelParams(long Id);

public sealed record LspTextDocumentIdentifier(string Uri);

public sealed record LspVersionedTextDocumentIdentifier(string Uri, int Version);

public sealed record LspTextDocumentItem(string Uri, string LanguageId, int Version, string Text);

public sealed record LspPositionParam(int Line, int Character);

public sealed record LspTextDocumentPositionParams(LspTextDocumentIdentifier TextDocument, LspPositionParam Position);

public sealed record LspReferenceContext(bool IncludeDeclaration);

public sealed record LspReferenceParams(LspTextDocumentIdentifier TextDocument, LspPositionParam Position, LspReferenceContext Context);

public sealed record LspDocumentSymbolParams(LspTextDocumentIdentifier TextDocument);

public sealed record LspWorkspaceSymbolParams(string? Query);

public sealed record LspCallHierarchyItemParams(JsonElement Item);

public sealed record LspDidOpenParams(LspTextDocumentItem TextDocument);

public sealed record LspTextDocumentContentChange(string Text);

public sealed record LspDidChangeParams(LspVersionedTextDocumentIdentifier TextDocument, LspTextDocumentContentChange[] ContentChanges);

public sealed record LspDidCloseParams(LspTextDocumentIdentifier TextDocument);

public sealed record LspFileEvent(string Uri, int Type);

public sealed record LspDidChangeWatchedFilesParams(List<LspFileEvent> Changes);

public sealed record LspApplyEditReply(bool Applied);

public sealed record LspClientInfo(string Name);

public sealed record LspWorkspaceFolder(string Uri, string Name);

public sealed record LspGeneralCapabilities(string[] PositionEncodings);

public sealed record LspWindowCapabilities(bool WorkDoneProgress);

public sealed record LspDidChangeWatchedFilesCapabilities(bool DynamicRegistration, bool RelativePatternSupport);

public sealed record LspWorkspaceCapabilities(
    bool Configuration,
    LspDidChangeWatchedFilesCapabilities DidChangeWatchedFiles,
    LspEmptyObject Symbol,
    bool ApplyEdit);

public sealed record LspSynchronizationCapabilities(bool DidSave, bool WillSave);

public sealed record LspLinkCapabilities(bool LinkSupport);

public sealed record LspHoverCapabilities(string[] ContentFormat);

public sealed record LspDocumentSymbolCapabilities(bool HierarchicalDocumentSymbolSupport);

public sealed record LspTextDocumentCapabilities(
    LspSynchronizationCapabilities Synchronization,
    LspLinkCapabilities Definition,
    LspLinkCapabilities Implementation,
    LspEmptyObject References,
    LspHoverCapabilities Hover,
    LspDocumentSymbolCapabilities DocumentSymbol,
    LspEmptyObject CallHierarchy);

public sealed record LspClientCapabilities(
    LspGeneralCapabilities General,
    LspWindowCapabilities Window,
    LspWorkspaceCapabilities Workspace,
    LspTextDocumentCapabilities TextDocument);

public sealed record LspInitializeParams(
    int ProcessId,
    LspClientInfo ClientInfo,
    string RootUri,
    string RootPath,
    LspWorkspaceFolder[] WorkspaceFolders,
    LspClientCapabilities Capabilities);

/// <summary>Source-generated serialization metadata for JSON-RPC 2.0 envelopes and all LSP parameter/reply payloads.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(JsonRpcRequestEnvelope))]
[JsonSerializable(typeof(JsonRpcNotificationEnvelope))]
[JsonSerializable(typeof(JsonRpcResponseEnvelope))]
[JsonSerializable(typeof(LspEmptyObject))]
[JsonSerializable(typeof(LspCancelParams))]
[JsonSerializable(typeof(LspInitializeParams))]
[JsonSerializable(typeof(LspDidOpenParams))]
[JsonSerializable(typeof(LspDidChangeParams))]
[JsonSerializable(typeof(LspDidCloseParams))]
[JsonSerializable(typeof(LspDidChangeWatchedFilesParams))]
[JsonSerializable(typeof(LspTextDocumentPositionParams))]
[JsonSerializable(typeof(LspReferenceParams))]
[JsonSerializable(typeof(LspDocumentSymbolParams))]
[JsonSerializable(typeof(LspWorkspaceSymbolParams))]
[JsonSerializable(typeof(LspCallHierarchyItemParams))]
[JsonSerializable(typeof(LspApplyEditReply))]
[JsonSerializable(typeof(JsonElement[]))]
internal sealed partial class LspJsonContext : JsonSerializerContext;
