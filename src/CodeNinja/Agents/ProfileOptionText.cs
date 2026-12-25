using System.Text;
using CodeNinja.Decisions;

namespace CodeNinja.Agents;

// Keep profile descriptions consistent between the Agent tool and subagent.route.
internal static class ProfileOptionText
{
    public const string Ellipsis = "…";

    public static string Format(SubagentRouteCandidate candidate, int descriptionCap)
    {
        var model = candidate.Model ?? (candidate.IsHarness ? "harness default" : "default");
        var text = $"type {candidate.Type}; provider {candidate.Provider}; model {model}; effort {candidate.Effort ?? "default"}; " +
                   $"cost {candidate.Cost ?? "unknown"}.";
        var description = CutDescription(DecisionText.Collapse(candidate.Description), descriptionCap);

        return description.Length == 0 ? text : text + " " + description;
    }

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
