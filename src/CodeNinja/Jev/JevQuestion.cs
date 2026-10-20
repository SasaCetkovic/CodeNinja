using System.Text.Json.Nodes;

namespace CodeNinja.Jev;

/// <summary>
///     One question in a batched Jev request. <see cref="Id" /> keys the answer in the response.
/// </summary>
public abstract record JevQuestion(string Id, string Instructions)
{
    /// <summary>Wire type: <c>noul</c>, <c>choice</c> or <c>score</c>.</summary>
    public abstract string Type { get; }

    /// <summary>The wire <c>criteria</c> value, or null when the question has none.</summary>
    internal abstract JsonNode? CriteriaNode();

    internal JsonObject ToWire()
    {
        var node = new JsonObject
        {
            ["type"] = Type,
            ["instructions"] = Instructions
        };

        var criteria = CriteriaNode();
        if (criteria != null)
        {
            node["criteria"] = criteria;
        }

        return node;
    }
}

/// <summary>
///     One decision point's batched request: filtered state text plus its questions.
/// </summary>
public sealed record JevRequest(string State, IReadOnlyList<JevQuestion> Questions);
