using CodeNinja.Hooks;

namespace CodeNinja.Tools;

public static class AgentModes
{
    public static bool TryParse(string? text, out AgentMode mode)
    {
        switch (text?.Trim().ToLowerInvariant())
        {
            case "ask":
                mode = AgentMode.Ask;

                return true;
            case "plan":
                mode = AgentMode.Plan;

                return true;
            case "edit":
                mode = AgentMode.Edit;

                return true;
            default:
                mode = AgentMode.Ask;

                return false;
        }
    }

    public static string ToWire(this AgentMode mode)
    {
        return mode switch
        {
            AgentMode.Ask => "ask",
            AgentMode.Plan => "plan",
            AgentMode.Edit => "edit",
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null)
        };
    }

    public static AgentMode Next(this AgentMode mode)
    {
        return mode switch
        {
            AgentMode.Ask => AgentMode.Plan,
            AgentMode.Plan => AgentMode.Edit,
            AgentMode.Edit => AgentMode.Ask,
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null)
        };
    }

    // Claude Code hooks expect permission_mode names rather than our wire names.
    public static string ToPermissionMode(this AgentMode mode)
    {
        return mode switch
        {
            AgentMode.Ask => "default",
            AgentMode.Plan => "plan",
            AgentMode.Edit => "bypassPermissions",
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null)
        };
    }

    public static string ContextBlock(this AgentMode mode, string shellTool = BashTool.Name)
    {
        return mode switch
        {
            AgentMode.Ask => $"<cn-context kind=\"mode\">ask: read-only. Write, Edit and Delete are unavailable; {shellTool} runs only read-only commands.</cn-context>",
            AgentMode.Plan => "<cn-context kind=\"mode\">plan: read-only, except that plans may be written under .agents/plans/.</cn-context>",
            AgentMode.Edit => "<cn-context kind=\"mode\">edit: you may create and edit files and run any command.</cn-context>",
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null)
        };
    }

    // Escape both tags so a plan can't close the block early or forge a nested context block.
    public static string PlanContextBlock(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (content.EndsWith("\r\n", StringComparison.Ordinal))
        {
            content = content[..^2];
        }
        else if (content.EndsWith('\n'))
        {
            content = content[..^1];
        }

        return "<cn-context kind=\"plan\">\n" + HookModels.EscapeContextTags(content) + "\n</cn-context>";
    }
}