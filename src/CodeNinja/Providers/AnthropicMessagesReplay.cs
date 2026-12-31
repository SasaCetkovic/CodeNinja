using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace CodeNinja.Providers;

// Thinking signatures bind the exact prefix. Text lengths (in UTF-16 units) and tool-use positions
// preserve block boundaries and order when replaying the merged assistant message.
public sealed partial class AnthropicMessagesClient
{
    private const string _TypeField = "type";
    private const string _LengthField = "length";
    private const string _TextType = "text";
    private const string _ToolUseType = "tool_use";

    private static List<AnthropicContentBlock> AssistantBlocks(ChatMessage message, bool inCurrentTurn, string origin)
    {
        // Only the original model can use its signed blocks. Readable reasoning alone is not a valid substitute.
        if (inCurrentTurn && ProtocolClientSupport.CanReplayReasoning(message, origin, protectedData: true))
        {
            return ReplayedBlocks(message);
        }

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

    // Replacing punctuation alone can collapse distinct IDs. The hash must be stable across requests
    // so each result still matches its call.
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

    // Older sessions have no stubs and assume thinking, then text, then tool calls.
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

    // Replayed fields must outlive the JSON document that supplied them.
    private static Dictionary<string, JsonElement> CopyFields(JsonElement obj)
    {
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in obj.EnumerateObject())
        {
            fields[property.Name] = property.Value.Clone();
        }

        return fields;
    }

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

    // Anthropic requires an object for tool_use.input even when the original arguments were malformed.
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
            }
        }

        return JsonValues.EmptyObject;
    }

    private closed record RecordedBlock;

    private sealed record RecordedThinking(AnthropicRawBlock Block) : RecordedBlock;

    private sealed record RecordedText(int? Length) : RecordedBlock;

    private sealed record RecordedToolUse : RecordedBlock;

    private abstract class StreamedBlock
    {
        public abstract AnthropicRecordedEntry ToEntry();
    }

    private sealed class StreamedText : StreamedBlock
    {
        public int Length { get; set; }

        public override AnthropicRecordedEntry ToEntry()
        {
            return new AnthropicTextStub(Length);
        }
    }

    // Only the position is needed here; FunctionCallContent already carries the call.
    private sealed class StreamedToolUse : StreamedBlock
    {
        public override AnthropicRecordedEntry ToEntry()
        {
            return new AnthropicToolUseStub();
        }
    }

    private sealed class CapturedBlock(Dictionary<string, JsonElement> start) : StreamedBlock
    {
        public StringBuilder Thinking { get; } = new();

        public StringBuilder Signature { get; } = new();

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
