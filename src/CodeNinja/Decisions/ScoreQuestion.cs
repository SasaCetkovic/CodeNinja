namespace CodeNinja.Decisions;

/// <summary>
///     An ordered-scale question over 2–10 levels, lowest first.
/// </summary>
public sealed record ScoreQuestion(string Id, string Instructions, IReadOnlyList<string> Levels)
    : DecisionQuestion(Id, Instructions)
{
    public override string Type => "score";

    public override DecisionQuestionWire ToWire()
    {
        return new ScoreQuestionWire(Instructions, Levels);
    }
}