using System.Text.Json.Nodes;

namespace CodeNinja.Jev;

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