using System.Text;
using CodeNinja.Decisions;

namespace CodeNinja.Agents;

/// <summary>What the sub-agent question points (<c>input.escalate</c>, <c>input.reply</c>) share: their cuts and their noul reading.</summary>
internal static class InputPointText
{
    public const string Ellipsis = "…";

    /// <summary><paramref name="text" /> when it fits <paramref name="maxBytes" /> UTF-8 bytes, else cut rune-safe with <see cref="Ellipsis" />.</summary>
    public static string Cut(string text, int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(text);

        return DecisionText.FitsUtf8(text, maxBytes)
            ? text
            : string.Concat(DecisionText.CutUtf8(text, maxBytes - Encoding.UTF8.GetByteCount(Ellipsis)), Ellipsis);
    }

    /// <summary>
    ///     The noul <paramref name="questionId" />'s probability <c>p</c> read either way: at <c>p &gt;= 0.5</c>
    ///     <paramref name="whenTrue" /> with confidence <c>p</c>, else <paramref name="whenFalse" /> with <c>1 - p</c>;
    ///     null when the answer or its probability is missing or NaN.
    /// </summary>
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
