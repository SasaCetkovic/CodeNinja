using System.Text.Json.Nodes;

namespace CodeNinja.Decisions;

/// <summary>
///     An ordered-scale question over 2–10 levels, lowest first.
/// </summary>
public sealed record ScoreQuestion(string Id, string Instructions, IReadOnlyList<string> Levels)
    : DecisionQuestion(Id, Instructions)
{
    public override string Type => "score";

    internal override JsonNode? CriteriaNode()
    {
        var criteria = new JsonArray();
        foreach (var level in Levels)
        {
            criteria.Add((JsonNode?)level);
        }

        return criteria;
    }
}