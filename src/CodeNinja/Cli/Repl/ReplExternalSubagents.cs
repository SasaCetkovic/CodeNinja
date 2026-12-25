using CodeNinja.Agents;
using CodeNinja.Hooks;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

/// <summary>
///     Sub-agents run by an external CLI (<c>claude -p</c>, <c>agy -p</c>, <c>codex exec</c> or <c>opencode run</c>), for
///     agent types with a <c>runner</c> and for children that resolve to a harness profile. The CLI uses its own tools,
///     models and sign-in; <c>claude</c>'s are limited by the type's <c>tools</c> allow-list, and lose the tools that leave
///     work behind after the run or move it out of the project root. Each <c>claude</c> session is named after the child
///     id and the call's description. CodeNinja keeps the child id and transcript, the status lines, the jsonl events and
///     <c>SubagentStop</c>. Such a child is one-shot: it is no member of the session chat, and its file is released when its
///     run ends. The exception is a <c>claude</c> child with <c>agents.claude.interactive</c> on in the interactive REPL
///     (<c>ReplInteractiveClaude</c>), which runs in its own tmux pane and stays a member of the chat.
/// </summary>
public partial class Repl
{
    private readonly Func<string, string?> _resolveExecutable;

    /// <summary>
    ///     Runs <paramref name="call" /> in <paramref name="type" />'s external CLI, with the call's or the type's model and
    ///     effort passed through as the CLI's own values (<see cref="RunRunnerChildAsync" />). A runner that
    ///     <c>agents.routing.deniedProviders</c> denies, as a harness provider, is refused with an <c>error:</c> line.
    /// </summary>
    private async Task<string> RunExternalChildAsync(AgentTypeDefinition type, AIFunctionArguments arguments, ChildCall call, CancellationToken cancellationToken)
    {
        var runner = type.Runner!;

        if (RoutingSettings.IsDenied(_settings, runner))
        {
            var subject = type.Name.Length == 0 ? "the agents.runners \"*\" runner" : $"agent type '{DisplayText.Safe(type.Name)}'";

            return $"error: {subject} uses provider '{runner}', which agents.routing.deniedProviders denies";
        }

        return await RunRunnerChildAsync(
            new RunnerChild(runner, type, call.Model ?? type.Model, call.Effort ?? type.Effort, runner, $"runner '{runner}'"),
            arguments,
            call,
            cancellationToken);
    }

    /// <summary>
    ///     Runs <paramref name="call" /> in the CLI of its resolved harness profile (the profile's <c>provider</c>), with the
    ///     profile's model and the resolved effort; the child's header and <c>subagentStart</c> name the profile. A type that
    ///     sets <c>tools</c> is refused unless the provider is <c>claude</c>, which applies the allow-list (<c>--tools</c>),
    ///     since the other CLIs' own tools would ignore it.
    /// </summary>
    private Task<string> RunHarnessChildAsync(ChildProfileResolution resolution, AIFunctionArguments arguments, ChildCall call, CancellationToken cancellationToken)
    {
        var profile = resolution.Profile;
        var name = resolution.ProfileName;

        if (call.Type?.Tools is not null && profile.Provider != ExternalRunner.Claude)
        {
            return Task.FromResult($"error: the {profile.Provider} runner does not support a tools allow-list");
        }

        return RunRunnerChildAsync(
            new RunnerChild(profile.Provider!, call.Type, profile.Model, profile.EffectiveEffort, name, $"profile '{DisplayText.Safe(name)}'", resolution),
            arguments,
            call,
            cancellationToken);
    }

    /// <summary>
    ///     Runs <paramref name="call" /> in <paramref name="child" />'s CLI, after checking what the CLI cannot do (a fork, an
    ///     enforced write scope) and that it is installed; a rejected call's result is an <c>error:</c> line.
    /// </summary>
    private async Task<string> RunRunnerChildAsync(RunnerChild child, AIFunctionArguments arguments, ChildCall call, CancellationToken cancellationToken)
    {
        var runner = child.Runner;
        var type = child.Type;

        if (call.Fork)
        {
            return $"error: the {runner} runner does not support fork context";
        }

        var mode = ChildMode(type);
        var hasScope = type?.WriteScope is not null || arguments.ContainsKey("writeScope");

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

        var model = child.Model;

        if (model is not null && string.IsNullOrWhiteSpace(model))
        {
            return "error: Agent model must be nonempty";
        }

        var effort = child.Effort;
        cancellationToken.ThrowIfCancellationRequested();

        // In the interactive REPL with tmux panes, agents.claude.interactive runs it in its own pane, a chat member.
        if (runner == ExternalRunner.Claude && _interactiveClaude)
        {
            return await RunInteractiveClaudeChildAsync(child, call, mode, executable, cancellationToken);
        }

        var start = new ChildStart(
            Parent: Session,
            ParentStore: _store,
            ProfileOrRunner: child.Label,
            Profile: CurrentProfile,
            Parts: _prefixParts,
            RepoMap: null,
            History: [],
            Mode: mode,
            AgentType: type?.Name ?? "");

        using var childScope = BeginChild(start, cancellationToken);
        if (child.Resolution is { } resolution)
        {
            _logger.AgentResolved(resolution.ProfileName, effort, resolution.ProfileSource, resolution.EffortSource);
        }

        _logger.AgentRunnerStarted(runner, executable, mode.ToWire(), model, effort);
        var request = new ExternalRunRequest(
            runner,
            executable,
            call.Prompt,
            mode == AgentMode.Edit,
            _projectRoot,
            model,
            effort,
            string.IsNullOrWhiteSpace(type?.Body) ? null : type.Body.Trim(),
            Tools: type?.Tools,
            SessionName: ExternalSessionName(childScope.Child.SessionId, call.Description),
            AdditionalDirectories: SnapshotAdditionalDirectories());

        var label = new ChildRunLabel(call.Description, call.Prompt, $"started: {DisplayText.Safe(call.Description)} ({child.Started})", child.Label, childScope.SpawnCallId);

        return await RunChildScopeAsync(childScope, label, () => RunExternalTurnsAsync(request, childScope, cancellationToken), null, cancellationToken);
    }

    /// <summary>
    ///     The external child's run of <paramref name="request" /> and its <c>SubagentStop</c> continuations, each resuming
    ///     the CLI's session with the hook's reason: the last answer, or an <c>error:</c> line when a run failed.
    /// </summary>
    private async Task<string> RunExternalTurnsAsync(ExternalRunRequest request, ChildScope childScope, CancellationToken cancellationToken)
    {
        var child = childScope.Child;

        // Each answer is committed as the child's assistant message before its SubagentStop hooks run. The child's tmux
        // pane shows the count, which the CLI's calls raise, and each answer.
        async Task<ExternalRunResult> RunAsync(string text, string? resumeId)
        {
            var run = await ExternalRunner.RunAsync(request with { Prompt = text, ResumeId = resumeId }, () => CountChildCall(childScope, inPane: true), cancellationToken);
            if (run.Succeeded)
            {
                child.CommitUnit(new AssistantExchangeUnit(new ChatMessage(ChatRole.Assistant, run.Text)));
                childScope.Pane?.WriteAnswer(run.Text);
            }

            return run;
        }

        child.CommitUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, request.Prompt)));
        var result = await RunAsync(request.Prompt, null);
        var stopHooks = new StopHookLoop<ExternalRunResult>
        {
            Hooks = childScope.Hooks,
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
    ///     The name of an external child's CLI session (<c>claude</c>'s <c>--name</c>, so <c>claude --resume</c> tells it
    ///     apart): <c>CodeNinja &lt;child id&gt;: &lt;description&gt;</c>, the description trimmed and made safe to show, or
    ///     <c>CodeNinja &lt;child id&gt;</c> when it is blank.
    /// </summary>
    internal static string ExternalSessionName(string childId, string description)
    {
        var text = DisplayText.Safe(description.Trim());

        return string.IsNullOrWhiteSpace(text) ? $"CodeNinja {childId}" : $"CodeNinja {childId}: {text}";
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

    /// <summary>
    ///     A child an external CLI runs: the runner, the agent type (its mode, scope, body and tools; null for none), the
    ///     model and effort passed to the CLI, the profile or runner its header and <c>subagentStart</c> name
    ///     (<paramref name="Label" />), the text its start line names it by, and, for a harness profile, its resolution.
    /// </summary>
    private sealed record RunnerChild(
        string Runner,
        AgentTypeDefinition? Type,
        string? Model,
        string? Effort,
        string Label,
        string Started,
        ChildProfileResolution? Resolution = null);
}
