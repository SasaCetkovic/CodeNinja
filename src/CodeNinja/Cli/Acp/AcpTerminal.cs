using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

// Only the typed callbacks below feed ACP. Terminal writes may contain diagnostics,
// spinners, discarded responses or private thoughts and are deliberately not forwarded.
internal sealed partial class AcpTerminal(Action<AcpSessionUpdate> send) : ITerminal
{
    private const int TextLimit = 16384;
    private string? _sessionId;

    internal void Bind(string id) => _sessionId = id;
    private void Emit(AcpUpdate update) => send(new(_sessionId!, update));

    public int Width => 100;
    public bool RendersToolActivity => false;
    public bool ReasoningVisible { get; set; }
    public string? ReadLine() => null;
    public void Write(string text) { }
    public void WriteLine(string? line = null) { }
    public void WriteReasoningDelta(string delta) { }
    public void CollapseReasoning(TimeSpan duration) { }
    public void WriteToolActivity(string lines) { }
    public void WriteRetry(string reason) { }
    public void WriteError(string error) { }
    public IDisposable RegisterTurnCancellation(CancellationTokenSource cts) => NoOpDisposable.Instance;

    public void ResponseCompleted(string text, string? reasoning) => Message(text, user: false);

    private void Message(string text, bool user)
    {
        var clean = Clean(text);
        for (var start = 0; start < clean.Length;)
        {
            var end = SafeEnd(clean, start + TextLimit);
            var block = new AcpText(clean[start..end]);
            Emit(user ? new AcpUserMessage(block) : new AcpAgentMessage(block));
            start = end;
        }
    }

    internal void Started(ToolCallStarted call) => Start(call.Context.CallContent.CallId, call.Function.Name);

    internal void Completed(ToolCallCompleted call)
    {
        var id = call.Context.CallContent.CallId;
        if (!call.Started) Start(id, call.Function.Name);
        Finish(id, Body(call.Context.CallContent, call.Result), call.Outcome == ToolCallOutcome.Succeeded);
    }

    private static string Body(FunctionCallContent? call, string text)
    {
        if (call?.AdditionalProperties?.TryGetValue(ToolInvoker.ResultBodyLength, out var value) == true &&
            value is JsonElement { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var length) &&
            length >= 0 && length < text.Length)
        {
            return text[..SafeEnd(text, length)];
        }

        return text;
    }

    public void CallNotExecuted(FunctionCallContent call)
    {
        Start(call.CallId, call.Name);
        Finish(call.CallId, TurnLoop.NotExecutedResult, false);
    }

    private void Start(string id, string name)
    {
        var kind = name switch
        {
            "Read" => "read",
            "Write" or "Edit" => "edit",
            "Delete" => "delete",
            "Glob" or "Grep" or "Search" or "Symbols" => "search",
            "Verify" => "execute",
            _ when Shells.IsTool(name) => "execute",
            _ => "other"
        };
        Emit(new AcpToolCall(WireId(id), DisplayText.Safe(name), kind));
    }

    private void Finish(string id, string result, bool success)
    {
        // Error strings can carry verbatim exception details or hook instructions.
        var text = success ? Clean(result) : "Tool blocked, skipped or failed.";
        const string suffix = "\n[truncated]";
        if (text.Length > TextLimit) text = text[..SafeEnd(text, TextLimit - suffix.Length)] + suffix;
        Emit(new AcpToolUpdate(WireId(id), success ? "completed" : "failed", [new(new(text))]));
    }

    private static int SafeEnd(string text, int limit) =>
        limit >= text.Length ? text.Length : limit > 0 && char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;

    internal void Replay(IReadOnlyList<ChatMessage> transcript, CancellationToken cancellationToken)
    {
        var pending = new Dictionary<string, FunctionCallContent>(StringComparer.Ordinal);
        foreach (var message in transcript)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (message.Role == ChatRole.User && PromptProvenance.TryGetEditorInput(message, out var input) && input != null)
            {
                Message(input, user: true);
            }
            else if (message.Role == ChatRole.Assistant)
            {
                foreach (var content in message.Contents)
                {
                    if (content is TextContent text) Message(text.Text, user: false);
                    if (content is FunctionCallContent call)
                    {
                        pending[call.CallId] = call;
                        Start(call.CallId, ReplayName(call));
                    }
                }
            }
            else if (message.Role == ChatRole.Tool)
            {
                foreach (var result in message.Contents.OfType<FunctionResultContent>())
                {
                    var text = result.Result switch
                    {
                        string value => value,
                        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
                        _ => null
                    };
                    pending.Remove(result.CallId, out var call);
                    var success = call?.AdditionalProperties?.ContainsKey(ToolInvoker.PostToolUseBlocked) != true && result.Exception == null && text != null &&
                        !text.StartsWith("error:", StringComparison.OrdinalIgnoreCase) &&
                        !text.StartsWith("tool call blocked:", StringComparison.OrdinalIgnoreCase);
                    Finish(result.CallId, Body(call, text ?? ""), success);
                }
            }
            if (message.Role == ChatRole.User || message.Role == ChatRole.Tool)
            {
                foreach (var steer in PromptProvenance.GetSteers(message)) Message(steer, user: true);
            }
        }
    }

    // Only a resolved operation is a title. Do not copy raw arguments from a failed envelope.
    private static string ReplayName(FunctionCallContent call) =>
        call.Name == McpTools.CallName && call.AdditionalProperties?.TryGetValue(ToolInvoker.ResolvedMcpAlias, out var alias) == true &&
        alias is JsonElement { ValueKind: JsonValueKind.String } resolved ? resolved.GetString()! : call.Name;

    // Preserve normal call IDs verbatim. Escape control characters without collisions on replay.
    private static string WireId(string id) => id.StartsWith('~') || id.Any(char.IsControl)
        ? "~" + Convert.ToBase64String(Encoding.UTF8.GetBytes(id)) : id;

    [GeneratedRegex(@"(?:\x1B\[|\x9B)[0-?]*[ -/]*[@-~]|[\x00-\x08\x0B-\x1F\x7F-\x9F]")]
    private static partial Regex TerminalControls();

    private static string Clean(string text) => TerminalControls().Replace(text.ReplaceLineEndings("\n"), "");
}
