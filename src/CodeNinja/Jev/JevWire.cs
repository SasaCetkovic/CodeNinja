using System.Text.Json;
using CodeNinja.Decisions;

namespace CodeNinja.Jev;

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

        // Direct JevClient callers can bypass the runner's depth check.
        var wireState = DecisionLimits.ApplyStateDepthBoundary(state);

        return JsonSerializer.Serialize(new JevRequest(model, wireState, map), JevJsonContext.Wire.JevRequest);
    }
}
