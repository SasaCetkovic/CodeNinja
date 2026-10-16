using CodeNinja.Agents;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

/// <summary>
///     Sub-agents run by an external CLI (<c>claude -p</c> or <c>agy -p</c>) for agent types with a <c>runner</c>. The CLI
///     uses its own tools, models and sign-in; CodeNinja keeps the child id and transcript, the status lines, the jsonl
///     events and <c>SubagentStop</c>.
/// </summary>
public partial class Repl
{
    private readonly Func<string, string?> _resolveExecutable;

    private async Task<string> RunExternalChildAsync(AgentTypeDefinition type, AIFunctionArguments arguments, string description, string prompt, string? context, string? callEffort, CancellationToken cancellationToken)
    {
        var runner = type.Runner!;

        if (context == "fork")
        {
            return $"error: the {runner} runner does not support fork context";
        }

        var typeMode = AgentModes.TryParse(type.Mode, out var parsedMode) ? parsedMode : AgentMode.Edit;
        var mode = (AgentMode)Math.Min((int)Gate.Mode, (int)typeMode);
        var hasScope = type.WriteScope is not null || arguments.ContainsKey("writeScope");

        // The CLI's own tools bypass the mode gate, so a scope could not be enforced.
        if (hasScope && mode == AgentMode.Edit)
        {
            return $"error: the {runner} runner does not support writeScope";
        }

        var executable = _resolveExecutable(runner);

        if (executable is null)
        {
            return $"error: {runner} is not installed or not on PATH";
        }

        var model = ToolArgs.GetString(arguments, "model") ?? type.Model;

        if (model is not null && string.IsNullOrWhiteSpace(model))
        {
            return "error: Agent model must be nonempty";
        }

        var effort = callEffort ?? type.Effort;
        cancellationToken.ThrowIfCancellationRequested();

        var parent = Session;
        var parentStore = _store;
        using var childScope = BeginChild(parent, parentStore, runner, CurrentProfile, _prefixParts, null, [], mode,
            "agent-runner", new { runner, executable, mode = mode.ToWire(), model, effort }, cancellationToken);

        var child = childScope.Child;
        return await RunChildScopeAsync(childScope, description, $"runner '{runner}'", runner, async () =>
        {
            ExternalRunRequest Request(string text, string? resumeId)
            {
                return new ExternalRunRequest(runner, executable, text,
                    mode == AgentMode.Edit, _projectRoot, model, effort,
                    string.IsNullOrWhiteSpace(type.Body) ? null : type.Body.Trim(), resumeId);
            }

            // Each answer is committed as the child's assistant message before its SubagentStop hooks run.
            async Task<ExternalRunResult> RunAsync(string text, string? resumeId)
            {
                var run = await ExternalRunner.RunAsync(Request(text, resumeId), () => CountChildCall(childScope), cancellationToken)
                    ;
                if (run.Succeeded)
                {
                    child.CommitUnit(new AssistantExchangeUnit(new ChatMessage(ChatRole.Assistant, run.Text)));
                }

                return run;
            }

            child.CommitUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, prompt)));
            var result = await RunAsync(prompt, null);
            result = await RunStopHookLoopAsync(result, childScope.Hooks, childScope.Diagnostics, "SubagentStop",
                stopHookActive => new HookContext(
                    parent.SessionId, parentStore.FilePath, _projectRoot,
                    mode.ToPermissionMode(), StopHookActive: stopHookActive,
                    AgentId: child.SessionId, AgentTranscriptPath: childScope.Store.FilePath, AgentType: type.Name),
                current => !current.Succeeded,
                current => current.SessionId is null
                    ? new StopRefusal("no_resume_id", $"The {runner} run reported no session to resume")
                    : null,
                async (current, stopResult) =>
                {
                    var reason = !string.IsNullOrWhiteSpace(stopResult.Reason) ? stopResult.Reason : "SubagentStop hook continuation";

                    // The CLI does not read CodeNinja's context blocks, so hook context is plain text after the reason.
                    if (!string.IsNullOrWhiteSpace(stopResult.AdditionalContext))
                    {
                        reason += "\n\nAdditional context from a hook:\n" + stopResult.AdditionalContext.Trim();
                    }

                    child.CommitUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, reason)));

                    return await RunAsync(reason, current.SessionId);
                },
                cancellationToken);

            if (!result.Succeeded)
            {
                return "error: child failed: " + DisplayText.OneLine(result.Text);
            }

            cancellationToken.ThrowIfCancellationRequested();
            childScope.Outcome = "completed";

            return result.Text;
        }, null, cancellationToken);
    }
}
