namespace CodeNinja.Decisions;

public static class DecisionPointIdExtensions
{
    /// <summary>The dotted point name, which is also its settings path under <c>jev.</c>.</summary>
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
            _ => throw new ArgumentOutOfRangeException(nameof(point), point, "Unknown decision point.")
        };
    }

    /// <summary>The configured <c>jev.&lt;point&gt;.threshold</c>, or null when unset.</summary>
    public static double? ConfiguredThreshold(this DecisionPointId point, JevSettings? settings)
    {
        return point.PointSettings(settings)?.Threshold;
    }

    /// <summary>The configured <c>jev.&lt;point&gt;.enabled</c>, or null when unset (which means enabled).</summary>
    public static bool? ConfiguredEnabled(this DecisionPointId point, JevSettings? settings)
    {
        return point.PointSettings(settings)?.Enabled;
    }

    /// <summary>The <c>jev.&lt;point&gt;</c> settings object, or null when unset.</summary>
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
            _ => throw new ArgumentOutOfRangeException(nameof(point), point, "Unknown decision point.")
        };
    }
}