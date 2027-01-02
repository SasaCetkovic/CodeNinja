using System.Text.Json;
using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

/// <summary>Positions count complete ExchangeUnits, not JSON lines or individual tool results.</summary>
internal sealed class ConversationEvents
{
    internal readonly HashSet<int> Interrupted = [];
    // Pinned names can be distinct on Windows even when OrdinalIgnoreCase considers them equal.
    internal readonly Dictionary<string, int> Directories = new(StringComparer.Ordinal);

    internal void RecordDirectories(int position, IReadOnlyList<string> directories)
    {
        foreach (var directory in directories)
        {
            Directories.TryAdd(directory, position);
        }
    }
}

internal sealed record ConversationTurn(int Number, string Prompt, int Start, int End, bool Complete);

/// <summary>Half-open cuts into the original saved messages, not a profile-specific replay or context projection.</summary>
internal sealed class ConversationTurns(SessionStore source, byte[] snapshot, IReadOnlyList<ExchangeUnit> units, ConversationEvents events)
{
    internal SessionStore Source => source;
    internal long SourceLength => snapshot.Length;
    internal int UnitCount => units.Count;

    // A turn number and unit count alone don't identify a saved reply after truncation or replacement.
    internal string Fingerprint(long length) => length < 1 || length > snapshot.Length ? string.Empty :
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(snapshot.AsSpan(0, (int)length)));
    internal IReadOnlyList<ConversationTurn> Turns { get; } = Read(units, events);

    internal ConversationCut Cut(int number, bool before = false)
    {
        if (number < 1 || number > Turns.Count)
        {
            throw new InvalidOperationException($"Unknown turn {number}.");
        }

        var turn = Turns[number - 1];
        if (!turn.Complete)
        {
            throw new InvalidOperationException($"Turn {number} is incomplete or ambiguous.");
        }

        // The pre-first cut intentionally has no conversation, even in a session started from a handoff.
        var end = before ? (number == 1 ? 0 : turn.Start) : turn.End;
        return new ConversationCut(this, number, before, units.Take(end).ToArray(),
            events.Directories.Where(d => d.Value < end).ToLookup(d => d.Value, d => d.Key),
            events.Interrupted.Where(position => position <= end).ToHashSet());
    }

    private static List<ConversationTurn> Read(IReadOnlyList<ExchangeUnit> units, ConversationEvents events)
    {
        var turns = new List<ConversationTurn>();
        var attached = false;
        var segmentsAnswered = false;
        var pending = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index < units.Count;)
        {
            var start = index;
            if (units[index++] is not UserExchangeUnit user || !Identify(user.UserMessage, start, out var input, out var origin))
            {
                // An unmarked user message can be an arbitrary Stop-hook reason or a late steer. The preceding
                // reply might not have ended its turn, and numbering any later prompts would be guesswork.
                if (attached)
                {
                    turns[^1] = turns[^1] with { Complete = false };
                }
                else
                {
                    turns.Add(new ConversationTurn(turns.Count + 1, "(ambiguous prompt)", start, start, false));
                }

                break;
            }

            if (input != null)
            {
                pending.Clear();
                segmentsAnswered = true;
            }
            segmentsAnswered &= Settle(user.UserMessage, origin, pending);
            var answered = false;
            while (index < units.Count && units[index] is AssistantExchangeUnit reply)
            {
                segmentsAnswered &= TrackDelegations(reply.AssistantMessage, pending);
                index++;
                // Tool rounds, even fully paired ones with some text, are not a final answer.
                if (reply.FunctionResults.Count == 0)
                {
                    answered = !string.IsNullOrWhiteSpace(reply.AssistantMessage.Text) &&
                               (index == units.Count || units[index] is UserExchangeUnit);
                    break;
                }
            }

            // An interim answer can be a valid segment without being a safe cut yet. Keep this
            // provisional incompleteness separate from missing answers and corrupt markers.
            segmentsAnswered &= answered && !events.Interrupted.Contains(index);
            var complete = segmentsAnswered && pending.Count == 0;
            if (input != null)
            {
                turns.Add(new ConversationTurn(turns.Count + 1, input, start, index, complete));
                attached = true;
            }
            else if (origin is "chat-wake" or "handoff-notes" or "handoff-continuation")
            {
                // Independent harness requests aren't operator turns or part of the preceding reply.
                attached = false;
            }
            else if (attached)
            {
                turns[^1] = turns[^1] with { End = index, Complete = complete };
            }
            else if (start == 0)
            {
                break; // A continuation without a preceding prompt can't define a root conversation.
            }
        }

        return turns;
    }

    internal static bool HasUncollectedAgents(IReadOnlyList<ChatMessage> transcript)
    {
        var pending = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var message in transcript)
        {
            if (message.Role == ChatRole.Assistant && !TrackDelegations(message, pending)) return true;
            if (message.Role == ChatRole.User && pending.Count != 0 &&
                (!PromptProvenance.TryGetTurnSource(message, out _, out var origin) || origin is not ("agent-results" or "steer") ||
                 !Settle(message, origin, pending))) return true;
        }
        return pending.Count > 0;
    }

    private static bool TrackDelegations(ChatMessage message, Dictionary<string, string> pending)
    {
        foreach (var call in message.Contents.OfType<FunctionCallContent>())
        {
            if (call.AdditionalProperties?.TryGetValue(PromptProvenance.DeferredAgent, out var value) != true) continue;
            if (call.Name != "Agent" || string.IsNullOrWhiteSpace(call.CallId) || value is not JsonElement { ValueKind: JsonValueKind.String } element ||
                element.GetString() is not { } agent || !agent.StartsWith(SessionChat.AgentPrefix, StringComparison.Ordinal) ||
                !long.TryParse(agent.AsSpan(SessionChat.AgentPrefix.Length), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) ||
                id <= 0 || pending.ContainsValue(agent) || !pending.TryAdd(call.CallId, agent)) return false;
        }
        return true;
    }

    private static bool Settle(ChatMessage message, string? origin, Dictionary<string, string> pending)
    {
        if (message.AdditionalProperties?.TryGetValue(PromptProvenance.SettledAgents, out var value) != true) return origin != "agent-results";
        if (origin is not ("agent-results" or "steer") || value is not JsonElement { ValueKind: JsonValueKind.Object } settled || pending.Count == 0) return false;
        foreach (var pair in settled.EnumerateObject())
        {
            if (pair.Value.ValueKind != JsonValueKind.String || !pending.Remove(pair.Name, out var agent) || agent != pair.Value.GetString()) return false;
        }
        return pending.Count == 0;
    }

    private static bool Identify(ChatMessage message, int start, out string? input, out string? origin)
    {
        if (PromptProvenance.HasMarkers(message))
        {
            return PromptProvenance.TryGetTurnSource(message, out input, out origin);
        }

        origin = input = null;
        if (start != 0)
        {
            return false;
        }

        // Only the first plain legacy prompt can be proved not to continue another prompt. Allow its mode block,
        // but never use a heuristic for separating injected instructions or recognizing later prompt boundaries.
        var text = message.Text.ReplaceLineEndings("\n");
        if (text.StartsWith("<cn-context kind=\"mode\">", StringComparison.Ordinal))
        {
            const string close = "</cn-context>\n";
            var end = text.IndexOf(close, StringComparison.Ordinal);
            if (end < 0)
            {
                return false;
            }

            text = text[(end + close.Length)..];
        }

        input = text.Trim();
        return input.Length > 0 && !input.StartsWith("<cn-context", StringComparison.Ordinal) &&
               !input.StartsWith("You were mentioned in the session chat.", StringComparison.Ordinal) &&
               input is not (Handoff.NotesPrompt or Handoff.ContinuePrompt or "Stop hook continuation");
    }
}

internal sealed record ConversationCut(ConversationTurns History, int Turn, bool Before,
    IReadOnlyList<ExchangeUnit> Units, ILookup<int, string> DirectoryDependencies, IReadOnlySet<int> Interrupted);
