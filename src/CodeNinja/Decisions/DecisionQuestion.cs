namespace CodeNinja.Decisions;

// Keep the hierarchy closed so switches over question types can be exhaustive.
public closed record DecisionQuestion(string Id, string Instructions)
{
    public abstract string Type { get; }

    public abstract DecisionQuestionWire ToWire();
}

public sealed record DecisionRequest(DecisionState State, IReadOnlyList<DecisionQuestion> Questions);
