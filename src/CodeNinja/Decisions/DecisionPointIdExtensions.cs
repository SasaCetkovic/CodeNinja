namespace CodeNinja.Decisions;

public static class DecisionPointIdExtensions
{
    // Keep these names in sync with the settings paths under jev.
    public static string Name(this DecisionPointId point)
    {
        return point switch
        {
            DecisionPointId.SearchRerank => "search.rerank",
            DecisionPointId.SubagentRoute => "subagent.route",
            DecisionPointId.SkillHint => "skill.hint",
            DecisionPointId.HookAskBrake => "hook.askBrake",
            DecisionPointId.ClaudeDialog => "claude.dialog",
            DecisionPointId.InputEscalate => "input.escalate",
            DecisionPointId.InputReply => "input.reply",
            DecisionPointId.AgyDialog => "agy.dialog",
            _ => throw new ArgumentOutOfRangeException(nameof(point), point, "Unknown decision point.")
        };
    }

    public static double? ConfiguredThreshold(this DecisionPointId point, JevSettings? settings)
    {
        return point.PointSettings(settings)?.Threshold;
    }

    public static bool? ConfiguredEnabled(this DecisionPointId point, JevSettings? settings)
    {
        return point.PointSettings(settings)?.Enabled;
    }

    private static JevDecisionPointSettings? PointSettings(this DecisionPointId point, JevSettings? settings)
    {
        return point switch
        {
            DecisionPointId.SearchRerank => settings?.Search?.Rerank,
            DecisionPointId.SubagentRoute => settings?.Subagent?.Route,
            DecisionPointId.SkillHint => settings?.Skill?.Hint,
            DecisionPointId.HookAskBrake => settings?.Hook?.AskBrake,
            DecisionPointId.ClaudeDialog => settings?.Claude?.Dialog,
            DecisionPointId.InputEscalate => settings?.Input?.Escalate,
            DecisionPointId.InputReply => settings?.Input?.Reply,
            DecisionPointId.AgyDialog => settings?.Agy?.Dialog,
            _ => throw new ArgumentOutOfRangeException(nameof(point), point, "Unknown decision point.")
        };
    }
}