using System.Text.Json.Nodes;

namespace CodeNinja.Decisions;

/// <summary>
///     One question in a batched decision request. <see cref="Id" /> keys the answer in the result. The hierarchy is
///     closed: <see cref="NoulQuestion" />, <see cref="ChoiceQuestion" /> and <see cref="ScoreQuestion" /> are all its
///     cases, so a switch over them needs no default arm.
/// </summary>
public closed record DecisionQuestion(string Id, string Instructions)
{
    /// <summary>The question type: <c>noul</c>, <c>choice</c> or <c>score</c>.</summary>
    public abstract string Type { get; }

    /// <summary>The <c>criteria</c> value, or null when the question has none.</summary>
    internal abstract JsonNode? CriteriaNode();

    /// <summary>The question as JSON, <c>{type, instructions, criteria?}</c>: what an engine sends and the byte budget measures.</summary>
    internal JsonObject ToJson()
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
public sealed record DecisionRequest(string State, IReadOnlyList<DecisionQuestion> Questions);
