using CodeNinja.Hooks;

namespace CodeNinja.Tools;

/// <summary>
///     The three agent modes (FR3, AD-7). <c>ask</c> is the default for interactive and one-shot runs.
/// </summary>
public enum AgentMode
{
    Ask,
    Plan,
    Edit
}

public static class AgentModes
{
    /// <summary>
    ///     Parses a mode name case-insensitively (<c>ask</c>, <c>plan</c> or <c>edit</c>); surrounding whitespace is ignored.
    /// </summary>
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

    /// <summary>
    ///     The lowercase name used everywhere a mode is shown or stored.
    /// </summary>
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

    /// <summary>The mode after <paramref name="mode" /> in the rotation ask → plan → edit → ask.</summary>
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

    /// <summary>
    ///     Maps the agent mode to the Claude Code hook permission_mode string:
    ///     ask -> default, plan -> plan, edit -> bypassPermissions.
    /// </summary>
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

    /// <summary>
    ///     The <c>&lt;cn-context kind="mode"&gt;</c> block announcing <paramref name="mode" /> to the model; the ask block names
    ///     the session's shell tool, <paramref name="shellTool" />.
    /// </summary>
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

    /// <summary>
    ///     The <c>&lt;cn-context kind="plan"&gt;</c> block carrying an accepted plan's full content (FR17); one trailing
    ///     newline of the content is dropped so no blank line precedes the closing tag. Any opening
    ///     <c>&lt;cn-context</c> or closing <c>&lt;/cn-context</c> sequence inside the content is escaped via
    ///     <see cref="HookModels.EscapeContextTags" /> so the plan can neither close the block early nor forge a nested
    ///     context block.
    /// </summary>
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