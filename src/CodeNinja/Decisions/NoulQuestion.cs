namespace CodeNinja.Decisions;

/// <summary>
///     A yes/no question, answered with a 0–1 probability and no confidence.
/// </summary>
public sealed record NoulQuestion(string Id, string Instructions, string? TrueCriteria = null, string? FalseCriteria = null)
    : DecisionQuestion(Id, Instructions)
{
    public override string Type => "noul";

    public override DecisionQuestionWire ToWire()
    {
        var criteria = TrueCriteria == null && FalseCriteria == null
            ? null
            : new NoulCriteriaWire(TrueCriteria, FalseCriteria);

        return new NoulQuestionWire(Instructions, criteria);
    }
}