namespace CodeNinja.Enums;

/// <summary>What a goal check judged: the condition holds, does not hold yet, or cannot be met.</summary>
internal enum GoalVerdictKind
{
    Met,
    NotMet,
    Impossible
}
