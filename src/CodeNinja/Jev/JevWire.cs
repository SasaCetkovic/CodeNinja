using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Decisions;

namespace CodeNinja.Jev;

/// <summary>
///     The Jev request body, in the one JSON form <see cref="DecisionLimits" /> measures (<see cref="DecisionJson" />).
///     Questions are measured as their serialized member; the state is measured as its raw UTF-8 text, because Jev's token
///     limit applies to the decoded text, not its JSON escapes.
/// </summary>
internal static class JevWire
{
    /// <summary>Deepest state object sent as an object; a deeper one goes as its text.</summary>
    private const int _MaxStateDepth = 32;

    internal static string Body(string model, string state, IReadOnlyList<DecisionQuestion> questions)
    {
        var questionsNode = new JsonObject();
        foreach (var question in questions)
        {
            if (questionsNode.ContainsKey(question.Id))
            {
                throw new ArgumentException($"Duplicate Jev question id '{question.Id}'.", nameof(questions));
            }

            questionsNode[question.Id] = question.ToJson();
        }

        var body = new JsonObject
        {
            ["model"] = model,
            ["state"] = StateNode(state),
            ["questions"] = questionsNode
        };

        return body.ToJsonString(DecisionJson.Options);
    }

    /// <summary>
    ///     The wire <c>state</c>: the state's JSON object when it is one (at most <see cref="_MaxStateDepth" /> deep), so Jev
    ///     reads its fields as fields; otherwise, or when it was cut to the byte budget, its text as a string.
    /// </summary>
    private static JsonNode? StateNode(string state)
    {
        if (!state.EndsWith(DecisionLimits.TruncationMarker, StringComparison.Ordinal))
        {
            try
            {
                if (JsonNode.Parse(state, documentOptions: new JsonDocumentOptions { MaxDepth = _MaxStateDepth }) is JsonObject obj)
                {
                    // A repeated property name surfaces only once the object is read.
                    _ = obj.Count;

                    return obj;
                }
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
            {
                // Not one JSON object: sent as text.
            }
        }

        return state;
    }
}
