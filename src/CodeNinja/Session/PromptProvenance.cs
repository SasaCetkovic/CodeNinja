using System.Text.Json;
using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

/// <summary>Local recall metadata for a committed prompt; providers use the message content, not these properties.</summary>
public sealed class PromptProvenance
{
    private const string _PromptStart = "cn.promptStart";
    private const string _SyntheticOrigin = "cn.syntheticOrigin";
    private const string _EditorInput = "cn.editorInput";
    private const string _Steers = "cn.steers";
    internal const string DeferredAgent = "cn.deferredAgent";
    internal const string SettledAgents = "cn.settledAgents";

    private JsonElement? Settled { get; init; }

    private readonly string? _origin;
    private readonly string? _editorInput;
    private readonly string[]? _steers;

    private PromptProvenance(string? origin = null, string? editorInput = null, string[]? steers = null)
    {
        _origin = origin;
        _editorInput = editorInput;
        _steers = steers;
    }

    // Slash commands can expand to a different prompt, but recall needs the submitted line.
    internal static PromptProvenance FromEditor(string input) => new(editorInput: input);
    internal bool IsOperatorPrompt => _origin == null;

    internal static PromptProvenance Synthetic(string origin) => new(origin: origin);

    internal static PromptProvenance Steering(string[] steers) => new(origin: "steer", steers: steers);

    internal static PromptProvenance AgentResults(Dictionary<string, string> settled, string[]? steers) =>
        new(origin: steers == null ? "agent-results" : "steer", steers: steers) { Settled = MeaiJson.ToElement(settled) };

    internal static void RecordPrompt(ChatMessage message, int promptStart, string prompt, PromptProvenance? provenance)
    {
        var properties = message.AdditionalProperties ??= new AdditionalPropertiesDictionary();
        properties[_PromptStart] = MeaiJson.ToElement(promptStart);
        if (provenance?._origin is { } origin)
        {
            properties[_SyntheticOrigin] = origin;
        }

        if (provenance?._editorInput is { } input && input != prompt)
        {
            properties[_EditorInput] = input;
        }

        if (provenance?.Settled is { } settled) properties[SettledAgents] = settled;

        if (provenance?._steers is { } steers)
        {
            RecordSteers(message, steers);
        }
    }

    internal static void RecordSteers(ChatMessage message, string[] steers)
    {
        if (steers.Length > 0)
        {
            (message.AdditionalProperties ??= new AdditionalPropertiesDictionary())[_Steers] = MeaiJson.ToElement(steers);
        }
    }

    /// <summary>False for legacy messages. With provenance, null means the prompt was not composed by the editor.</summary>
    internal static bool TryGetEditorInput(ChatMessage message, out string? input)
    {
        input = null;
        if (!TryGetPromptStart(message, out var offset))
        {
            return false;
        }

        var props = message.AdditionalProperties!;
        if (!props.ContainsKey(_SyntheticOrigin) && !props.ContainsKey(SettledAgents))
        {
            props.TryGetValue(_EditorInput, out var editorInput);
            input = editorInput switch
            {
                string text => text,
                JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
                _ => message.Text[offset..]
            };
        }

        return true;
    }

    internal static bool TryGetPromptStart(ChatMessage message, out int offset)
    {
        offset = 0;
        return message.AdditionalProperties is { } props && props.TryGetValue(_PromptStart, out var value) &&
               value is JsonElement { ValueKind: JsonValueKind.Number } start &&
               start.TryGetInt32(out offset) && offset >= 0 && offset <= message.Text.Length;
    }

    // A corrupt marker is not a legacy prompt, and an unknown synthetic source is not an operator.
    internal static bool HasMarkers(ChatMessage message) => message.AdditionalProperties is { } props &&
        (props.ContainsKey(_PromptStart) || props.ContainsKey(_EditorInput) || props.ContainsKey(_SyntheticOrigin) || props.ContainsKey(_Steers) || props.ContainsKey(SettledAgents));

    internal static bool TryGetTurnSource(ChatMessage message, out string? input, out string? origin)
    {
        origin = null;
        if (!TryGetEditorInput(message, out input))
        {
            return false;
        }

        var props = message.AdditionalProperties!;
        if (input != null)
        {
            return !string.IsNullOrWhiteSpace(input) && !props.ContainsKey(_Steers) &&
                   (!props.TryGetValue(_EditorInput, out var editor) || editor is string or JsonElement { ValueKind: JsonValueKind.String });
        }

        if (!props.TryGetValue(_SyntheticOrigin, out var source)) return false;
        origin = source switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            _ => null
        };
        return !props.ContainsKey(_EditorInput) && origin is "stop" or "steer" or "agent-results" or "goal-continuation" or "plan-approval" or
            "chat-wake" or "handoff-notes" or "handoff-continuation";
    }

    internal static IEnumerable<string> GetSteers(ChatMessage message)
    {
        if (message.AdditionalProperties?.TryGetValue(_Steers, out var value) != true ||
            value is not JsonElement { ValueKind: JsonValueKind.Array } array)
        {
            yield break;
        }

        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } text && !string.IsNullOrWhiteSpace(text))
            {
                yield return text.ReplaceLineEndings("\n");
            }
        }
    }
}
