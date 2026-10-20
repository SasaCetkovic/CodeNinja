namespace CodeNinja.Jev;

public static class JevPointExtensions
{
    /// <summary>The dotted point name, which is also its settings path under <c>jev.</c>.</summary>
    public static string Name(this JevPoint point)
    {
        return point switch
        {
            JevPoint.SearchRerank => "search.rerank",
            JevPoint.SubagentRoute => "subagent.route",
            JevPoint.SkillHint => "skill.hint",
            JevPoint.HookAskBrake => "hook.askBrake",
            _ => throw new ArgumentOutOfRangeException(nameof(point), point, "Unknown Jev decision point.")
        };
    }

    /// <summary>The configured <c>jev.&lt;point&gt;.threshold</c>, or null when unset.</summary>
    public static double? ConfiguredThreshold(this JevPoint point, JevSettings? settings)
    {
        return point.PointSettings(settings)?.Threshold;
    }

    /// <summary>The configured <c>jev.&lt;point&gt;.enabled</c>, or null when unset (which means enabled).</summary>
    public static bool? ConfiguredEnabled(this JevPoint point, JevSettings? settings)
    {
        return point.PointSettings(settings)?.Enabled;
    }

    /// <summary>The <c>jev.&lt;point&gt;</c> settings object, or null when unset.</summary>
    private static JevDecisionPointSettings? PointSettings(this JevPoint point, JevSettings? settings)
    {
        return point switch
        {
            JevPoint.SearchRerank => settings?.Search?.Rerank,
            JevPoint.SubagentRoute => settings?.Subagent?.Route,
            JevPoint.SkillHint => settings?.Skill?.Hint,
            JevPoint.HookAskBrake => settings?.Hook?.AskBrake,
            _ => throw new ArgumentOutOfRangeException(nameof(point), point, "Unknown Jev decision point.")
        };
    }
}