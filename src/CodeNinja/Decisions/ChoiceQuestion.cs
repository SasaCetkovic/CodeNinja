namespace CodeNinja.Decisions;

// Option descriptions can be null when the state already describes them.
public sealed record ChoiceQuestion(string Id, string Instructions, IReadOnlyDictionary<string, string?> Options)
    : DecisionQuestion(Id, Instructions)
{
    public override string Type => "choice";

    public override DecisionQuestionWire ToWire()
    {
        return new ChoiceQuestionWire(Instructions, Options);
    }
}
