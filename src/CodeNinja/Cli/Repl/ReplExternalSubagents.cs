using System.Text.Json.Nodes;
using CodeNinja.Agents;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Session;
using CodeNinja.Tools;
using CodeNinja.Utilities;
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

    /// <summary>
    ///     Runs <paramref name="call" /> in <paramref name="type" />'s external CLI, after checking what the CLI cannot do (a
    ///     fork, an enforced write scope) and that it is installed; a rejected call's result is an <c>error:</c> line.
    /// </summary>
    private async Task<string> RunExternalChildAsync(AgentTypeDefinition type, AIFunctionArguments arguments, ChildCall call, CancellationToken cancellationToken)
    {
        var runner = type.Runner!;

        if (call.Fork)
        {
            return $"error: the {runner} runner does not support fork context";
        }

        var mode = ChildMode(type);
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

        var model = call.Model ?? type.Model;

        if (model is not null && string.IsNullOrWhiteSpace(model))
        {
            return "error: Agent model must be nonempty";
        }

        var effort = call.Effort ?? type.Effort;
        cancellationToken.ThrowIfCancellationRequested();

        var start = new ChildStart(
            Parent: Session,
            ParentStore: _store,
            ProfileOrRunner: runner,
            Profile: CurrentProfile,
            Parts: _prefixParts,
            RepoMap: null,
            History: [],
            Mode: mode,
            AgentType: type.Name,
            DiagnosticsKind: "agent-runner",
            DiagnosticsFields: new JsonObject { ["runner"] = runner, ["executable"] = executable, ["mode"] = mode.ToWire(), ["model"] = model, ["effort"] = effort });

        using var childScope = BeginChild(start, cancellationToken);
        var request = new ExternalRunRequest(
            runner,
            executable,
            call.Prompt,
            mode == AgentMode.Edit,
            _projectRoot,
            model,
            effort,
            string.IsNullOrWhiteSpace(type.Body) ? null : type.Body.Trim());

        return await RunChildScopeAsync(
            childScope,
            call.Description,
            $"runner '{runner}'",
            runner,
            () => RunExternalTurnsAsync(request, childScope, cancellationToken),
            null,
            cancellationToken);
    }

    /// <summary>
    ///     The external child's run of <paramref name="request" /> and its <c>SubagentStop</c> continuations, each resuming
    ///     the CLI's session with the hook's reason: the last answer, or an <c>error:</c> line when a run failed.
    /// </summary>
    private async Task<string> RunExternalTurnsAsync(ExternalRunRequest request, ChildScope childScope, CancellationToken cancellationToken)
    {
        var child = childScope.Child;

        // Each answer is committed as the child's assistant message before its SubagentStop hooks run.
        async Task<ExternalRunResult> RunAsync(string text, string? resumeId)
        {
            var run = await ExternalRunner.RunAsync(request with { Prompt = text, ResumeId = resumeId }, () => CountChildCall(childScope), cancellationToken);
            if (run.Succeeded)
            {
                child.CommitUnit(new AssistantExchangeUnit(new ChatMessage(ChatRole.Assistant, run.Text)));
            }

            return run;
        }

        child.CommitUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, request.Prompt)));
        var result = await RunAsync(request.Prompt, null);
        var stopHooks = new StopHookLoop<ExternalRunResult>
        {
            Hooks = childScope.Hooks,
            Diagnostics = childScope.Diagnostics,
            HookEvent = "SubagentStop",
            Context = stopHookActive => SubagentStopContext(childScope, stopHookActive),
            Settled = current => !current.Succeeded,
            Refused = current => current.SessionId is null
                ? new StopRefusal("no_resume_id", $"The {request.Runner} run reported no session to resume")
                : null,
            ContinueAsync = async (current, stopResult) =>
            {
                var reason = ExternalContinuationText(stopResult);
                child.CommitUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, reason)));

                return await RunAsync(reason, current.SessionId);
            }
        };

        result = await RunStopHookLoopAsync(result, stopHooks, cancellationToken);

        if (!result.Succeeded)
        {
            return "error: child failed: " + DisplayText.OneLine(result.Text);
        }

        cancellationToken.ThrowIfCancellationRequested();
        childScope.Outcome = "completed";

        return result.Text;
    }

    /// <summary>
    ///     The text an external child continues with after a blocking <c>SubagentStop</c> hook: the hook's reason, then its
    ///     context as plain text, since the CLI does not read CodeNinja's context blocks.
    /// </summary>
    private static string ExternalContinuationText(MergedHookResult stopResult)
    {
        var reason = !string.IsNullOrWhiteSpace(stopResult.Reason) ? stopResult.Reason : "SubagentStop hook continuation";

        if (!string.IsNullOrWhiteSpace(stopResult.AdditionalContext))
        {
            reason += "\n\nAdditional context from a hook:\n" + stopResult.AdditionalContext.Trim();
        }

        return reason;
    }
}
