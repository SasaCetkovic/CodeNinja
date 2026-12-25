namespace CodeNinja.Decisions;

// Jev expects levels in ascending order.
public sealed record ScoreQuestion(string Id, string Instructions, IReadOnlyList<string> Levels)
    : DecisionQuestion(Id, Instructions)
{
    public override string Type => "score";

    public override DecisionQuestionWire ToWire()
    {
        return new ScoreQuestionWire(Instructions, Levels);
    }
}