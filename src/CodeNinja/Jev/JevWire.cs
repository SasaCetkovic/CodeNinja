using System.Text.Json;
using CodeNinja.Decisions;

namespace CodeNinja.Jev;

/// <summary>
///     The Jev request body, serialized directly from typed <see cref="DecisionState" /> and
///     <see cref="DecisionQuestionWire" /> values with relaxed escaping. Enforces the
///     <see cref="DecisionLimits.MaxStateDepth" /> (32-level) structured-state boundary directly so even direct
///     <see cref="JevClient.AskAsync" /> callers send over-deep objects as JSON strings, while shallower structured
///     objects stay objects without string round-tripping and explicit text states stay text.
/// </summary>
internal static class JevWire
{
    internal static string Body(string model, DecisionState state, IReadOnlyList<DecisionQuestion> questions)
    {
        var map = new Dictionary<string, DecisionQuestionWire>(questions.Count, StringComparer.Ordinal);
        foreach (var question in questions)
        {
            if (!map.TryAdd(question.Id, question.ToWire()))
            {
                throw new ArgumentException($"Duplicate Jev question id '{question.Id}'.", nameof(questions));
            }
        }

        var wireState = DecisionLimits.ApplyStateDepthBoundary(state);

        return JsonSerializer.Serialize(new JevRequest(model, wireState, map), JevJsonContext.Wire.JevRequest);
    }
}
