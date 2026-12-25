namespace CodeNinja.Enums;

public enum ToolCallOutcome
{
    Succeeded,
    Failed,
    BlockedByGate,

    // A PostToolUse hook can block the result after the tool has already run.
    BlockedByHook,
    StoppedRepeated
}
