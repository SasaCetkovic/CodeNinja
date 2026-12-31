using System.Text;
using System.Text.Json.Nodes;
using CodeNinja.Decisions;

namespace CodeNinja.Agents;

internal static class InputPointText
{
    public const string Ellipsis = "…";

    public static string Cut(string text, int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(text);

        return DecisionText.FitsUtf8(text, maxBytes)
            ? text
            : string.Concat(DecisionText.CutUtf8(text, maxBytes - Encoding.UTF8.GetByteCount(Ellipsis)), Ellipsis);
    }

    // A generic prefix cut could discard the line being classified or the recommended option.
    public static DecisionRequest Request(DecisionState state, NoulQuestion question)
    {
        var excess = state.Utf8ByteCount() + DecisionLimits.QuestionBytes(question) - DecisionLimits.MaxStateAndQuestionBytes;
        if (excess > 0 && state.Value is JsonObject obj && obj["exchange"] is JsonArray history)
        {
            while (excess > 0 && history.Count > 0)
            {
                // Removing a member also removes one comma unless it is the only member.
                excess -= DecisionJson.Utf8ByteCount(history[0]!.AsObject()) + (history.Count > 1 ? 1 : 0);
                history.RemoveAt(0);
            }
        }

        if (excess > 0)
        {
            throw new DecisionRequestException("The question pane state exceeds the decision context budget.");
        }

        return new DecisionRequest(state, [question]);
    }

    public static DecisionInterpretation<string>? Noul(DecisionResult result, string questionId, string whenTrue, string whenFalse)
    {
        if (result.Answers == null
            || !result.Answers.TryGetValue(questionId, out var answer)
            || answer?.Noul is not { } p || p is not (>= 0 and <= 1))
        {
            return null;
        }

        return p >= 0.5
            ? new DecisionInterpretation<string>(whenTrue, p)
            : new DecisionInterpretation<string>(whenFalse, 1 - p);
    }
}
