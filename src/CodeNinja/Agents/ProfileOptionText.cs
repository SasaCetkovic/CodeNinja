using System.Text;
using CodeNinja.Decisions;

namespace CodeNinja.Agents;

/// <summary>
///     The one text a profile is offered by, to <c>subagent.route</c> as a choice option and in the <c>Agent</c> tool's
///     description, so the two cannot drift apart: <c>type &lt;t&gt;; provider &lt;p&gt;; model &lt;m&gt;; effort &lt;e&gt;;
///     cost &lt;c&gt;.</c>, where <c>harness default</c>, <c>default</c> and <c>unknown</c> stand in for a missing model,
///     effort and cost, then the description, whitespace collapsed and cut to a byte cap.
/// </summary>
internal static class ProfileOptionText
{
    /// <summary>The end of a description cut to its cap.</summary>
    public const string Ellipsis = "…";

    public static string Format(SubagentRouteCandidate candidate, int descriptionCap)
    {
        var model = candidate.Model ?? (candidate.IsHarness ? "harness default" : "default");
        var text = $"type {candidate.Type}; provider {candidate.Provider}; model {model}; effort {candidate.Effort ?? "default"}; " +
                   $"cost {candidate.Cost ?? "unknown"}.";
        var description = CutDescription(DecisionText.Collapse(candidate.Description), descriptionCap);

        return description.Length == 0 ? text : text + " " + description;
    }

    /// <summary>
    ///     <paramref name="description" /> when it fits <paramref name="cap" /> UTF-8 bytes, else its longest prefix (cut
    ///     between runes) that fits with <see cref="Ellipsis" /> after it; empty when not even the ellipsis fits.
    /// </summary>
    private static string CutDescription(string description, int cap)
    {
        if (DecisionText.FitsUtf8(description, cap))
        {
            return description;
        }

        var room = cap - Encoding.UTF8.GetByteCount(Ellipsis);

        return room <= 0 ? string.Empty : string.Concat(DecisionText.CutUtf8(description, room).TrimEnd(), Ellipsis);
    }
}
