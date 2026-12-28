using System.Globalization;
using System.Text.Json;

namespace CodeNinja.Session;

internal sealed record AgentSpawn(string Agent, string ChildId, string SpawnCallId, string Description, string Profile, string Context,
    string? ReviewOf, string? Replaces);

public sealed partial class SessionChat
{
    // One-shot runners never join the roster, and reopening a chat does not revive its children.
    // Keep actual identities, not a range: gaps in allocated child numbers are possible.
    private readonly HashSet<string> _lifecycleAgents = new(StringComparer.Ordinal);
    private long _highestLifecycleAgent;

    internal bool HasLifecycleAgent(string agent)
    {
        lock (_lock)
        {
            return _lifecycleAgents.Contains(agent);
        }
    }

    internal bool TryRecordAgentStart(AgentSpawn spawn, long? wokenBy, out string? error)
    {
        if (wokenBy is { } messageId)
        {
            return TryRecordLifecycle(spawn, "resumed", writer => writer.WriteNumber("wokenBy", messageId), out error);
        }

        return TryRecordLifecycle(spawn, "spawn", writer =>
        {
            writer.WriteString("spawnCallId", spawn.SpawnCallId);
            writer.WriteString("description", spawn.Description);
            writer.WriteString("profile", spawn.Profile);
            writer.WriteString("context", spawn.Context);
            if (spawn.ReviewOf is not null)
            {
                writer.WriteString("review_of", spawn.ReviewOf);
            }

            if (spawn.Replaces is not null)
            {
                writer.WriteString("replaces", spawn.Replaces);
            }
        }, out error);
    }

    internal bool TryRecordAgentCompletion(AgentSpawn spawn, string outcome, out string? error)
    {
        return TryRecordLifecycle(spawn, "completed", writer => writer.WriteString("outcome", outcome), out error);
    }

    private bool TryRecordLifecycle(AgentSpawn spawn, string kind, Action<Utf8JsonWriter> fields, out string? error)
    {
        lock (_lock)
        {
            var saved = TryAppendEvent(writer =>
            {
                writer.WriteString("t", "lifecycle");
                writer.WriteString("sessionId", SessionId);
                writer.WriteString("event", kind);
                writer.WriteString("agent", spawn.Agent);
                writer.WriteString("childId", spawn.ChildId);
                fields(writer);
            }, out error);

            // Even a child whose telemetry could not be saved is a valid target for later Agent calls.
            if (!_closed)
            {
                RememberAgent(spawn.Agent);
            }

            return saved;
        }
    }

    private void RememberAgent(string agent)
    {
        _lifecycleAgents.Add(agent);
        _highestLifecycleAgent = Math.Max(_highestLifecycleAgent, AgentNumber(agent));
    }

    // A handoff carries identities, not the old session's events or live roster.
    private bool LoadInheritedAgents(JsonElement root)
    {
        if (!root.TryGetProperty("inheritedAgents", out var list))
        {
            return true;
        }

        var agents = list.EnumerateArray().Select(item => item.GetString() ?? string.Empty).ToArray();
        if (agents.Any(agent => AgentNumber(agent) <= 0 || agent != AgentPrefix + AgentNumber(agent).ToString(CultureInfo.InvariantCulture)))
        {
            return false;
        }

        foreach (var agent in agents)
        {
            RememberAgent(agent);
        }

        return true;
    }

    private bool LoadLifecycle(JsonElement root)
    {
        var agent = root.GetProperty("agent").GetString() ?? string.Empty;
        var number = AgentNumber(agent);
        var suffix = number.ToString(CultureInfo.InvariantCulture);
        if (number <= 0 || agent != AgentPrefix + suffix || root.GetProperty("sessionId").GetString() != SessionId ||
            root.GetProperty("childId").GetString() != SessionId + "." + suffix)
        {
            return false;
        }

        _ = ReadTime(root);
        var valid = root.GetProperty("event").GetString() switch
        {
            "spawn" => root.GetProperty("spawnCallId").GetString() is not null && root.GetProperty("description").GetString() is not null &&
                       root.GetProperty("profile").GetString() is not null && root.GetProperty("context").GetString() is "fresh" or "fork",
            "resumed" => root.GetProperty("wokenBy").GetInt64() > 0,
            "completed" => root.GetProperty("outcome").GetString() is "completed" or "failed" or "canceled",
            _ => false
        };
        if (valid)
        {
            RememberAgent(agent);
        }

        return valid;
    }
}
