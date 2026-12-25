namespace CodeNinja.Decisions;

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