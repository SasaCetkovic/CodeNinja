using System.Text.Json;
using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

/// <summary>
/// Origin-aware reasoning replay (AD-3): when history moves to a different origin
/// (<c>&lt;provider&gt;|&lt;model&gt;|&lt;protocol&gt;</c>), reasoning <c>Text</c> is removed if (model, protocol) differs
/// and <c>ProtectedData</c> is removed if (provider, model, protocol) differs. Messages are never mutated.
/// </summary>
public static class ReasoningStripper
{
    public const string OriginKey = "cn.origin";

    public static IReadOnlyList<ChatMessage> Strip(IEnumerable<ChatMessage> messages, string targetOrigin)
    {
        ArgumentNullException.ThrowIfNull(messages);
        return messages.Select(m => Strip(m, targetOrigin)).ToList();
    }

    /// <summary>
    /// Returns <paramref name="message"/> itself when nothing needs stripping, otherwise a stripped copy.
    /// </summary>
    public static ChatMessage Strip(ChatMessage message, string targetOrigin)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(targetOrigin);

        if (message.Role != ChatRole.Assistant || !TryGetOrigin(message, out string origin))
        {
            return message;
        }

        string[] source = origin.Split('|');
        string[] target = targetOrigin.Split('|');
        if (source.Length < 3 || target.Length < 3)
        {
            return message;
        }

        bool sameProvider = string.Equals(source[0], target[0], StringComparison.OrdinalIgnoreCase);
        bool sameModelProtocol =
            string.Equals(source[1], target[1], StringComparison.OrdinalIgnoreCase) &&
            string.Equals(source[2], target[2], StringComparison.OrdinalIgnoreCase);

        bool stripText = !sameModelProtocol;
        bool stripProtected = !(sameProvider && sameModelProtocol);
        if ((!stripText && !stripProtected) || !message.Contents.OfType<TextReasoningContent>().Any())
        {
            return message;
        }

        var contents = new List<AIContent>(message.Contents.Count);
        foreach (var content in message.Contents)
        {
            if (content is not TextReasoningContent reasoning)
            {
                contents.Add(content);
                continue;
            }

            string text = stripText ? string.Empty : reasoning.Text;
            string? protectedData = stripProtected ? null : reasoning.ProtectedData;
            if (string.IsNullOrEmpty(text) && protectedData == null)
            {
                continue;
            }

            contents.Add(new TextReasoningContent(text)
            {
                ProtectedData = protectedData,
                AdditionalProperties = reasoning.AdditionalProperties
            });
        }

        return new ChatMessage(message.Role, contents)
        {
            MessageId = message.MessageId,
            AuthorName = message.AuthorName,
            CreatedAt = message.CreatedAt,
            AdditionalProperties = message.AdditionalProperties is null ? null : new AdditionalPropertiesDictionary(message.AdditionalProperties)
        };
    }

    private static bool TryGetOrigin(ChatMessage message, out string origin)
    {
        origin = string.Empty;
        if (message.AdditionalProperties == null || !message.AdditionalProperties.TryGetValue(OriginKey, out var value))
        {
            return false;
        }

        string? text = value switch
        {
            JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
            string s => s,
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
