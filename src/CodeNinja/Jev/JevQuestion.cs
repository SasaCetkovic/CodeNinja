using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using CodeNinja.Config;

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
///     A yes/no question. Jev answers with a 0–1 probability and no confidence.
/// </summary>
public sealed record NoulQuestion(string Id, string Instructions, string? TrueCriteria = null, string? FalseCriteria = null)
    : JevQuestion(Id, Instructions)
{
    public override string Type => "noul";

    internal override JsonNode? CriteriaNode()
    {
        if (TrueCriteria == null && FalseCriteria == null)
        {
            return null;
        }

        var criteria = new JsonObject();
        if (TrueCriteria != null)
        {
            criteria["true"] = TrueCriteria;
        }

        if (FalseCriteria != null)
        {
            criteria["false"] = FalseCriteria;
        }

        return criteria;
    }
}

/// <summary>
///     A pick-one question over 1–255 options (option name → description), in the dictionary's enumeration order.
/// </summary>
public sealed record ChoiceQuestion(string Id, string Instructions, IReadOnlyDictionary<string, string> Options)
    : JevQuestion(Id, Instructions)
{
    public override string Type => "choice";

    internal override JsonNode? CriteriaNode()
    {
        var criteria = new JsonObject();
        foreach (var (option, description) in Options)
        {
            criteria[option] = description;
        }

        return criteria;
    }
}

/// <summary>
///     An ordered-scale question over 2–10 levels, lowest first.
/// </summary>
public sealed record ScoreQuestion(string Id, string Instructions, IReadOnlyList<string> Levels)
    : JevQuestion(Id, Instructions)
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

/// <summary>
///     One decision point's batched request: filtered state text plus its questions.
/// </summary>
public sealed record JevRequest(string State, IReadOnlyList<JevQuestion> Questions);

/// <summary>
///     The single wire serialization shared by the client (request body) and <see cref="JevLimits" /> (byte budget).
///     Questions are measured as their serialized wire member; the state is measured as its raw UTF-8 text, because Jev's
///     token limit applies to the decoded text, not its JSON escapes. Relaxed escaping keeps non-ASCII text at its UTF-8 size.
/// </summary>
internal static class JevWire
{
    internal static readonly JsonSerializerOptions Options = JsonText.Relaxed;

    /// <summary>The wire options with <paramref name="resolver" />'s metadata, for a decision point's own state records.</summary>
    internal static JsonSerializerOptions OptionsWith(IJsonTypeInfoResolver resolver)
    {
        return JsonText.RelaxedWith(resolver);
    }

    /// <summary>The serialized <c>"id":{...}</c> member of one question.</summary>
    internal static string QuestionMember(JevQuestion question)
    {
        return JsonText.Quote(question.Id) + ":" + question.ToWire().ToJsonString(Options);
    }

    internal static string Body(string model, string state, IReadOnlyList<JevQuestion> questions)
    {
        var questionsNode = new JsonObject();
        foreach (var question in questions)
        {
            if (questionsNode.ContainsKey(question.Id))
            {
                throw new ArgumentException($"Duplicate Jev question id '{question.Id}'.", nameof(questions));
            }

            questionsNode[question.Id] = question.ToWire();
        }

        var body = new JsonObject
        {
            ["model"] = model,
            ["state"] = state,
            ["questions"] = questionsNode
        };

        return body.ToJsonString(Options);
    }
}