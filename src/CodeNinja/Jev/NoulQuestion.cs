using System.Text.Json.Nodes;

namespace CodeNinja.Jev;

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