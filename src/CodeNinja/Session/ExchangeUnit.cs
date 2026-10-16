using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

/// <summary>
///     Represents a committed exchange unit in the session transcript (AD-2).
///     An exchange unit is either:
///     1. Exactly one user message.
///     2. Exactly one assistant message, plus a result for each of its function calls.
/// </summary>
public abstract record ExchangeUnit
{
    public abstract IReadOnlyList<ChatMessage> Messages { get; }
}

/// <summary>
///     A user message exchange unit.
/// </summary>
public sealed record UserExchangeUnit : ExchangeUnit
{
    // Built once, like AssistantExchangeUnit's list; equality below stays the message's alone.
    private readonly ChatMessage[] _messages;

    public UserExchangeUnit(ChatMessage userMessage)
    {
        ArgumentNullException.ThrowIfNull(userMessage);

        if (userMessage.Role != ChatRole.User)
        {
            throw new ArgumentException($"UserExchangeUnit requires a user message, received '{userMessage.Role}'.", nameof(userMessage));
        }

        UserMessage = userMessage;
        _messages = [userMessage];
    }

    public ChatMessage UserMessage { get; }

    public override IReadOnlyList<ChatMessage> Messages => _messages;

    public bool Equals(UserExchangeUnit? other)
    {
        return other is not null && base.Equals(other) && EqualityComparer<ChatMessage>.Default.Equals(UserMessage, other.UserMessage);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(base.GetHashCode(), UserMessage);
    }
}

/// <summary>
///     An assistant exchange unit comprising an assistant message and any accompanying tool results.
/// </summary>
public sealed record AssistantExchangeUnit : ExchangeUnit
{
    private readonly List<ChatMessage> _messages;

    public AssistantExchangeUnit(ChatMessage assistantMessage, IReadOnlyList<ChatMessage>? functionResults = null)
    {
        ArgumentNullException.ThrowIfNull(assistantMessage);

        if (assistantMessage.Role != ChatRole.Assistant)
        {
            throw new ArgumentException($"AssistantExchangeUnit requires an assistant message, received '{assistantMessage.Role}'.", nameof(assistantMessage));
        }

        AssistantMessage = assistantMessage;
        FunctionResults = functionResults ?? Array.Empty<ChatMessage>();

        _messages = new List<ChatMessage>(1 + FunctionResults.Count) { AssistantMessage };
        _messages.AddRange(FunctionResults);
    }

    public ChatMessage AssistantMessage { get; }
    public IReadOnlyList<ChatMessage> FunctionResults { get; }

    public override IReadOnlyList<ChatMessage> Messages => _messages;
}