using System.Text.Json.Serialization;

namespace CodeNinja.Config;

/// <summary>
///     Settings of the session chat (<c>chat.*</c>), the one chat a root session and its CodeNinja sub-agents share
///     through <c>ChatPost</c> and <c>ChatRead</c>. <c>MaxMessageChars</c> (<c>chat.maxMessageChars</c>, a positive integer,
///     <see cref="DefaultMaxMessageChars" /> when unset) is the longest message text; <c>MaxMessages</c>
///     (<c>chat.maxMessages</c>, a positive integer, <see cref="DefaultMaxMessages" />) the most messages one session's chat
///     stores, a post beyond that failing; <c>MaxDeliveryMessages</c> (<c>chat.maxDeliveryMessages</c>, a positive integer,
///     <see cref="DefaultMaxDeliveryMessages" />) the most messages one tool result or user message delivers; and
///     <c>MaxWakeRuns</c> (<c>chat.maxWakeRuns</c>, 0 to 1000, <see cref="DefaultMaxWakeRuns" />) the most wake runs a
///     mention starts per window (each line typed at the prompt, each operator post, a one-shot run), <c>0</c> meaning that
///     mentions never wake an agent. All of them apply from the next start; layers merge key by key.
/// </summary>
public record ChatSettings(
    [property: JsonPropertyName("maxMessageChars")]
    int? MaxMessageChars = null,
    [property: JsonPropertyName("maxMessages")]
    int? MaxMessages = null,
    [property: JsonPropertyName("maxDeliveryMessages")]
    int? MaxDeliveryMessages = null,
    [property: JsonPropertyName("maxWakeRuns")]
    int? MaxWakeRuns = null)
{
    /// <summary>The longest message text when <c>chat.maxMessageChars</c> is unset.</summary>
    public const int DefaultMaxMessageChars = 4000;

    /// <summary>The most messages a session's chat stores when <c>chat.maxMessages</c> is unset.</summary>
    public const int DefaultMaxMessages = 500;

    /// <summary>The most messages one boundary delivers when <c>chat.maxDeliveryMessages</c> is unset.</summary>
    public const int DefaultMaxDeliveryMessages = 20;

    /// <summary>The most wake runs per window when <c>chat.maxWakeRuns</c> is unset.</summary>
    public const int DefaultMaxWakeRuns = 10;

    /// <summary>The effective <c>chat.maxMessageChars</c>.</summary>
    [JsonIgnore]
    public int EffectiveMaxMessageChars => MaxMessageChars ?? DefaultMaxMessageChars;

    /// <summary>The effective <c>chat.maxMessages</c>.</summary>
    [JsonIgnore]
    public int EffectiveMaxMessages => MaxMessages ?? DefaultMaxMessages;

    /// <summary>The effective <c>chat.maxDeliveryMessages</c>.</summary>
    [JsonIgnore]
    public int EffectiveMaxDeliveryMessages => MaxDeliveryMessages ?? DefaultMaxDeliveryMessages;

    /// <summary>The effective <c>chat.maxWakeRuns</c>.</summary>
    [JsonIgnore]
    public int EffectiveMaxWakeRuns => MaxWakeRuns ?? DefaultMaxWakeRuns;
}
