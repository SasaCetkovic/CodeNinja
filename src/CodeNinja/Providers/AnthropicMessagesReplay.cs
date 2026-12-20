using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace CodeNinja.Providers;

/// <summary>
///     How assistant history and tool results become content blocks, and how a response's block order is recorded in
///     <see cref="TextReasoningContent.ProtectedData" /> and replayed.
///     The protected data is one JSON array of the response's blocks in arrival order: each <c>thinking</c> and
///     <c>redacted_thinking</c> block exactly as it arrived, a stub <c>{"type":"text","length":n}</c> for a text block (n
///     counts the UTF-16 chars of its streamed text) and a stub <c>{"type":"tool_use"}</c> for a tool_use block. A
///     signature is bound to the exact prefix, so the replay walks that order: the message's text is split by the stub
///     lengths, and the calls take the tool_use stubs by position. Data without stubs (sessions written before stubs were
///     recorded) replays in the old order: thinking, text, tool_use.
/// </summary>
public sealed partial class AnthropicMessagesClient
{
    private const string _TypeField = "type";
    private const string _LengthField = "length";
    private const string _TextType = "text";
    private const string _ToolUseType = "tool_use";

    private static List<AnthropicContentBlock> AssistantBlocks(ChatMessage message, bool inCurrentTurn, string origin)
    {
        // The raw thinking blocks, exactly as received and in the recorded order, only back to the origin that produced
        // them. Readable reasoning text is never sent on its own.
        if (inCurrentTurn && ProtocolClientSupport.HasOrigin(message, origin))
        {
            return ReplayedBlocks(message);
        }

        // No signature is at stake: text, then the calls.
        List<AnthropicContentBlock> blocks = [TextBlock(ProtocolClientSupport.ExtractText(message))];
        blocks.AddRange(message.Contents.OfType<FunctionCallContent>().Select(ToolUseBlock));

        return blocks;
    }

    private static List<AnthropicContentBlock> ToolBlocks(ChatMessage message)
    {
        var blocks = message.Contents.OfType<FunctionResultContent>()
            .Select(result => (AnthropicContentBlock)new AnthropicToolResultBlock(WireId(result.CallId), ProtocolClientSupport.ToolResultText(result)))
            .ToList();

        // A tool message without results has no call to answer; its text still reaches the model.
        if (blocks.Count == 0)
        {
            blocks.Add(TextBlock(ProtocolClientSupport.ExtractText(message)));
        }

        return blocks;
    }

    /// <summary>
    ///     A call id as the API accepts it (<c>^[a-zA-Z0-9_-]+$</c>): unchanged when it already matches, else each other
    ///     character replaced by <c>_</c> plus a short hash of the original, so ids from another provider (Kimi's
    ///     <c>functions.Read:0</c>) stay distinct and map the same way on every request, for the call and its result alike.
    /// </summary>
    private static string WireId(string callId)
    {
        if (ProtocolClientSupport.IsValidId(callId))
        {
            return callId;
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(callId)))[..8];

        return ProtocolClientSupport.ReplaceInvalidIdChars(callId) + "_" + hash;
    }

    private static AnthropicTextBlock TextBlock(string text)
    {
        return new AnthropicTextBlock(text);
    }

    /// <summary>
    ///     The blocks of an assistant message whose thinking goes back: in the recorded order when the protected data has
    ///     stubs, else thinking, then text, then the calls.
    /// </summary>
    private static List<AnthropicContentBlock> ReplayedBlocks(ChatMessage message)
    {
        var recorded = new List<RecordedBlock>();
        foreach (var reasoning in message.Contents.OfType<TextReasoningContent>())
        {
            ReadRecorded(recorded, reasoning.ProtectedData);
        }

        var text = ProtocolClientSupport.ExtractText(message);
        var calls = message.Contents.OfType<FunctionCallContent>().ToList();
        if (recorded.Any(r => r is not RecordedThinking))
        {
            return OrderedBlocks(recorded, text, calls);
        }

        var blocks = recorded.OfType<RecordedThinking>().Select(r => (AnthropicContentBlock)r.Block).ToList();
        blocks.Add(TextBlock(text));
        blocks.AddRange(calls.Select(ToolUseBlock));

        return blocks;
    }

    /// <summary>
    ///     The blocks in the recorded order. The text is split by the text stubs' lengths when they sum to its length;
    ///     otherwise all of it goes at the first text stub and later ones give nothing. With no text stub it goes before the
    ///     first tool_use block, as in the old order. Calls take the tool_use stubs in position order; calls left over go last.
    /// </summary>
    private static List<AnthropicContentBlock> OrderedBlocks(List<RecordedBlock> recorded, string text, List<FunctionCallContent> calls)
    {
        var blocks = new List<AnthropicContentBlock>();
        var lengths = recorded.OfType<RecordedText>().Select(r => r.Length).ToList();
        var split = lengths.Count > 0 && lengths.All(l => l.HasValue) && lengths.Sum(l => (long)l.GetValueOrDefault()) == text.Length;

        // Without a text stub the text has no recorded place; it is placed as if a stub came before the first tool_use.
        var textSent = false;
        var offset = 0;
        var nextCall = 0;
        foreach (var block in recorded)
        {
            switch (block)
            {
                case RecordedThinking thinking:
                    blocks.Add(thinking.Block);

                    break;

                // When split, every text stub has a length.
                case RecordedText { Length: { } length } when split:
                    blocks.Add(TextBlock(text.Substring(offset, length)));
                    offset += length;

                    break;

                case RecordedText when !textSent:
                    blocks.Add(TextBlock(text));
                    textSent = true;

                    break;

                case RecordedToolUse:
                    if (lengths.Count == 0 && !textSent)
                    {
                        blocks.Add(TextBlock(text));
                        textSent = true;
                    }

                    if (nextCall < calls.Count)
                    {
                        blocks.Add(ToolUseBlock(calls[nextCall++]));
                    }

                    break;
            }
        }

        if (lengths.Count == 0 && !textSent)
        {
            blocks.Add(TextBlock(text));
        }

        blocks.AddRange(calls.Skip(nextCall).Select(ToolUseBlock));

        return blocks;
    }

    /// <summary>
    ///     Adds each recorded block of <paramref name="protectedData" /> (the JSON array this client emitted) to
    ///     <paramref name="recorded" />: thinking blocks with their value unchanged, and the text and tool_use stubs. Data that
    ///     is not such an array, and entries of any other type, are left out.
    /// </summary>
    private static void ReadRecorded(List<RecordedBlock> recorded, string? protectedData)
    {
        if (string.IsNullOrWhiteSpace(protectedData))
        {
            return;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(protectedData);
        }
        catch (JsonException)
        {
            return;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty(_TypeField, out var type) ||
                    type.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                switch (type.GetString())
                {
                    case "thinking" or "redacted_thinking":
                        recorded.Add(new RecordedThinking(new AnthropicRawBlock { Fields = CopyFields(item) }));

                        break;

                    case _TextType:
                        recorded.Add(new RecordedText(StubLength(item)));

                        break;

                    case _ToolUseType:
                        recorded.Add(new RecordedToolUse());

                        break;
                }
            }
        }
    }

    /// <summary>Copies every top-level property of a JSON object into a detached dictionary.</summary>
    private static Dictionary<string, JsonElement> CopyFields(JsonElement obj)
    {
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in obj.EnumerateObject())
        {
            fields[property.Name] = property.Value.Clone();
        }

        return fields;
    }

    /// <summary>A text stub's length; null when it has none or it is not a non-negative integer.</summary>
    private static int? StubLength(JsonElement stub)
    {
        return stub.TryGetProperty(_LengthField, out var value) &&
               value.ValueKind == JsonValueKind.Number &&
               value.TryGetInt32(out var length) &&
               length >= 0
            ? length
            : null;
    }

    private static AnthropicToolUseBlock ToolUseBlock(FunctionCallContent call)
    {
        return new AnthropicToolUseBlock(WireId(call.CallId), call.Name, InputObject(call));
    }

    /// <summary>A call's arguments as the JSON object <c>tool_use.input</c> must be; <c>{}</c> when they are not one.</summary>
    private static JsonElement InputObject(FunctionCallContent call)
    {
        if (call.Arguments != null)
        {
            return MeaiJson.ArgumentsToElement(call.Arguments);
        }

        if (call.RawRepresentation is string rawArguments && !string.IsNullOrWhiteSpace(rawArguments))
        {
            try
            {
                var parsed = JsonElement.Parse(rawArguments);
                if (parsed.ValueKind == JsonValueKind.Object)
                {
                    return parsed;
                }
            }
            catch (JsonException)
            {
                // Arguments that never parsed have no object to send.
            }
        }

        return JsonValues.EmptyObject;
    }

    /// <summary>One entry of recorded protected data: a thinking block, a text stub or a tool_use stub.</summary>
    private closed record RecordedBlock;

    /// <summary>A <c>thinking</c> or <c>redacted_thinking</c> block, its value unchanged.</summary>
    private sealed record RecordedThinking(AnthropicRawBlock Block) : RecordedBlock;

    /// <summary>A text stub, with its length when it is valid.</summary>
    private sealed record RecordedText(int? Length) : RecordedBlock;

    /// <summary>A tool_use stub.</summary>
    private sealed record RecordedToolUse : RecordedBlock;

    /// <summary>A content block as the stream records it, in arrival order, for <see cref="StreamState.ProtectedReasoning" />.</summary>
    private abstract class StreamedBlock
    {
        public abstract AnthropicRecordedEntry ToEntry();
    }

    /// <summary>A text block's stub: the length of its streamed text (start text plus <c>text_delta</c>s).</summary>
    private sealed class StreamedText : StreamedBlock
    {
        public int Length { get; set; }

        public override AnthropicRecordedEntry ToEntry()
        {
            return new AnthropicTextStub(Length);
        }
    }

    /// <summary>A tool_use block's stub; the call itself travels as a <see cref="FunctionCallContent" />.</summary>
    private sealed class StreamedToolUse : StreamedBlock
    {
        public override AnthropicRecordedEntry ToEntry()
        {
            return new AnthropicToolUseStub();
        }
    }

    /// <summary>A <c>thinking</c> or <c>redacted_thinking</c> block as it arrived: its start, plus the deltas of a thinking block.</summary>
    private sealed class CapturedBlock(Dictionary<string, JsonElement> start) : StreamedBlock
    {
        public StringBuilder Thinking { get; } = new();

        public StringBuilder Signature { get; } = new();

        /// <summary>The block with its streamed text and signature appended to the start's values.</summary>
        public override AnthropicRecordedEntry ToEntry()
        {
            var fields = new Dictionary<string, JsonElement>(start, StringComparer.Ordinal);
            Append(fields, "thinking", Thinking);
            Append(fields, "signature", Signature);

            return new AnthropicRawRecordedBlock { Fields = fields };
        }

        private static void Append(Dictionary<string, JsonElement> fields, string name, StringBuilder streamed)
        {
            if (streamed.Length == 0)
            {
                return;
            }

            var initial = fields.TryGetValue(name, out var existing) && existing.ValueKind == JsonValueKind.String
                ? existing.GetString() ?? string.Empty
                : string.Empty;
            fields[name] = JsonValues.FromString(initial + streamed);
        }
    }
}
