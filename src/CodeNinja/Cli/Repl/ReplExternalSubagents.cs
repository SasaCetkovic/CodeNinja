using CodeNinja.Agents;
using CodeNinja.Hooks;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

public partial class Repl
{
    private readonly Func<string, string?> _resolveExecutable;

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

    // Only Claude enforces the type's tool allow-list via --tools. Other CLIs would silently ignore it.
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

        // Interactive runners stay in the session chat after returning their first answer.
        if (runner == ExternalRunner.Claude && _interactiveClaude || runner == ExternalRunner.Agy && _interactiveAgy)
        {
            return await RunInteractiveChildAsync(child, call, mode, executable, cancellationToken);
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
            Call: call);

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
            AdditionalDirectories: SnapshotAdditionalDirectories())
        {
            Started = () => (ToolInvoker.AgentWait as AgentWait)?.Started(childScope.Spawn.Agent, joined: false)
        };

        var started = $"started: {DisplayText.Safe(call.Description)} ({child.Started})";
        if (runner == ExternalRunner.Agy)
        {
            var channel = "print · final answer only" + (_agyPrintReason is null ? "" : $" ({_agyPrintReason})");
            LogChat("agyChannel", childScope.Spawn.Agent, null, channel);
            started += " · " + channel;
        }

        var label = new ChildRunLabel(call.Description, call.Prompt, started, child.Label, childScope.SpawnCallId);

        return await RunChildScopeAsync(childScope, label, () => RunExternalTurnsAsync(request, childScope, child.Label, cancellationToken), null, cancellationToken);
    }

    private async Task<string> RunExternalTurnsAsync(ExternalRunRequest request, ChildScope childScope, string profile, CancellationToken cancellationToken)
    {
        var child = childScope.Child;

        // SubagentStop hooks need the latest answer in the child's transcript.
        async Task<ExternalRunResult> RunAsync(string text, string? resumeId)
        {
            RecordExternalUsage(child, profile, request.Runner);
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

    // Include the child ID so users can distinguish sessions in claude --resume.
    internal static string ExternalSessionName(string childId, string description)
    {
        var text = DisplayText.Safe(description.Trim());

        return string.IsNullOrWhiteSpace(text) ? $"CodeNinja {childId}" : $"CodeNinja {childId}: {text}";
    }

    // External CLIs need plain text because they don't read CodeNinja's context blocks.
    private static string ExternalContinuationText(MergedHookResult stopResult)
    {
        var reason = !string.IsNullOrWhiteSpace(stopResult.Reason) ? stopResult.Reason : "SubagentStop hook continuation";

        if (!string.IsNullOrWhiteSpace(stopResult.AdditionalContext))
        {
            reason += "\n\nAdditional context from a hook:\n" + stopResult.AdditionalContext.Trim();
        }

        return reason;
    }

    private sealed record RunnerChild(
        string Runner,
        AgentTypeDefinition? Type,
        string? Model,
        string? Effort,
        string Label,
        string Started,
        ChildProfileResolution? Resolution = null);
}
