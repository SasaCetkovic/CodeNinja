namespace CodeNinja.Enums;

/// <summary>
///     The fixed, named set of decision points. Adding a point means adding a member here, its name and its settings key.
/// </summary>
public enum DecisionPointId
{
    SearchRerank,
    SubagentRoute,
    SkillHint,
    HookAskBrake,
    ClaudeDialog,
    InputEscalate,
    InputReply
}
