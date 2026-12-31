using System.Text.Json;
using CodeNinja.Providers;
using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

/// <summary>Reasoning text is specific to the model and protocol. Protected data is also tied to the provider.</summary>
public static class ReasoningStripper
{
    public const string OriginKey = "cn.origin";

    public static IReadOnlyList<ChatMessage> Strip(IEnumerable<ChatMessage> messages, string targetOrigin)
    {
        ArgumentNullException.ThrowIfNull(messages);

        return messages.Select(m => Strip(m, targetOrigin)).ToList();
    }

    public static ChatMessage Strip(ChatMessage message, string targetOrigin)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(targetOrigin);

        if (message.Role != ChatRole.Assistant || !TryGetOrigin(message, out var origin))
        {
            return message;
        }

        var source = origin.Split('|');
        var target = targetOrigin.Split('|');

        if (source.Length < 3 || target.Length < 3)
        {
            return message;
        }

        var sameProvider = string.Equals(source[0], target[0], StringComparison.OrdinalIgnoreCase);
        var sameModelProtocol =
            ProtocolClientSupport.SameModel(source[1], target[1]) &&
            string.Equals(source[2], target[2], StringComparison.OrdinalIgnoreCase);

        var stripText = !sameModelProtocol;
        var stripProtected = !(sameProvider && sameModelProtocol);

        if ((!stripText && !stripProtected) || !message.Contents.OfType<TextReasoningContent>().Any())
        {
            return message;
        }

        return StrippedCopy(message, stripText, stripProtected);
    }

    private static ChatMessage StrippedCopy(ChatMessage message, bool stripText, bool stripProtected)
    {
        var contents = new List<AIContent>(message.Contents.Count);
        foreach (var content in message.Contents)
        {
            if (content is not TextReasoningContent reasoning)
            {
                contents.Add(content);

                continue;
            }

            if (StripReasoning(reasoning, stripText, stripProtected) is { } stripped)
            {
                contents.Add(stripped);
            }
        }

        return new ChatMessage(message.Role, contents)
        {
            MessageId = message.MessageId,
            AuthorName = message.AuthorName,
            CreatedAt = message.CreatedAt,
            AdditionalProperties = message.AdditionalProperties is null ? null : new AdditionalPropertiesDictionary(message.AdditionalProperties)
        };
    }

    private static TextReasoningContent? StripReasoning(TextReasoningContent reasoning, bool stripText, bool stripProtected)
    {
        var text = stripText ? string.Empty : reasoning.Text;
        var protectedData = stripProtected ? null : reasoning.ProtectedData;

        if (string.IsNullOrEmpty(text) && protectedData == null)
        {
            return null;
        }

        return new TextReasoningContent(text)
        {
            ProtectedData = protectedData,
            AdditionalProperties = reasoning.AdditionalProperties
        };
    }

    private static bool TryGetOrigin(ChatMessage message, out string origin)
    {
        origin = string.Empty;

        if (message.AdditionalProperties == null || !message.AdditionalProperties.TryGetValue(OriginKey, out var value))
        {
            return false;
        }

        var text = value switch
        {
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            string recorded => recorded,
            _ => null
        };

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        origin = text;

        return true;
    }
}