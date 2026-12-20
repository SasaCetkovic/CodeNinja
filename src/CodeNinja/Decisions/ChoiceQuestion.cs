namespace CodeNinja.Decisions;

/// <summary>
///     A pick-one question over 1–255 options (option name → description), in the dictionary's enumeration order. A null
///     description is written as JSON <c>null</c>, for options the state already describes.
/// </summary>
public sealed record ChoiceQuestion(string Id, string Instructions, IReadOnlyDictionary<string, string?> Options)
    : DecisionQuestion(Id, Instructions)
{
    public override string Type => "choice";

    public override DecisionQuestionWire ToWire()
    {
        return new ChoiceQuestionWire(Instructions, Options);
    }
}
