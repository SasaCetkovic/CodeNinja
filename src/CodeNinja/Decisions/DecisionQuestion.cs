namespace CodeNinja.Decisions;

/// <summary>
///     One question in a batched decision request. <see cref="Id" /> keys the answer in the result. The hierarchy is
///     closed: <see cref="NoulQuestion" />, <see cref="ChoiceQuestion" /> and <see cref="ScoreQuestion" /> are all its
///     cases, so a switch over them needs no default arm.
/// </summary>
public closed record DecisionQuestion(string Id, string Instructions)
{
    /// <summary>The question type: <c>noul</c>, <c>choice</c> or <c>score</c>.</summary>
    public abstract string Type { get; }

    /// <summary>The typed wire DTO for this question, <c>{type, instructions, criteria?}</c>.</summary>
    public abstract DecisionQuestionWire ToWire();
}

/// <summary>
///     One decision point's batched request: structured or plain filtered state plus its questions.
/// </summary>
public sealed record DecisionRequest(DecisionState State, IReadOnlyList<DecisionQuestion> Questions);
