using System.Text;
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

    public static DecisionInterpretation<string>? Noul(DecisionResult result, string questionId, string whenTrue, string whenFalse)
    {
        if (result.Answers == null
            || !result.Answers.TryGetValue(questionId, out var answer)
            || answer?.Noul is not { } p || double.IsNaN(p))
        {
            return null;
        }

        return p >= 0.5
            ? new DecisionInterpretation<string>(whenTrue, p)
            : new DecisionInterpretation<string>(whenFalse, 1 - p);
    }
}
